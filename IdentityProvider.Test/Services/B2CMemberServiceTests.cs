using IdentityProvider.Exceptions;
using IdentityProvider.Models;
using IdentityProvider.Services;
using IdentityProvider.Test.TestHelpers;
using IdpUtilities;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace IdentityProvider.Test.Services
{
    /// <summary>B2C 会員のパスキー管理・メールアドレス変更・退会（EcAuth#602）。一括削除と連動削除を使うので SQLite で動かす。</summary>
    public class B2CMemberServiceTests : IDisposable
    {
        private const string Email = "taro@example.com";

        private readonly RetryingSqliteContext _db;
        private readonly Client _client;
        private readonly Client _siblingClient;

        public B2CMemberServiceTests()
        {
            var tenant = new MockTenantService();
            _db = new RetryingSqliteContext(tenant);
            var organization = new Organization { Code = "shop", Name = "Shop", TenantName = tenant.TenantName };
            _client = NewClient("shop-front", organization);
            _siblingClient = NewClient("shop2-front", organization);
            _db.Context.Clients.AddRange(_client, _siblingClient);
            _db.Context.SaveChanges();
        }

        public void Dispose() => _db.Dispose();

        private static Client NewClient(string clientId, Organization organization) => new()
        {
            ClientId = clientId, ClientSecret = "secret", AppName = clientId, SubjectType = SubjectType.B2C, Organization = organization
        };

        private B2CMemberService Service() => new(_db.CreateSiblingContext(), NullLogger<B2CMemberService>.Instance);

        private static string Hash(string customerId) => ExternalIdHasher.Hash($"customer:{customerId}");

        /// <summary>会員 1 人分のデータをひととおり作る。パスキーの ID は 1 バイト。</summary>
        private async Task AddMemberAsync(string subject, string customerId, byte credentialId, Client? client = null)
        {
            client ??= _client;
            using var db = _db.CreateSiblingContext();
            db.EcAuthUsers.Add(new EcAuthUser
            {
                Subject = subject, OrganizationId = client.OrganizationId!.Value, ClientId = client.ClientId,
                EmailHash = EmailHashUtil.HashEmail(Email), VerifiedEmailHash = EmailHashUtil.HashEmail(Email),
                EmailVerifiedAt = DateTimeOffset.UtcNow
            });
            db.EcAuthUserIdentities.AddRange(
                Identity(subject, customerId, client),
                new EcAuthUserIdentity { EcAuthSubject = subject, IssuerKey = $"idp:{client.ClientId}:google", ExternalId = subject, ClientId = client.ClientId });
            db.B2CPasskeyCredentials.Add(new B2CPasskeyCredential
            {
                EcAuthSubject = subject, CredentialId = [credentialId], PublicKey = [1], ClientId = client.Id
            });
            db.ExternalIdpTokens.Add(new ExternalIdpToken
            {
                EcAuthSubject = subject, ExternalProvider = "google", AccessToken = "t", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            });
            db.AccessTokens.Add(new AccessToken
            {
                Token = $"jti-{subject}", Subject = subject, SubjectType = SubjectType.B2C, ClientId = client.Id,
                CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(1)
            });
            db.AuthorizationCodes.Add(new AuthorizationCode
            {
                Code = $"code-{subject}", Subject = subject, SubjectType = SubjectType.B2C, ClientId = client.Id,
                RedirectUri = "https://shop.example.com/", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            });
            db.WebAuthnChallenges.Add(Pending(customerId, client));
            db.MonthlyActiveUsers.Add(new MonthlyActiveUser
            {
                OrganizationId = client.OrganizationId.Value, ClientId = client.Id, Subject = subject,
                SubjectType = SubjectType.B2C, AuthMethod = "b2c_passkey", YearMonth = "2026-12"
            });
            await db.SaveChangesAsync();
        }

        private static EcAuthUserIdentity Identity(string subject, string customerId, Client client) => new()
        {
            EcAuthSubject = subject, IssuerKey = B2CIssuerKey.ForClient(client.ClientId), ExternalId = Hash(customerId), ClientId = client.ClientId
        };

        private static WebAuthnChallenge Pending(string customerId, Client client, string email = Email) => new()
        {
            Challenge = "c", SessionId = Guid.NewGuid().ToString(), Type = "registration", UserType = "b2c",
            Subject = "pending", ClientId = client.Id, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            RegistrationContext = new B2CRegistrationContext(Hash(customerId), EmailHashUtil.HashEmail(email), true)
        };

        /// <summary>退会で消える 8 種類の行のうち、残っているテーブル名と件数。</summary>
        private async Task<Dictionary<string, int>> RowsAsync()
        {
            using var db = _db.CreateSiblingContext();
            return new Dictionary<string, int>
            {
                ["user"] = await db.EcAuthUsers.CountAsync(),
                ["identity"] = await db.EcAuthUserIdentities.CountAsync(),
                ["passkey"] = await db.B2CPasskeyCredentials.CountAsync(),
                ["idp_token"] = await db.ExternalIdpTokens.CountAsync(),
                ["access_token"] = await db.AccessTokens.CountAsync(),
                ["code"] = await db.AuthorizationCodes.CountAsync(),
                ["challenge"] = await db.WebAuthnChallenges.CountAsync()
            };
        }

        [Fact]
        public async Task DeleteMember_RemovesEverythingOfThatMemberOnly_AndKeepsMau()
        {
            await AddMemberAsync("u1", "1", 1);
            await AddMemberAsync("u2", "2", 2);
            await AddMemberAsync("u3", "1", 3, _siblingClient); // 別サイトの同じ会員番号

            await Service().DeleteMemberAsync(_client, "1");

            Assert.Equal(new Dictionary<string, int>
            {
                ["user"] = 2, ["identity"] = 4, ["passkey"] = 2, ["idp_token"] = 2, ["access_token"] = 2, ["code"] = 2, ["challenge"] = 2
            }, await RowsAsync());
            using var db = _db.CreateSiblingContext();
            Assert.False(await db.EcAuthUsers.AnyAsync(u => u.Subject == "u1"));
            Assert.Equal(3, await db.MonthlyActiveUsers.IgnoreQueryFilters().CountAsync());
        }

        [Fact]
        public async Task DeleteMember_CanBeRepeated_AndCancelsRegistrationOfMemberWithoutUser()
        {
            _db.Context.WebAuthnChallenges.Add(Pending("9", _client));
            await _db.Context.SaveChangesAsync();

            await Service().DeleteMemberAsync(_client, "9");
            await Service().DeleteMemberAsync(_client, "9");

            Assert.Equal(0, (await RowsAsync())["challenge"]);
        }

        [Fact]
        public async Task DeleteMember_ResentAfterRejoining_DoesNotDeleteCurrentMember()
        {
            // 会員 1 の退会が届かないうちに、同じ人が会員 5 として再入会し、同じユーザーに統合された
            await AddMemberAsync("u1", "1", 1);
            _db.Context.EcAuthUserIdentities.Add(Identity("u1", "5", _client));
            await _db.Context.SaveChangesAsync();

            await Service().DeleteMemberAsync(_client, "1");

            Assert.Null((await Service().GetPasskeysAsync(_client, "1")).Subject);
            var (subject, passkeys) = await Service().GetPasskeysAsync(_client, "5");
            Assert.Equal("u1", subject);
            Assert.Single(passkeys);

            await Service().DeleteMemberAsync(_client, "5");
            Assert.Equal(0, (await RowsAsync())["user"]);
        }

        [Fact]
        public async Task Passkeys_AreListedAndDeletedOnlyForTheOwner()
        {
            await AddMemberAsync("u1", "1", 1);
            await AddMemberAsync("u2", "2", 2);
            await AddMemberAsync("u3", "1", 3, _siblingClient);
            string Id(byte b) => WebEncoders.Base64UrlEncode([b]);

            var (subject, passkeys) = await Service().GetPasskeysAsync(_client, "1");
            Assert.Equal("u1", subject);
            Assert.Equal([1], Assert.Single(passkeys).CredentialId);
            Assert.Empty((await Service().GetPasskeysAsync(_client, "404")).Passkeys);

            Assert.False(await Service().DeletePasskeyAsync(_client, "1", Id(2)));      // 別の会員
            Assert.False(await Service().DeletePasskeyAsync(_client, "1", Id(3)));      // 別のサイト
            Assert.False(await Service().DeletePasskeyAsync(_client, "1", "壊れた値"));
            Assert.False(await Service().DeletePasskeyAsync(_client, "1", null!));
            Assert.Equal(3, (await RowsAsync())["passkey"]);

            Assert.True(await Service().DeletePasskeyAsync(_client, "1", Id(1)));
            Assert.Equal((2, 3), ((await RowsAsync())["passkey"], (await RowsAsync())["user"]));
        }

        [Theory]
        [InlineData("new@example.com", false)]
        [InlineData(" TARO@example.com ", true)] // 正規化すると同じ
        public async Task ChangeEmail_ClearsVerificationOnlyWhenChanged(string email, bool staysVerified)
        {
            await AddMemberAsync("u1", "1", 1);
            await AddMemberAsync("u2", "2", 2);

            await Service().ChangeEmailAsync(_client, "1", email);

            using var db = _db.CreateSiblingContext();
            var user = await db.EcAuthUsers.SingleAsync(u => u.Subject == "u1");
            Assert.Equal(EmailHashUtil.HashEmail(email), user.EmailHash);
            Assert.Equal(staysVerified, user.VerifiedEmailHash != null);
            Assert.Equal(staysVerified, user.EmailVerifiedAt != null);
            // 古いメールアドレスで始めた登録だけを取り消す
            Assert.Equal(staysVerified ? 2 : 1, await db.WebAuthnChallenges.CountAsync());
            Assert.NotNull((await db.EcAuthUsers.SingleAsync(u => u.Subject == "u2")).VerifiedEmailHash);
        }

        [Fact]
        public async Task ChangeEmail_UnknownMember_Succeeds() =>
            await Service().ChangeEmailAsync(_client, "404", Email);

        [Fact]
        public async Task DeleteMember_DoesNotCancelRegistrationWhoseEmailLooksLikeTheMember()
        {
            // メールアドレスと会員番号は同じ関数でハッシュ化するので、値だけで探すと取り違える
            _db.Context.WebAuthnChallenges.Add(Pending("2", _client, email: "customer:1"));
            await _db.Context.SaveChangesAsync();

            await Service().DeleteMemberAsync(_client, "1");

            Assert.Equal(1, (await RowsAsync())["challenge"]);
        }

        [Fact]
        public async Task CustomerId_IsRequired()
        {
            var ex = await Assert.ThrowsAsync<B2CPasskeyException>(() => Service().DeleteMemberAsync(_client, " "));
            Assert.Equal(400, ex.StatusCode);
        }
    }
}
