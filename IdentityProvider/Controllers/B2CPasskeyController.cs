using System.Diagnostics;
using System.Text.Json.Serialization;
using Asp.Versioning;
using Fido2NetLib;
using IdentityProvider.Exceptions;
using IdentityProvider.Filters;
using IdentityProvider.Models;
using IdentityProvider.Security;
using IdentityProvider.Services;
using IdpUtilities.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace IdentityProvider.Controllers
{
    /// <summary>
    /// B2C（EC サイトの顧客）のパスキー API（EcAuth#602）。EC-CUBE プラグインのサーバーから呼ぶ。
    /// 値はすべて本文で受け取る（client_secret や customer_id を URL に載せるとアクセスログに残りうる）。
    /// </summary>
    [Route("v{version:apiVersion}/b2c/passkey")]
    [ApiController]
    [ApiVersion("1.0")]
    [NoStore]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ServiceFilter<B2CRateLimitFilter>]
    public class B2CPasskeyController : ControllerBase
    {
        private const int MaxRequestBodyBytes = 64 * 1024;
        private const int MaxStateLength = 500;

        private readonly IB2CPasskeyService _passkeyService;
        private readonly IAuthorizationCodeService _authorizationCodeService;
        private readonly EcAuthDbContext _context;
        private readonly ISecretProtector _secretProtector;
        private readonly IConfiguration _configuration;
        private readonly ILogger<B2CPasskeyController> _logger;

        public B2CPasskeyController(
            IB2CPasskeyService passkeyService,
            IAuthorizationCodeService authorizationCodeService,
            EcAuthDbContext context,
            ISecretProtector secretProtector,
            IConfiguration configuration,
            ILogger<B2CPasskeyController> logger)
        {
            _passkeyService = passkeyService;
            _authorizationCodeService = authorizationCodeService;
            _context = context;
            _secretProtector = secretProtector;
            _configuration = configuration;
            _logger = logger;
        }

        public class RegisterOptionsRequest : IB2CClientRequest
        {
            [JsonPropertyName("client_id")]
            public string ClientId { get; set; } = string.Empty;
            [JsonPropertyName("client_secret")]
            public string ClientSecret { get; set; } = string.Empty;
            [JsonPropertyName("rp_id")]
            public string RpId { get; set; } = string.Empty;
            /// <summary>EC-CUBE の会員 ID。</summary>
            [JsonPropertyName("customer_id")]
            public string CustomerId { get; set; } = string.Empty;
            [JsonPropertyName("email")]
            public string Email { get; set; } = string.Empty;
            /// <summary>
            /// 会員が確認メールのリンクを開いて、このメールアドレスを確認済みのときだけ true。
            /// true にすると、同じメールアドレスの確認済みユーザーに自動で統合される。
            /// </summary>
            [JsonPropertyName("email_verified")]
            public bool EmailVerified { get; set; }
            [JsonPropertyName("display_name")]
            public string? DisplayName { get; set; }
        }

        public class RegisterVerifyRequest : IB2CClientRequest
        {
            [JsonPropertyName("client_id")]
            public string ClientId { get; set; } = string.Empty;
            [JsonPropertyName("client_secret")]
            public string ClientSecret { get; set; } = string.Empty;
            [JsonPropertyName("session_id")]
            public string SessionId { get; set; } = string.Empty;
            [JsonPropertyName("device_name")]
            public string? DeviceName { get; set; }
            [JsonPropertyName("response")]
            public AuthenticatorAttestationRawResponse Response { get; set; } = null!;
        }

        public class AuthenticateOptionsRequest : IB2CClientRequest
        {
            [JsonPropertyName("client_id")]
            public string ClientId { get; set; } = string.Empty;
            [JsonPropertyName("rp_id")]
            public string RpId { get; set; } = string.Empty;
        }

        public class AuthenticateVerifyRequest : IB2CClientRequest
        {
            [JsonPropertyName("client_id")]
            public string ClientId { get; set; } = string.Empty;
            [JsonPropertyName("session_id")]
            public string SessionId { get; set; } = string.Empty;
            [JsonPropertyName("redirect_uri")]
            public string RedirectUri { get; set; } = string.Empty;
            [JsonPropertyName("state")]
            public string? State { get; set; }
            [JsonPropertyName("code_challenge")]
            public string? CodeChallenge { get; set; }
            [JsonPropertyName("code_challenge_method")]
            public string? CodeChallengeMethod { get; set; }
            [JsonPropertyName("response")]
            public AuthenticatorAssertionRawResponse Response { get; set; } = null!;
        }

        /// <summary>登録のチャレンジを発行する。</summary>
        [HttpPost("register/options")]
        public Task<IActionResult> RegisterOptions([FromBody] RegisterOptionsRequest request) => HandleAsync(async () =>
        {
            var client = await AuthenticateClientAsync(request.ClientId, request.ClientSecret);
            var result = await _passkeyService.CreateRegistrationOptionsAsync(client, new IB2CPasskeyService.RegistrationOptionsRequest
            {
                RpId = request.RpId,
                CustomerId = request.CustomerId,
                Email = request.Email,
                EmailVerified = request.EmailVerified,
                DisplayName = request.DisplayName
            });
            return Ok(new { session_id = result.SessionId, options = result.Options });
        });

        /// <summary>登録を検証して保存する。返した <c>subject</c> をプラグインが会員に記録する。</summary>
        [HttpPost("register/verify")]
        public Task<IActionResult> RegisterVerify([FromBody] RegisterVerifyRequest request) => HandleAsync(async () =>
        {
            var client = await AuthenticateClientAsync(request.ClientId, request.ClientSecret);
            RequireCeremonyResponse(request.SessionId, request.Response?.RawId);
            var result = await _passkeyService.VerifyRegistrationAsync(
                client, request.SessionId, request.Response!, request.DeviceName);
            return Ok(new { success = true, credential_id = result.CredentialId, subject = result.Subject });
        });

        /// <summary>ログインのチャレンジを発行する。会員を特定する値は受け取らない。</summary>
        [HttpPost("authenticate/options")]
        public Task<IActionResult> AuthenticateOptions([FromBody] AuthenticateOptionsRequest request) => HandleAsync(async () =>
        {
            var client = await FindClientAsync(request.ClientId);
            var result = await _passkeyService.CreateAuthenticationOptionsAsync(client, request.RpId);
            return Ok(new { session_id = result.SessionId, options = result.Options });
        });

        /// <summary>ログインを検証し、認可コードを発行する。</summary>
        [HttpPost("authenticate/verify")]
        public Task<IActionResult> AuthenticateVerify([FromBody] AuthenticateVerifyRequest request) => HandleAsync(async () =>
        {
            // 入力の誤りでチャレンジを無駄に消費しないよう、確かめられるものは先に確かめる
            var client = await FindClientAsync(request.ClientId);
            RequireCeremonyResponse(request.SessionId, request.Response?.RawId);
            if (!client.RedirectUris.Any(r => r.Uri == request.RedirectUri))
            {
                throw InvalidRequest("redirect_uri が許可されていません。");
            }
            if (request.State?.Length > MaxStateLength)
            {
                throw InvalidRequest($"state は {MaxStateLength} 文字以内で指定してください。");
            }
            ValidatePkce(request);

            var subject = await _passkeyService.VerifyAuthenticationAsync(client, request.SessionId, request.Response!);

            var code = await _authorizationCodeService.GenerateAuthorizationCodeAsync(
                new IAuthorizationCodeService.AuthorizationCodeRequest
                {
                    Subject = subject,
                    ClientId = client.Id,
                    RedirectUri = request.RedirectUri,
                    State = request.State,
                    Scope = "openid",
                    SubjectType = SubjectType.B2C,
                    // 省略すると、MAU がソーシャルログインとして数えられる
                    AuthMethod = MonthlyActiveUserRecorder.AuthMethodB2CPasskey,
                    CodeChallenge = request.CodeChallenge,
                    CodeChallengeMethod = request.CodeChallengeMethod
                });

            var query = new Dictionary<string, string?> { ["code"] = code.Code };
            if (!string.IsNullOrEmpty(request.State))
            {
                query["state"] = request.State;
            }
            return Ok(new { redirect_url = QueryHelpers.AddQueryString(request.RedirectUri, query) });
        });

        private async Task<IActionResult> HandleAsync(Func<Task<IActionResult>> action)
        {
            try
            {
                return await action();
            }
            catch (B2CPasskeyException ex)
            {
                _logger.LogWarning("B2C passkey request rejected. Path: {Path}, Error: {Error}, Message: {Message}",
                    Request.Path, ex.Error, ex.Message);
                return StatusCode(ex.StatusCode, new { error = ex.Error, error_description = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in B2C passkey API. Path: {Path}", Request.Path);
                return StatusCode(500, new { error = "server_error", error_description = "サーバー内部エラーが発生しました。" });
            }
        }

        private async Task<Client> AuthenticateClientAsync(string clientId, string clientSecret)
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

        private async Task<Client> FindClientAsync(string clientId) =>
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
            : throw InvalidRequest("この Client ID ではお客様のパスキーを利用できません。お客様用の Client ID を設定してください。");

        private void ValidatePkce(AuthenticateVerifyRequest request)
        {
            if (string.IsNullOrEmpty(request.CodeChallenge))
            {
                if (PkcePolicy.IsRequired(_configuration))
                {
                    throw InvalidRequest("code_challenge が必要です。");
                }
                return;
            }
            if (!PkceValidator.IsValidChallengeFormat(request.CodeChallenge))
            {
                throw InvalidRequest("code_challenge の形式が不正です。");
            }
            if (!PkceValidator.IsSupportedMethod(request.CodeChallengeMethod))
            {
                throw InvalidRequest("code_challenge_method は S256 のみサポートします。");
            }
        }

        private static void RequireCeremonyResponse(string sessionId, byte[]? rawId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                throw InvalidRequest("session_id は必須です。");
            }
            if (rawId is not { Length: > 0 })
            {
                throw InvalidRequest("response は必須です。");
            }
        }

        private static B2CPasskeyException InvalidRequest(string message) => new("invalid_request", message);

        private static B2CPasskeyException InvalidClient(string message) =>
            new("invalid_client", message, StatusCodes.Status401Unauthorized);
    }
}
