using System.Text;
using Fido2NetLib;
using Fido2NetLib.Objects;
using IdentityProvider.Exceptions;
using IdentityProvider.Models;
using IdentityProvider.Services;
using IdentityProvider.Test.TestHelpers;
using IdpUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace IdentityProvider.Test.Services
{
    /// <summary>
    /// B2C パスキーの登録とログイン（EcAuth#602）。署名の検証（Fido2）だけを差し替え、
    /// 会員の解決・チャレンジ・保存は実物を SQLite で動かす。
    /// </summary>
    public class B2CPasskeyServiceTests : IDisposable
    {
        private const string RpId = "shop.example.com";
        private const string Email = "taro@example.com";

        private readonly RetryingSqliteContext _db;
        private readonly Mock<IFido2> _fido2 = new();
        private readonly Client _client;
        private readonly Client _siblingClient;
        private byte[] _credentialId = [1, 2, 3];

        public B2CPasskeyServiceTests()
        {
            var tenant = new MockTenantService();
            _db = new RetryingSqliteContext(tenant);
            var organization = new Organization { Code = "shop", Name = "Shop", TenantName = tenant.TenantName };
            _client = NewClient("shop-front", organization);
            _siblingClient = NewClient("shop2-front", organization);
            _db.Context.Clients.AddRange(_client, _siblingClient);
            _db.Context.SaveChanges();
            _db.Context.ChangeTracker.Clear();

            _fido2.Setup(f => f.MakeNewCredentialAsync(It.IsAny<MakeNewCredentialParams>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new RegisteredPublicKeyCredential
                {
                    Id = _credentialId,
                    PublicKey = [9],
                    SignCount = 0,
                    Transports = [AuthenticatorTransport.Internal]
                });
            _fido2.Setup(f => f.MakeAssertionAsync(It.IsAny<MakeAssertionParams>(), It.IsAny<CancellationToken>()))
                .Returns(async (MakeAssertionParams p, CancellationToken ct) =>
                {
                    var owner = await p.IsUserHandleOwnerOfCredentialIdCallback(
                        new IsUserHandleOwnerOfCredentialIdParams(p.AssertionResponse.RawId, p.AssertionResponse.Response.UserHandle!), ct);
                    return owner ? new VerifyAssertionResult { SignCount = 7 } : throw new Fido2VerificationException("not owner");
                });
        }

        public void Dispose() => _db.Dispose();

        private static Client NewClient(string clientId, Organization organization) => new()
        {
            ClientId = clientId,
            ClientSecret = "secret",
            AppName = clientId,
            SubjectType = SubjectType.B2C,
            AllowedRpIds = [RpId],
            Organization = organization
        };

        private B2CPasskeyService Service(EcAuthDbContext? context = null)
        {
            context ??= _db.CreateSiblingContext();
            return new B2CPasskeyService(
                context,
                new WebAuthnChallengeService(context, NullLogger<WebAuthnChallengeService>.Instance),
                new UserService(context, NullLogger<UserService>.Instance),
                NullLogger<B2CPasskeyService>.Instance,
                _ => _fido2.Object);
        }

        private Task<IB2CPasskeyService.RegistrationOptionsResult> OptionsAsync(
            string customerId = "1", string email = Email, bool verified = false, Client? client = null) =>
            Service().CreateRegistrationOptionsAsync(client ?? _client, new IB2CPasskeyService.RegistrationOptionsRequest
            {
                RpId = RpId, CustomerId = customerId, Email = email, EmailVerified = verified
            });

        private Task<IB2CPasskeyService.RegistrationResult> VerifyAsync(string sessionId, Client? client = null, bool? rk = true) =>
            Service().VerifyRegistrationAsync(client ?? _client, sessionId, new AuthenticatorAttestationRawResponse
            {
                Id = "x", RawId = _credentialId, Type = PublicKeyCredentialType.PublicKey,
                Response = new AuthenticatorAttestationRawResponse.AttestationResponse { AttestationObject = [1], ClientDataJson = [1] },
                ClientExtensionResults = new AuthenticationExtensionsClientOutputs
                {
                    CredProps = rk == null ? null : new CredentialPropertiesOutput { Rk = rk.Value }
                }
            }, "iPhone");

        private async Task<string> RegisterAsync(
            byte credential, string customerId = "1", string email = Email, bool verified = false, Client? client = null)
        {
            _credentialId = [credential];
            var options = await OptionsAsync(customerId, email, verified, client);
            return (await VerifyAsync(options.SessionId, client)).Subject;
        }

        private async Task<string> LoginAsync(byte credential, string? userHandle, Client? client = null)
        {
            var service = Service();
            var options = await service.CreateAuthenticationOptionsAsync(client ?? _client, RpId);
            return await service.VerifyAuthenticationAsync(client ?? _client, options.SessionId, Assertion(credential, userHandle));
        }

        private static AuthenticatorAssertionRawResponse Assertion(byte credential, string? userHandle) => new()
        {
            Id = "x", RawId = [credential], Type = PublicKeyCredentialType.PublicKey,
            Response = new AuthenticatorAssertionRawResponse.AssertionResponse
            {
                AuthenticatorData = [1], ClientDataJson = [1], Signature = [1],
                UserHandle = userHandle == null ? null : Encoding.UTF8.GetBytes(userHandle)
            },
            ClientExtensionResults = new AuthenticationExtensionsClientOutputs()
        };

        [Fact]
        public async Task Register_NewMember_SavesUserIdentityAndCredential()
        {
            var options = await OptionsAsync(verified: true);

            // 認証器に渡す値
            Assert.Equal(ResidentKeyRequirement.Required, options.Options.AuthenticatorSelection!.ResidentKey);
            Assert.Null(options.Options.AuthenticatorSelection.AuthenticatorAttachment);
            Assert.True(options.Options.Extensions!.CredProps);
            Assert.Equal(Email, options.Options.User.Name);
            // verify までユーザーは作らない
            Assert.Empty(await _db.CreateSiblingContext().EcAuthUsers.ToListAsync());

            var result = await VerifyAsync(options.SessionId);

            Assert.Equal(Encoding.UTF8.GetString(options.Options.User.Id), result.Subject);
            using var db = _db.CreateSiblingContext();
            var user = await db.EcAuthUsers.SingleAsync();
            Assert.Equal((result.Subject, "shop-front", EmailHashUtil.HashEmail(Email), EmailHashUtil.HashEmail(Email)),
                (user.Subject, user.ClientId, user.EmailHash, user.VerifiedEmailHash));
            var identity = await db.EcAuthUserIdentities.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(("client:shop-front", ExternalIdHasher.Hash("customer:1")), (identity.IssuerKey, identity.ExternalId));
            var credential = await db.B2CPasskeyCredentials.SingleAsync();
            Assert.Equal((result.Subject, _client.Id, true, "iPhone"),
                (credential.EcAuthSubject, credential.ClientId, credential.ResidentKey, credential.DeviceName));
            // 会員は旧テーブルに書かない
            Assert.Empty(await db.ExternalIdpMappings.IgnoreQueryFilters().ToListAsync());
        }

        [Fact]
        public async Task Register_SecondPasskey_UsesSameSubjectAndExcludesExisting()
        {
            var subject = await RegisterAsync(1);

            var options = await OptionsAsync();

            Assert.Equal(subject, Encoding.UTF8.GetString(options.Options.User.Id));
            Assert.Equal([1], Assert.Single(options.Options.ExcludeCredentials).Id);
            _credentialId = [2];
            Assert.Equal(subject, (await VerifyAsync(options.SessionId)).Subject);
        }

        [Theory]
        [InlineData(true, true, true)]
        [InlineData(true, false, false)]  // 会員側が未確認
        [InlineData(false, true, false)]  // 既存ユーザー側が未確認
        public async Task Register_MergesOnlyWhenBothEmailsAreVerified(bool existingVerified, bool memberVerified, bool merged)
        {
            using (var db = _db.CreateSiblingContext())
            {
                db.EcAuthUsers.Add(new EcAuthUser
                {
                    Subject = "social", OrganizationId = _client.OrganizationId!.Value, ClientId = _client.ClientId,
                    EmailHash = EmailHashUtil.HashEmail(Email),
                    VerifiedEmailHash = existingVerified ? EmailHashUtil.HashEmail(Email) : null
                });
                await db.SaveChangesAsync();
            }

            var subject = await RegisterAsync(1, verified: memberVerified);

            Assert.Equal(merged, subject == "social");
        }

        [Fact]
        public async Task Register_SameMemberCompletedElsewhere_ReturnsConflictAndSavesNothing()
        {
            var first = await OptionsAsync();
            var second = await OptionsAsync();
            _credentialId = [1];
            await VerifyAsync(first.SessionId);
            _credentialId = [2];

            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => VerifyAsync(second.SessionId));

            Assert.Equal((409, "registration_conflict"), (ex.StatusCode, ex.Error));
            using var db = _db.CreateSiblingContext();
            Assert.Single(await db.EcAuthUsers.ToListAsync());
            Assert.Equal([1], (await db.B2CPasskeyCredentials.SingleAsync()).CredentialId);
            // 保存しなかったときも、チャレンジは使い終わりにする
            Assert.Empty(await db.WebAuthnChallenges.ToListAsync());
        }

        [Fact]
        public async Task Register_AlreadyRegisteredCredential_ReturnsConflict()
        {
            await RegisterAsync(1);
            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => RegisterAsync(1, customerId: "2", email: "b@example.com"));
            Assert.Equal(409, ex.StatusCode);
        }

        [Fact]
        public async Task Register_FailedVerification_ConsumesChallenge()
        {
            var options = await OptionsAsync();
            _fido2.Setup(f => f.MakeNewCredentialAsync(It.IsAny<MakeNewCredentialParams>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new Fido2VerificationException("内部の詳細"));

            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => VerifyAsync(options.SessionId));

            Assert.DoesNotContain("内部の詳細", ex.Message);
            Assert.Empty(await _db.CreateSiblingContext().WebAuthnChallenges.ToListAsync());
        }

        /// <summary>検証の途中（保存の前）に、別の要求で会員が変わる。</summary>
        private void DuringVerification(Func<B2CMemberService, Task> change) =>
            _fido2.Setup(f => f.MakeNewCredentialAsync(It.IsAny<MakeNewCredentialParams>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    await change(new B2CMemberService(_db.CreateSiblingContext(), NullLogger<B2CMemberService>.Instance));
                    return new RegisteredPublicKeyCredential { Id = _credentialId, PublicKey = [9] };
                });

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // まだユーザーが無い会員
        public async Task Register_MemberWithdrawsDuringVerification_DoesNotBringBackData(bool alreadyRegistered)
        {
            if (alreadyRegistered)
            {
                await RegisterAsync(1);
            }
            var options = await OptionsAsync();
            _credentialId = [2];
            DuringVerification(members => members.DeleteMemberAsync(_client, "1"));

            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => VerifyAsync(options.SessionId));

            Assert.Equal(409, ex.StatusCode);
            using var db = _db.CreateSiblingContext();
            Assert.Empty(await db.EcAuthUsers.ToListAsync());
            Assert.Empty(await db.B2CPasskeyCredentials.ToListAsync());
        }

        [Fact]
        public async Task Register_EmailChangesDuringVerification_KeepsNewEmailUnverified()
        {
            await RegisterAsync(1, verified: true);
            var options = await OptionsAsync(verified: true);
            _credentialId = [2];
            DuringVerification(members => members.ChangeEmailAsync(_client, "1", "new@example.com"));

            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => VerifyAsync(options.SessionId));

            Assert.Equal(409, ex.StatusCode);
            var user = await _db.CreateSiblingContext().EcAuthUsers.SingleAsync();
            Assert.Equal((EmailHashUtil.HashEmail("new@example.com"), null), (user.EmailHash, user.VerifiedEmailHash));
        }

        [Fact]
        public async Task Register_ChallengeOfOtherClient_IsRejected()
        {
            var options = await OptionsAsync();
            await Assert.ThrowsAsync<B2CPasskeyException>(() => VerifyAsync(options.SessionId, _siblingClient));
        }

        [Theory]
        [InlineData("", Email, RpId)]
        [InlineData("1", " ", RpId)]
        [InlineData("1", Email, "other.example.com")]
        public async Task RegisterOptions_InvalidInput_IsRejected(string customerId, string email, string rpId)
        {
            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => Service().CreateRegistrationOptionsAsync(_client,
                new IB2CPasskeyService.RegistrationOptionsRequest { RpId = rpId, CustomerId = customerId, Email = email }));
            Assert.Equal((400, "invalid_request"), (ex.StatusCode, ex.Error));
        }

        [Fact]
        public async Task SameCustomerIdAndEmail_OnAnotherClient_IsAnotherUser()
        {
            var a = await RegisterAsync(1, verified: true);
            var b = await RegisterAsync(2, verified: true, client: _siblingClient);
            Assert.NotEqual(a, b);
        }

        [Fact]
        public async Task Login_ReturnsSubjectAndUpdatesSignCount()
        {
            var subject = await RegisterAsync(1);

            Assert.Equal(subject, await LoginAsync(1, subject));

            var credential = await _db.CreateSiblingContext().B2CPasskeyCredentials.SingleAsync();
            Assert.Equal(7u, credential.SignCount);
            Assert.NotNull(credential.LastUsedAt);
        }

        [Fact]
        public async Task LoginOptions_RevealNothingAboutRegisteredPasskeys()
        {
            await RegisterAsync(1);
            var result = await Service().CreateAuthenticationOptionsAsync(_client, RpId.ToUpperInvariant());
            Assert.Empty(result.Options.AllowCredentials);
            Assert.Equal(RpId, result.Options.RpId);
        }

        [Fact]
        public async Task Login_SameSessionTwice_IsRejected()
        {
            var subject = await RegisterAsync(1);
            var options = await Service().CreateAuthenticationOptionsAsync(_client, RpId);
            await Service().VerifyAuthenticationAsync(_client, options.SessionId, Assertion(1, subject));

            await Assert.ThrowsAsync<B2CPasskeyException>(() =>
                Service().VerifyAuthenticationAsync(_client, options.SessionId, Assertion(1, subject)));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("someone-else")]
        public async Task Login_WithoutOwnersUserHandle_IsRejected(string? userHandle)
        {
            await RegisterAsync(1);
            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => LoginAsync(1, userHandle));
            Assert.Equal("invalid_request", ex.Error);
        }

        [Fact]
        public async Task Login_CredentialOfSiblingClient_IsRejectedButNotUnknown()
        {
            // 同じ RP ID の別サイトのパスキー。unknown_credential を返すと、端末の候補から消されうる
            var subject = await RegisterAsync(1, client: _siblingClient);
            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => LoginAsync(1, subject));
            Assert.Equal("invalid_request", ex.Error);
        }

        [Fact]
        public async Task Login_AdminPasskey_IsRejectedButNotUnknown()
        {
            using (var db = _db.CreateSiblingContext())
            {
                db.B2BUsers.Add(new B2BUser { Subject = "admin", OrganizationId = _client.OrganizationId!.Value });
                db.B2BPasskeyCredentials.Add(new B2BPasskeyCredential
                {
                    B2BSubject = "admin", CredentialId = [5], PublicKey = [1], ClientId = _client.Id
                });
                await db.SaveChangesAsync();
            }
            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => LoginAsync(5, "admin"));
            Assert.Equal((400, "b2b_credential"), (ex.StatusCode, ex.Error));
        }

        [Fact]
        public async Task Login_UnregisteredCredential_IsUnknown()
        {
            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => LoginAsync(9, "x"));
            Assert.Equal((400, "unknown_credential"), (ex.StatusCode, ex.Error));
        }
    }
}
