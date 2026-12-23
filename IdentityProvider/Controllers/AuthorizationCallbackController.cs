using IdentityProvider.Models;
using IdentityProvider.Services;
using IdpUtilities;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Web;
using System.Text.Json;

namespace IdentityProvider.Controllers
{
    [Route("v{version:apiVersion}/auth/callback")]
    [ApiVersion("1.0")]
    public class AuthorizationCallbackController : Controller
    {
        private readonly EcAuthDbContext _context;
        private readonly IAuthorizationCodeService _authorizationCodeService;
        private readonly IUserService _userService;
        private readonly IExternalIdpTokenService _externalIdpTokenService;
        private readonly ILogger<AuthorizationCallbackController> _logger;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;

        /// <summary>
        /// 外部 IdP（トークンエンドポイント / userinfo）との通信に使う名前付き HttpClient。
        /// 開発環境で自己署名証明書を受け入れる設定は Program.cs の登録側で行う。
        /// </summary>
        public const string ExternalIdpHttpClientName = "external-idp";

        public AuthorizationCallbackController(
            EcAuthDbContext context,
            IAuthorizationCodeService authorizationCodeService,
            IUserService userService,
            IExternalIdpTokenService externalIdpTokenService,
            ILogger<AuthorizationCallbackController> logger,
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration)
        {
            _context = context;
            _authorizationCodeService = authorizationCodeService;
            _userService = userService;
            _externalIdpTokenService = externalIdpTokenService;
            _logger = logger;
            _httpClientFactory = httpClientFactory;
            _configuration = configuration;
        }

