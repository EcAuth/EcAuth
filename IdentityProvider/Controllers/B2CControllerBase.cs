using System.Diagnostics;
using IdentityProvider.Exceptions;
using IdentityProvider.Filters;
using IdentityProvider.Models;
using IdpUtilities.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IdentityProvider.Controllers
{
    /// <summary>
    /// B2C API（EcAuth#602）の共通処理。EC-CUBE プラグインのサーバーから呼ばれる。
    /// 値はすべて本文で受け取る（client_secret や customer_id を URL に載せるとアクセスログに残りうる）。
    /// </summary>
    [ApiController]
    [NoStore]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ServiceFilter<B2CRateLimitFilter>]
    public abstract class B2CControllerBase : ControllerBase
    {
        private const int MaxRequestBodyBytes = 64 * 1024;

        private readonly EcAuthDbContext _context;
        private readonly ISecretProtector _secretProtector;
        private readonly ILogger _logger;

        protected B2CControllerBase(EcAuthDbContext context, ISecretProtector secretProtector, ILogger logger)
        {
            _context = context;
            _secretProtector = secretProtector;
            _logger = logger;
        }

        protected async Task<IActionResult> HandleAsync(Func<Task<IActionResult>> action)
        {
            try
            {
                return await action();
            }
            catch (B2CPasskeyException ex)
            {
                _logger.LogWarning("B2C request rejected. Path: {Path}, Error: {Error}, Message: {Message}",
                    Request.Path, ex.Error, ex.Message);
                return StatusCode(ex.StatusCode, new { error = ex.Error, error_description = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in B2C API. Path: {Path}", Request.Path);
                return StatusCode(500, new { error = "server_error", error_description = "サーバー内部エラーが発生しました。" });
            }
        }

        protected async Task<Client> AuthenticateClientAsync(string clientId, string clientSecret)
        {
            var client = await FindClientOrDefaultAsync(clientId);
            // client_id と client_secret のどちらが違うかは返さない
            if (client?.ClientSecret == null
                || string.IsNullOrWhiteSpace(clientSecret)
                || !await _secretProtector.VerifyAsync(clientSecret, client.ClientSecret))
            {
                throw InvalidClient("クライアント認証に失敗しました。");
            }
            return EnsureB2C(client);
        }

        protected async Task<Client> FindClientAsync(string clientId) =>
            EnsureB2C(await FindClientOrDefaultAsync(clientId) ?? throw InvalidClient("クライアントが見つかりません。"));

        private async Task<Client?> FindClientOrDefaultAsync(string clientId)
        {
            if (string.IsNullOrWhiteSpace(clientId))
            {
                throw InvalidRequest("client_id は必須です。");
            }
            var client = await _context.Clients
                .IgnoreQueryFilters()
                .ExcludeDeletedOrganizations()
                .Include(c => c.Organization)
                .Include(c => c.RedirectUris)
                .FirstOrDefaultAsync(c => c.ClientId == clientId);
            Activity.Current?.SetTag("client.id", client?.ClientId);
            return client;
        }

        /// <summary>1 サイトに管理者用とお客様用の Client があり（EcAuth#603）、設定で取り違えうる。</summary>
        private static Client EnsureB2C(Client client) => client.SubjectType == SubjectType.B2C
            ? client
            : throw InvalidRequest("この Client ID ではお客様向けの API を利用できません。お客様用の Client ID を設定してください。");

        protected static B2CPasskeyException InvalidRequest(string message) => new("invalid_request", message);

        protected static B2CPasskeyException InvalidClient(string message) =>
            new("invalid_client", message, StatusCodes.Status401Unauthorized);
    }
}
