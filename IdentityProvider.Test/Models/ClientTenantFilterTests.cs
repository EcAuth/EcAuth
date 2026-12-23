using IdentityProvider.Models;
using IdentityProvider.Test.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IdentityProvider.Test.Models
{
    /// <summary>
    /// <see cref="Client"/> / <see cref="OpenIdProvider"/> のテナントフィルター（EcAuth#270 F-1 / F-4）を
    /// リレーショナルな SQLite で確かめる。
    /// </summary>
    public sealed class ClientTenantFilterTests : IDisposable
    {
        private readonly RetryingSqliteContext _db = new();

        public ClientTenantFilterTests()
        {
            var ctx = _db.Context;
            ctx.Organizations.AddRange(
                new Organization { Id = 1, Code = "own", Name = "Own", TenantName = "test-tenant" },
                new Organization { Id = 2, Code = "other", Name = "Other", TenantName = "other-tenant" },
                new Organization { Id = 3, Code = "deleted", Name = "Deleted", TenantName = "test-tenant", DeletedAt = DateTimeOffset.UtcNow });
            ctx.Clients.AddRange(
                NewClient(1, "own-client", 1),
                NewClient(2, "other-client", 2),
                NewClient(3, "deleted-client", 3),
                NewClient(4, "orphan-client", null));
            // どの Client も同じ名前の provider を持つ
            ctx.OpenIdProviders.AddRange(
                NewProvider(1, 1), NewProvider(2, 2), NewProvider(3, 3), NewProvider(4, 4), NewProvider(5, null));
            ctx.SaveChanges();
            ctx.ChangeTracker.Clear();
        }

        private static Client NewClient(int id, string clientId, int? organizationId) =>
            new() { Id = id, ClientId = clientId, ClientSecret = "s", AppName = "A", OrganizationId = organizationId };

        private static OpenIdProvider NewProvider(int id, int? clientId) =>
            new() { Id = id, Name = "google", IdpClientId = "i", IdpClientSecret = "s", ClientId = clientId };

        [Fact]
        public async Task Clients_OnlyActiveOrganizationOfCurrentTenantIsVisible()
        {
            Assert.Equal(new[] { 1 }, await _db.Context.Clients.Select(c => c.Id).ToListAsync());
            Assert.Equal(4, await _db.Context.Clients.IgnoreQueryFilters().CountAsync());
        }

        [Fact]
        public async Task OpenIdProviders_SearchByNameDoesNotReturnAnotherTenant()
        {
            var ids = await _db.Context.OpenIdProviders.Where(p => p.Name == "google").Select(p => p.Id).ToListAsync();

            Assert.Equal(new[] { 1 }, ids);
            Assert.Equal(5, await _db.Context.OpenIdProviders.IgnoreQueryFilters().CountAsync());
        }

        [Fact]
        public async Task DependentEntities_StayVisibleThroughFilteredClient()
        {
            // AuthorizationCode のフィルターは Client を辿る。Client にもフィルターが付いた後も、
            // 自テナントのコードだけが見えること
            foreach (var clientId in new[] { 1, 2, 3 })
            {
                _db.Context.AuthorizationCodes.Add(new AuthorizationCode
                {
                    Code = $"code-{clientId}",
                    Subject = "subject",
                    ClientId = clientId,
                    RedirectUri = "https://example.com/callback",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
                });
            }
            await _db.Context.SaveChangesAsync();
            _db.Context.ChangeTracker.Clear();

            var code = await _db.Context.AuthorizationCodes.Include(c => c.Client).SingleAsync();

            Assert.Equal("code-1", code.Code);
            Assert.Equal("own-client", code.Client?.ClientId);
        }

        public void Dispose() => _db.Dispose();
    }
}
