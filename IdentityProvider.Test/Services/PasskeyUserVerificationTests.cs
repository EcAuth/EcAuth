using System.Text;
using Fido2NetLib;
using Fido2NetLib.Objects;
using IdentityProvider.Exceptions;
using IdentityProvider.Models;
using IdentityProvider.Services;
using IdentityProvider.Test.TestHelpers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace IdentityProvider.Test.Services
{
    /// <summary>
    /// UV（本人確認）フラグの扱い。B2C は必須、B2B は受け入れて有無をログに残す。
    /// フラグの検査は Fido2.NetLib の中で行われるので、Fido2 を差し替えずに実物の検証を通す。
    /// </summary>
    public class PasskeyUserVerificationTests : IDisposable
    {
        private const string RpId = "shop.example.com";
        private const string B2BSubject = "550e8400-e29b-41d4-a716-446655440000";

        private readonly RetryingSqliteContext _db;
        private readonly Client _b2cClient;
        private readonly Client _b2bClient;
        private readonly SoftwareAuthenticator _authenticator = new(RpId);
        private readonly CapturingLogger<B2CPasskeyService> _b2cLogger = new();
        private readonly CapturingLogger<B2BPasskeyService> _b2bLogger = new();

        public PasskeyUserVerificationTests()
        {
            var tenant = new MockTenantService();
            _db = new RetryingSqliteContext(tenant);
            var organization = new Organization { Code = "shop", Name = "Shop", TenantName = tenant.TenantName };
            _b2cClient = NewClient("shop-front", SubjectType.B2C, organization);
            _b2bClient = NewClient("shop-admin", SubjectType.B2B, organization);
            _db.Context.Clients.AddRange(_b2cClient, _b2bClient);
            _db.Context.B2BUsers.Add(new B2BUser { Subject = B2BSubject, UserType = "admin", Organization = organization });
            _db.Context.SaveChanges();
            _db.Context.ChangeTracker.Clear();
        }

        public void Dispose() => _db.Dispose();

        private static Client NewClient(string clientId, SubjectType subjectType, Organization organization) => new()
        {
            ClientId = clientId,
            ClientSecret = "secret",
            AppName = clientId,
            SubjectType = subjectType,
            AllowedRpIds = [RpId],
            Organization = organization
        };

        // ---- B2C ----

        private B2CPasskeyService B2CService()
        {
            var context = _db.CreateSiblingContext();
            return new B2CPasskeyService(
                context,
                new WebAuthnChallengeService(context, NullLogger<WebAuthnChallengeService>.Instance),
                new UserService(context, NullLogger<UserService>.Instance),
                _b2cLogger);
        }

        private async Task<string> RegisterB2CAsync(bool userVerified)
        {
            var options = await B2CService().CreateRegistrationOptionsAsync(_b2cClient,
                new IB2CPasskeyService.RegistrationOptionsRequest { RpId = RpId, CustomerId = "1", Email = "taro@example.com" });
            Assert.Equal(UserVerificationRequirement.Required, options.Options.AuthenticatorSelection!.UserVerification);

            var result = await B2CService().VerifyRegistrationAsync(
                _b2cClient, options.SessionId, _authenticator.Attest(options.Options.Challenge, userVerified), "device");
            return result.Subject;
        }

        private async Task<string> LoginB2CAsync(string subject, bool userVerified)
        {
            var options = await B2CService().CreateAuthenticationOptionsAsync(_b2cClient, RpId);
            Assert.Equal(UserVerificationRequirement.Required, options.Options.UserVerification);

            return await B2CService().VerifyAuthenticationAsync(
                _b2cClient, options.SessionId, _authenticator.Assert(options.Options.Challenge, subject, userVerified));
        }

        [Fact]
        public async Task B2C_WithUserVerification_RegistersAndLogsIn()
        {
            var subject = await RegisterB2CAsync(userVerified: true);

            Assert.Equal(subject, await LoginB2CAsync(subject, userVerified: true));
        }

        [Fact]
        public async Task B2C_RegistrationWithoutUserVerification_IsRejected()
        {
            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => RegisterB2CAsync(userVerified: false));

            Assert.Equal("invalid_request", ex.Error);
            Assert.Equal("user_verification_missing", _b2cLogger.Entries.Last()["FailureReason"]);
            Assert.False(await _db.CreateSiblingContext().B2CPasskeyCredentials.IgnoreQueryFilters().AnyAsync());
        }

        [Fact]
        public async Task B2C_LoginWithoutUserVerification_IsRejected()
        {
            var subject = await RegisterB2CAsync(userVerified: true);

            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => LoginB2CAsync(subject, userVerified: false));

            Assert.Equal("invalid_request", ex.Error);
            Assert.Equal("user_verification_missing", _b2cLogger.Entries.Last()["FailureReason"]);
        }

        // ---- B2B ----

        private B2BPasskeyService B2BService(IFido2? fido2 = null)
        {
            var context = _db.CreateSiblingContext();
            return new B2BPasskeyService(
                context,
                Mock.Of<IFido2>(),
                new WebAuthnChallengeService(context, NullLogger<WebAuthnChallengeService>.Instance),
                Mock.Of<IB2BUserService>(),
                _b2bLogger,
                fido2 == null ? null : _ => fido2);
        }

        private async Task<(string SessionId, byte[] Challenge)> B2BChallengeAsync(string type)
        {
            var context = _db.CreateSiblingContext();
            var challenge = await new WebAuthnChallengeService(context, NullLogger<WebAuthnChallengeService>.Instance)
                .GenerateChallengeAsync(new IWebAuthnChallengeService.ChallengeRequest
                {
                    Type = type,
                    UserType = "b2b",
                    Subject = B2BSubject,
                    RpId = RpId,
                    ClientId = _b2bClient.Id
                });
            return (challenge.SessionId, WebEncoders.Base64UrlDecode(challenge.Challenge));
        }

        private async Task<IB2BPasskeyService.RegistrationVerifyResult> RegisterB2BAsync(bool userVerified)
        {
            var (sessionId, challenge) = await B2BChallengeAsync("registration");
            return await B2BService().VerifyRegistrationAsync(new IB2BPasskeyService.RegistrationVerifyRequest
            {
                SessionId = sessionId,
                ClientId = _b2bClient.ClientId,
                AttestationResponse = _authenticator.Attest(challenge, userVerified)
            });
        }

        private void AssertB2BLog(bool? userVerified, Guid aaGuid)
        {
            var entry = _b2bLogger.Entries.Last();
            Assert.Equal(userVerified, entry["UserVerified"]);
            Assert.Equal(aaGuid, entry["AaGuid"]);
            Assert.Equal(_b2bClient.ClientId, entry["ClientId"]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task B2B_SucceedsAndLogsUserVerification(bool userVerified)
        {
            var registration = await RegisterB2BAsync(userVerified);
            Assert.True(registration.Success, registration.ErrorMessage);
            AssertB2BLog(userVerified, _authenticator.AaGuid);

            var (sessionId, challenge) = await B2BChallengeAsync("authentication");
            var login = await B2BService().VerifyAuthenticationAsync(new IB2BPasskeyService.AuthenticationVerifyRequest
            {
                SessionId = sessionId,
                ClientId = _b2bClient.ClientId,
                AssertionResponse = _authenticator.Assert(challenge, B2BSubject, userVerified)
            });
            Assert.True(login.Success, login.ErrorMessage);
            AssertB2BLog(userVerified, _authenticator.AaGuid);
        }

        /// <summary>ログのための読み取りに失敗しても、保存まで済んだ登録を失敗として返さない。</summary>
        [Fact]
        public async Task B2B_UnreadableFlags_DoNotFailRegistration()
        {
            var fido2 = new Mock<IFido2>();
            fido2.Setup(f => f.MakeNewCredentialAsync(It.IsAny<MakeNewCredentialParams>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RegisteredPublicKeyCredential { Id = [1], PublicKey = [2], AaGuid = _authenticator.AaGuid });
            var (sessionId, _) = await B2BChallengeAsync("registration");

            var result = await B2BService(fido2.Object).VerifyRegistrationAsync(new IB2BPasskeyService.RegistrationVerifyRequest
            {
                SessionId = sessionId,
                ClientId = _b2bClient.ClientId,
                AttestationResponse = new AuthenticatorAttestationRawResponse
                {
                    Id = "AQ",
                    RawId = [1],
                    Type = PublicKeyCredentialType.PublicKey,
                    Response = new AuthenticatorAttestationRawResponse.AttestationResponse
                    {
                        AttestationObject = Encoding.UTF8.GetBytes("broken"),
                        ClientDataJson = Encoding.UTF8.GetBytes("broken")
                    }
                }
            });

            Assert.True(result.Success, result.ErrorMessage);
            AssertB2BLog(null, _authenticator.AaGuid);
        }
    }
}
