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
    /// B2C（EC サイトの顧客）のパスキー API（EcAuth#602）。
    /// </summary>
    [Route("v{version:apiVersion}/b2c/passkey")]
    [ApiVersion("1.0")]
    public class B2CPasskeyController : B2CControllerBase
    {
        private const int MaxStateLength = 500;

        private readonly IB2CPasskeyService _passkeyService;
        private readonly IAuthorizationCodeService _authorizationCodeService;
        private readonly IB2CMemberService _memberService;
        private readonly IConfiguration _configuration;

        public B2CPasskeyController(
            IB2CPasskeyService passkeyService,
            IAuthorizationCodeService authorizationCodeService,
            IB2CMemberService memberService,
            EcAuthDbContext context,
            ISecretProtector secretProtector,
            IConfiguration configuration,
            ILogger<B2CPasskeyController> logger)
            : base(context, secretProtector, logger)
        {
            _passkeyService = passkeyService;
            _authorizationCodeService = authorizationCodeService;
            _memberService = memberService;
            _configuration = configuration;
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

        public class DeleteRequest : B2CUserController.MemberRequest
        {
            [JsonPropertyName("credential_id")]
            public string CredentialId { get; set; } = string.Empty;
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

        /// <summary>会員のパスキーの一覧。</summary>
        [HttpPost("list")]
        public Task<IActionResult> List([FromBody] B2CUserController.MemberRequest request) => HandleAsync(async () =>
        {
            var client = await AuthenticateClientAsync(request.ClientId, request.ClientSecret);
            var (subject, passkeys) = await _memberService.GetPasskeysAsync(client, request.CustomerId);
            return Ok(new
            {
                subject,
                passkeys = passkeys.Select(p => new
                {
                    credential_id = WebEncoders.Base64UrlEncode(p.CredentialId),
                    device_name = p.DeviceName,
                    aa_guid = p.AaGuid,
                    transports = p.Transports,
                    created_at = p.CreatedAt,
                    last_used_at = p.LastUsedAt
                })
            });
        });

        /// <summary>会員のパスキーを 1 つ削除する。</summary>
        [HttpPost("delete")]
        public Task<IActionResult> Delete([FromBody] DeleteRequest request) => HandleAsync(async () =>
        {
            var client = await AuthenticateClientAsync(request.ClientId, request.ClientSecret);
            if (!await _memberService.DeletePasskeyAsync(client, request.CustomerId, request.CredentialId))
            {
                throw new B2CPasskeyException("not_found", "パスキーが見つかりません。", StatusCodes.Status404NotFound);
            }
            return Ok(new { success = true });
        });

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

    }
}
