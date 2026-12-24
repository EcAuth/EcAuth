using IdentityProvider.Models;
using IdentityProvider.Services;
using IdentityProvider.Test.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace IdentityProvider.Test.Services
{
    /// <summary>
    /// B2C パスキーの土台（EcAuth#602）。ExecuteDelete・一意制約・連動削除を確かめるため SQLite で動かす。
    /// </summary>
    public class B2CPasskeyFoundationTests : IDisposable
    {
        private readonly RetryingSqliteContext _db;
        private readonly Client _client;

        public B2CPasskeyFoundationTests()
        {
            var tenant = new MockTenantService();
            _db = new RetryingSqliteContext(tenant);
            var organization = new Organization { Code = "shop", Name = "Shop", TenantName = tenant.TenantName };
            _client = new Client
            {
                ClientId = "shop-front",
                ClientSecret = "secret",
                AppName = "Shop",
                SubjectType = SubjectType.B2C,
                Organization = organization
            };
            _db.Context.Clients.Add(_client);
            _db.Context.SaveChanges();
        }

        public void Dispose() => _db.Dispose();

        private static WebAuthnChallengeService Service(EcAuthDbContext context) =>
            new(context, NullLogger<WebAuthnChallengeService>.Instance);

        private async Task<string> CreateRegistrationAsync()
        {
            var result = await Service(_db.Context).GenerateChallengeAsync(new IWebAuthnChallengeService.ChallengeRequest
            {
                Type = "registration",
                UserType = "b2c",
                Subject = "subject-1",
                RpId = "shop.example.com",
                ClientId = _client.Id,
                RegistrationContext = new B2CRegistrationContext("EXTERNAL", "EMAIL", true)
            });
            return result.SessionId;
        }

        [Fact]
        public async Task TakeChallenge_ReturnsStoredContext_AndOnlyOnce()
        {
            var sessionId = await CreateRegistrationAsync();

            var taken = await Service(_db.CreateSiblingContext()).TakeChallengeAsync(sessionId, "b2c", "registration");
            var again = await Service(_db.CreateSiblingContext()).TakeChallengeAsync(sessionId, "b2c", "registration");

            Assert.Equal(new B2CRegistrationContext("EXTERNAL", "EMAIL", true), taken!.RegistrationContext);
            Assert.Equal("subject-1", taken.Subject);
            Assert.Equal("shop-front", taken.Client!.ClientId);
            Assert.Null(again);
        }

        [Fact]
        public async Task TakeChallenge_LoserOfConcurrentRequest_GetsNull()
        {
            var sessionId = await CreateRegistrationAsync();
            var interceptor = new BeforeDeleteInterceptor(async () =>
                Assert.NotNull(await Service(_db.CreateSiblingContext()).TakeChallengeAsync(sessionId, "b2c", "registration")));
            using var loser = _db.CreateSiblingContext(interceptor);

            // 読んでから消すまでの間に、別の要求が同じチャレンジを消費する
            var result = await Service(loser).TakeChallengeAsync(sessionId, "b2c", "registration");

            Assert.True(interceptor.Fired);
            Assert.Null(result);
        }

        [Theory]
        [InlineData("b2b", "registration")]
        [InlineData("b2c", "authentication")]
        public async Task TakeChallenge_DifferentKind_DoesNotConsume(string userType, string type)
        {
            var sessionId = await CreateRegistrationAsync();

            Assert.Null(await Service(_db.Context).TakeChallengeAsync(sessionId, userType, type));
            Assert.NotNull(await Service(_db.Context).TakeChallengeAsync(sessionId, "b2c", "registration"));
        }

        [Fact]
        public async Task TakeChallenge_Expired_ReturnsNullAndDeletes()
        {
            _db.Context.WebAuthnChallenges.Add(NewChallenge("b2c", DateTimeOffset.UtcNow.AddMinutes(-1), "expired"));
            await _db.Context.SaveChangesAsync();

            Assert.Null(await Service(_db.Context).TakeChallengeAsync("expired", "b2c", "authentication"));
            Assert.Empty(await _db.CreateSiblingContext().WebAuthnChallenges.ToListAsync());
        }

        [Fact]
        public async Task CleanupTargets_AreOnlyOldB2CChallenges()
        {
            // SQLite は DateTimeOffset の大小比較を SQL に変換できないため、対象の選び方は InMemory で確かめる。
            using var context = TestDbContextHelper.CreateInMemoryContext();
            var now = DateTimeOffset.UtcNow;
            var old = now - WebAuthnChallengeCleanupService.Retention - TimeSpan.FromMinutes(1);
            context.WebAuthnChallenges.AddRange(
                NewChallenge("b2c", old, "b2c-old"),
                NewChallenge("b2c", now.AddMinutes(-1), "b2c-recent"),
                NewChallenge("b2b", old, "b2b-old"));
            await context.SaveChangesAsync();

            var targets = await WebAuthnChallengeCleanupService.SelectTargets(context, now).ToListAsync();

            Assert.Equal("b2c-old", Assert.Single(targets).SessionId);
        }

        [Fact]
        public void CleanupTargets_TranslateToSqlServer()
        {
            var options = new DbContextOptionsBuilder<EcAuthDbContext>().UseSqlServer("Server=unused").Options;
            using var context = new EcAuthDbContext(options, new MockTenantService());

            var sql = WebAuthnChallengeCleanupService.SelectTargets(context, DateTimeOffset.UtcNow).ToQueryString();

            Assert.Contains("[expires_at] <", sql);
            // テナントで絞らない（全テナント分を消す）
            Assert.DoesNotContain("tenant_name", sql);
        }

        [Fact]
        public async Task DeletingUser_DeletesPasskeys()
        {
            var user = new EcAuthUser { Subject = "u1", OrganizationId = _client.OrganizationId!.Value, ClientId = _client.ClientId };
            _db.Context.EcAuthUsers.Add(user);
            _db.Context.B2CPasskeyCredentials.Add(NewCredential("u1", 1));
            await _db.Context.SaveChangesAsync();

            await _db.Context.EcAuthUsers.Where(u => u.Subject == "u1").ExecuteDeleteAsync();

            Assert.Empty(await _db.CreateSiblingContext().B2CPasskeyCredentials.IgnoreQueryFilters().ToListAsync());
        }

        [Fact]
        public async Task CredentialId_IsUnique()
        {
            foreach (var subject in new[] { "u1", "u2" })
            {
                _db.Context.EcAuthUsers.Add(new EcAuthUser { Subject = subject, OrganizationId = _client.OrganizationId!.Value });
                _db.Context.B2CPasskeyCredentials.Add(NewCredential(subject, 1));
            }

            await Assert.ThrowsAsync<DbUpdateException>(() => _db.Context.SaveChangesAsync());
        }

        [Fact]
        public async Task Passkeys_OfOtherTenant_AreFiltered()
        {
            var other = new Organization { Code = "other", Name = "Other", TenantName = "other-tenant" };
            _db.Context.EcAuthUsers.Add(new EcAuthUser { Subject = "u1", Organization = other });
            _db.Context.B2CPasskeyCredentials.Add(NewCredential("u1", 1));
            await _db.Context.SaveChangesAsync();

            using var context = _db.CreateSiblingContext();
            Assert.Empty(await context.B2CPasskeyCredentials.ToListAsync());
            Assert.Single(await context.B2CPasskeyCredentials.IgnoreQueryFilters().ToListAsync());
        }

        private B2CPasskeyCredential NewCredential(string subject, byte id) => new()
        {
            EcAuthSubject = subject,
            CredentialId = [id],
            PublicKey = [1],
            ClientId = _client.Id,
            ResidentKey = true
        };

        private WebAuthnChallenge NewChallenge(string userType, DateTimeOffset expiresAt, string sessionId) => new()
        {
            Challenge = "c",
            SessionId = sessionId,
            Type = "authentication",
            UserType = userType,
            ClientId = _client.Id,
            ExpiresAt = expiresAt
        };
    }
}