        [HttpGet]
        /// <summary>IdP の Authorization endpoint からのコールバックを受け取ります。</summary>
        /// <remarks>
        /// IdP の Authorization endpoint からのコールバックを受け取り、認可画面を表示します。
        /// 認可された場合のパラメータは以下のとおり
        /// - code=<authorization_code>
        /// - state=<state>
        /// - scope=<scope>
        /// 認可されなかった場合のパラメータは以下のとおり
        /// - error=<error>
        /// - error_description=<error_description>
        /// - state=<state>
        /// </remarks>
        public async Task<IActionResult> Index([FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? scope, [FromQuery] string? error, [FromQuery] string? error_description)
        {
            try
            {
                ViewData["Code"] = code;
                ViewData["State"] = state;
                ViewData["Scope"] = scope;
                return View("Index");
            }
            catch (Exception ex)
            {
                System.IO.File.AppendAllText("logs/exceptions.log", ex.ToString());
                throw;
            }
        }

        [HttpPost]
        public async Task<IActionResult> Index([FromForm] string code, [FromForm] string state, [FromForm] string scope)
        {
            try
            {
                _logger.LogInformation("Authorization callback received with code: {Code}", code);

                // 1. State パラメータをデコード
                // seal 側（AuthorizationController）と解決経路を揃える。
                var password = _configuration["STATE_PASSWORD"];
                var options = new Iron.Options();
                var stateData = await Iron.Unseal<State>(state, password, options);

                // 2. OpenID Provider 情報を取得
                var identityProvider = await _context.OpenIdProviders
                    .IgnoreQueryFilters()
                    .Where(p => p.Id == stateData.OpenIdProviderId)
                    .FirstOrDefaultAsync();

                if (identityProvider == null)
                {
                    _logger.LogError("Identity provider not found: {ProviderId}", stateData.OpenIdProviderId);
                    return BadRequest("Identity provider not found");
                }

                // 2.1. ログイン先の Client を確認する。外部 IdP と通信してユーザーを作る前に確かめる
                // （従来は JIT プロビジョニングの後だったため、Client が無くてもユーザーが作られていた）。
                // State は封緘されているが、Client / Organization / OpenIdProvider の組が DB 上でも
                // 整合していることを確かめてからユーザープールを決める（EcAuthDocs#122）。
                // コールバックの URL は全テナント共通で、リクエストのテナントはログイン先と一致しない。
                // テナントのクエリフィルターは外し、State の値との突き合わせで境界を守る。
                var client = await _context.Clients
                    .IgnoreQueryFilters()
                    .ExcludeDeletedOrganizations()
                    .FirstOrDefaultAsync(c => c.Id == stateData.ClientId);

                if (client == null)
                {
                    _logger.LogError("Client not found: {ClientId}", stateData.ClientId);
                    return BadRequest("Client not found");
                }

                if (identityProvider.ClientId != client.Id || client.OrganizationId != stateData.OrganizationId)
                {
                    _logger.LogError(
                        "State is inconsistent with client. ClientId: {ClientId}, ProviderClientId: {ProviderClientId}, StateOrganizationId: {StateOrganizationId}, ClientOrganizationId: {ClientOrganizationId}",
                        client.Id, identityProvider.ClientId, stateData.OrganizationId, client.OrganizationId);
                    return BadRequest("Client not found");
                }

                // 3. 外部IdPのトークンエンドポイントを呼び出してアクセストークンを取得
                var tokenResponse = await ExchangeCodeForTokenAsync(identityProvider, code);
                if (tokenResponse == null || string.IsNullOrEmpty(tokenResponse.AccessToken))
                {
                    _logger.LogError("Failed to exchange code for access token");
                    return BadRequest("Failed to exchange authorization code");
                }

                // 4. 外部IdPのユーザー情報を取得
                var externalUserInfo = await GetExternalUserInfoAsync(identityProvider, tokenResponse.AccessToken);
                if (externalUserInfo == null)
                {
                    _logger.LogError("Failed to get user info from external provider");
                    return BadRequest("Failed to get user information");
                }

                // 5. JITプロビジョニング：ユーザーを取得または作成（ユーザープールは Client 単位。EcAuthDocs#122）
                EcAuthUser ecAuthUser;
                try
                {
                    ecAuthUser = await _userService.ResolveFederatedUserAsync(new IUserService.FederatedLoginRequest
                    {
                        Client = client,
                        Provider = identityProvider,
                        ExternalSubject = externalUserInfo.Subject,
                        Email = externalUserInfo.Email,
                        EmailVerified = externalUserInfo.EmailVerified
                    });
                }
                catch (UserPoolMismatchException)
                {
                    return BadRequest("Failed to resolve user");
                }

                // 5.1. 外部IdPトークンを保存
                await _externalIdpTokenService.SaveTokenAsync(new IExternalIdpTokenService.SaveTokenRequest
                {
                    EcAuthSubject = ecAuthUser.Subject,
                    ExternalProvider = identityProvider.Name,
                    AccessToken = tokenResponse.AccessToken,
                    RefreshToken = tokenResponse.RefreshToken,
                    ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(tokenResponse.ExpiresIn)
                });

                _logger.LogInformation("External IdP token saved for user {Subject} and provider {Provider}",
                    ecAuthUser.Subject, identityProvider.Name);

                // 6. EcAuth独自の認可コードを生成
                var authCodeRequest = new IAuthorizationCodeService.AuthorizationCodeRequest
                {
                    Subject = ecAuthUser.Subject,
                    ClientId = client.Id,
                    RedirectUri = stateData.RedirectUri,
                    Scope = stateData.Scope,
                    // クライアントから受け取った state を保存する（RFC 6749 Section 4.1.2）。
                    // 従来は封緘済みの内部 State（外部 IdP 往復用の Iron blob）をそのまま
                    // 保存しており、B2B パスキー経路（request.State）と意味が食い違っていた。
                    // 内部 State は誰も読まないうえ、認可コードの state 列（500 文字）を
                    // 圧迫し、State にプロパティを 1 つ足すだけで桁溢れで 500 になる状態だった。
                    State = stateData.ClientState,
                    ExpirationMinutes = 10,
                    SubjectType = SubjectType.B2C,  // B2C認証（外部IdPフェデレーション）
                    // PKCE: /v1/authorization で受け取り封緘した State から復元して認可コードに束縛する
                    CodeChallenge = stateData.CodeChallenge,
                    CodeChallengeMethod = stateData.CodeChallengeMethod
                };

                var authorizationCode = await _authorizationCodeService.GenerateAuthorizationCodeAsync(authCodeRequest);

                _logger.LogInformation("Generated EcAuth authorization code for user: {Subject}", ecAuthUser.Subject);

                // 7. クライアントにリダイレクト（EcAuth独自の認可コードを使用）
                // RFC 6749 Section 4.1.2: クライアントから受け取った state をそのまま返す
                var redirectUrl = $"{stateData.RedirectUri}?code={authorizationCode.Code}&scope={stateData.Scope}";
                if (!string.IsNullOrEmpty(stateData.ClientState))
                {
                    redirectUrl += $"&state={HttpUtility.UrlEncode(stateData.ClientState)}";
                }
                return Redirect(redirectUrl);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in authorization callback");
                return StatusCode(500, "Internal server error");
            }
        }

        /// <summary>
        /// トークンエンドポイントからのレスポンス
        /// </summary>
        private class TokenResponse
        {
            public string AccessToken { get; set; } = string.Empty;
            public string? RefreshToken { get; set; }
            public int ExpiresIn { get; set; }
        }

        /// <summary>
        /// 外部IdPの認可コードをアクセストークンに交換
        /// </summary>
        private async Task<TokenResponse?> ExchangeCodeForTokenAsync(OpenIdProvider provider, string code)
        {
            try
            {
                var client = _httpClientFactory.CreateClient(ExternalIdpHttpClientName);

                var tokenRequest = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    { "grant_type", "authorization_code" },
                    { "code", code },
                    { "redirect_uri", _configuration["DEFAULT_ORGANIZATION_REDIRECT_URI"] ?? "https://localhost:8081/v1/auth/callback" },
                    { "client_id", provider.IdpClientId },
                    { "client_secret", provider.IdpClientSecret }
                });

                var response = await client.PostAsync(provider.TokenEndpoint, tokenRequest);

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync();
                    _logger.LogError("Token exchange failed: {StatusCode}, {Content}",
                        response.StatusCode, errorContent);
                    return null;
                }

                var tokenContent = await response.Content.ReadAsStringAsync();
                var tokenData = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(tokenContent);

                if (tokenData?.ContainsKey("access_token") != true)
                {
                    _logger.LogError("Access token not found in token response");
                    return null;
                }

                var accessToken = tokenData["access_token"].GetString();
                if (string.IsNullOrEmpty(accessToken))
                {
                    _logger.LogError("Access token is null or empty");
                    return null;
                }

                var refreshToken = tokenData.ContainsKey("refresh_token")
                    ? tokenData["refresh_token"].GetString()
                    : null;

                var expiresIn = tokenData.ContainsKey("expires_in")
                    ? tokenData["expires_in"].GetInt32()
                    : 3600; // デフォルト1時間

                return new TokenResponse
                {
                    AccessToken = accessToken,
                    RefreshToken = refreshToken,
                    ExpiresIn = expiresIn
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception during token exchange");
                return null;
            }
        }

        /// <summary>
        /// OIDC の <c>email_verified</c> を真偽値として読む。仕様は JSON の boolean だが、
        /// 文字列 "true" を返す IdP もあるため両方を受け付ける。それ以外（欠落・null・不正値）は false。
        /// </summary>
        private static bool IsTrue(object? value) => value switch
        {
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.String } e => string.Equals(e.GetString(), "true", StringComparison.OrdinalIgnoreCase),
            bool b => b,
            _ => false
        };

        /// <summary>
        /// 外部IdPからユーザー情報を取得
        /// </summary>
        private async Task<ExternalUserInfo?> GetExternalUserInfoAsync(OpenIdProvider provider, string accessToken)
        {
            try
            {
                var client = _httpClientFactory.CreateClient(ExternalIdpHttpClientName);
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

                var response = await client.GetAsync(provider.UserinfoEndpoint);

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync();
                    _logger.LogError("UserInfo request failed: {StatusCode}, {Content}",
                        response.StatusCode, errorContent);
                    return null;
                }

                var userInfoContent = await response.Content.ReadAsStringAsync();
                var userInfo = JsonSerializer.Deserialize<Dictionary<string, object>>(userInfoContent);

                if (userInfo == null)
                {
                    _logger.LogError("Failed to parse user info response");
                    return null;
                }

                return new ExternalUserInfo
                {
                    Provider = provider.Name,
                    Subject = userInfo.ContainsKey("sub") ? userInfo["sub"].ToString() ?? "" : "",
                    Email = userInfo.ContainsKey("email") ? userInfo["email"].ToString() ?? "" : "",
                    EmailVerified = userInfo.TryGetValue("email_verified", out var emailVerified) && IsTrue(emailVerified)
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception during user info retrieval");
                return null;
            }
        }
    }
}
