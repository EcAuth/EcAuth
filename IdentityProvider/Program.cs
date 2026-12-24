using System.Reflection;
using Fido2NetLib;
using IdentityProvider.Constants;
using IdentityProvider.Data;
using IdentityProvider.Data.Seeders;
using IdentityProvider.Filters;
using IdentityProvider.Middlewares;
using IdentityProvider.Models;
using IdentityProvider.Security;
using IdentityProvider.Services;
using IdentityProvider.Services.Billing;
using Asp.Versioning;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();

// リバースプロキシ（Cloudflare）からの実クライアント IP 復元設定。
// 本番 API ホストは Cloudflare プロキシ配下にあり、さらに Azure App Service のプラットフォーム
// フロントエンドが TLS を終端して Kestrel へ転送する。Kestrel から見た「直前ホップ」は Cloudflare
// エッジではなく Azure フロントエンドになる点に注意。
//
// ForwardedHeaders ミドルウェアは、直前ホップの IP が信頼済み（KnownIPNetworks / KnownProxies に
// 含まれる）かどうかで転送ヘッダ適用の全体（For も Proto も）をゲートする。Cloudflare の CIDR だけを
// 登録すると、直前ホップ（Azure フロントエンド）が信頼外となり For/Proto いずれも適用されず、
//   - scheme が http のままになり OIDC discovery の issuer / jwks_uri が http:// で生成され、
//     JWKS が http→https リダイレクト 301 を返してフェデレーションが壊れる
//   - CF-Connecting-IP も復元されず IP ベースのレート制限が機能しない
// という二重の不具合になる（PR #418 / #429 で発生）。
//
// KnownIPNetworks / KnownProxies を両方空にするとトラストチェック自体が無効化され、全フォワーダを
// 信頼する（Azure 既定の ASPNETCORE_FORWARDEDHEADERS_ENABLED と同じ挙動）。これにより
//   - X-Forwarded-Proto から scheme=https を復元（issuer / jwks_uri が https に戻る）
//   - CF-Connecting-IP から実クライアント IP を復元（IP レート制限 / App Insights の client_IP）
// が成立する。CF-Connecting-IP 偽装によるレート制限回避は、本番のオリジンロック
// （Azure access restriction = Cloudflare IP 限定、ecauth-infrastructure #120）で防ぐ。これが
// 唯一かつ本来の信頼境界（旧 CloudflareOptions による KnownIPNetworks 限定は冗長な上、上記の
// 直前ホップ問題で実際には機能していなかったため撤去した）。
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Cloudflare は実クライアント IP を CF-Connecting-IP に単一値で格納する（X-Forwarded-For は多段で連なる）。
    options.ForwardedForHeaderName = "CF-Connecting-IP";
    options.ForwardLimit = null;

    // 直前ホップ（Azure フロントエンド）を信頼対象に含めるため、トラストチェックを無効化する。
    // 信頼境界は本番オリジンロック（#120）に一本化する。
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
// Host ヘッダの許可リスト（EcAuthDocs#102）。基本は appsettings の AllowedHosts
//（本番: *.ec-auth.io、Development: localhost 等）で、App Service の既定ホスト
//（WEBSITE_HOSTNAME）だけはコードで補完する。詳細は HostFilteringSetup を参照。
builder.Services.PostConfigure<HostFilteringOptions>(options =>
    HostFilteringSetup.AddWebsiteHostname(options, builder.Configuration));

builder.Services.AddScoped<IIssuerResolver, IssuerResolver>();
builder.Services.AddScoped<ITenantService, TenantService>();
// ecauth-website の PR プレビュー（stg-accounts の *.ecauth-website-stg.pages.dev 等）をテナント別のパターンで許可する（EcAuthDocs#159）。
// CORS・確認 URL・マジックリンク・課金の戻り先・パスキーページの戻り先、プレビュー redirect_uri 登録 API が共用する。
builder.Services.AddScoped<IPreviewOriginResolver, PreviewOriginResolver>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IAccountService, AccountService>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<IAuthorizationCodeService, AuthorizationCodeService>();
builder.Services.AddScoped<IExternalIdpTokenService, ExternalIdpTokenService>();
builder.Services.AddScoped<IExternalUserInfoService, ExternalUserInfoService>();
builder.Services.AddScoped<OrganizationFilter>();
builder.Services.AddHttpClient(); // HttpClientFactoryを有効化（ExternalUserInfoServiceで使用）
// AuthorizationCallbackController が外部 IdP のトークン交換 / userinfo 取得に使う。
// 開発環境（ローカルの MockIdP 等）では自己署名証明書を受け入れる。
// IHttpClientFactory はハンドラーをリクエスト間でプールするため、Cookie を無効にする。
// 有効のままだと、外部 IdP が返した Set-Cookie が CookieContainer に残り、別ユーザーの
// トークン交換 / userinfo リクエストに送られてしまう（以前はリクエストごとにハンドラーを作っていた）。
builder.Services.AddHttpClient(IdentityProvider.Controllers.AuthorizationCallbackController.ExternalIdpHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() =>
    {
        var handler = new HttpClientHandler { UseCookies = false };
        if (builder.Environment.IsDevelopment())
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }
        return handler;
    });

// B2Bパスキー認証関連サービス
builder.Services.AddScoped<IWebAuthnChallengeService, WebAuthnChallengeService>();
builder.Services.AddScoped<IB2BUserService, B2BUserService>();
builder.Services.AddScoped<IB2BPasskeyService, B2BPasskeyService>();

// B2C パスキー（EcAuth#602）関連サービス
builder.Services.AddScoped<IB2CPasskeyService, B2CPasskeyService>();
builder.Services.AddScoped<IB2CMemberService, B2CMemberService>();
builder.Services.Configure<B2CRateLimitOptions>(
    builder.Configuration.GetSection(B2CRateLimitOptions.SectionName));
builder.Services.AddSingleton<B2CRateLimiter>();
builder.Services.AddScoped<IdentityProvider.Filters.B2CRateLimitFilter>();

// Account 申込フロー（Phase D-1）関連サービス
builder.Services.AddScoped<ISignupService, SignupService>();
// サイト（Organization）払い出し。申込フローとマイページのサイト追加が共用する。
builder.Services.AddScoped<IOrganizationProvisioningService, OrganizationProvisioningService>();
// MAU 集計（EcAuthDocs#45）。記録は TokenService から、参照はマイページ API と ConsoleApp が共用する。
builder.Services.AddScoped<IMonthlyActiveUserRecorder, MonthlyActiveUserRecorder>();
builder.Services.AddScoped<IUsageReportService, UsageReportService>();
// メール送信プロバイダは Email:Provider で切替。既定は本番 / staging 用の SendGrid（HTTP API）。
// ローカル開発 / CI E2E では Email:Provider=Smtp で MailKit ベースの SmtpEmailService に切替え、
// mailpit（Smtp:Host / Smtp:Port）へ送信して実メール経路を検証する。
var emailProvider = builder.Configuration["Email:Provider"];
if (string.Equals(emailProvider, "Smtp", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<IEmailService, SmtpEmailService>();
}
else
{
    builder.Services.AddScoped<IEmailService, SendGridEmailService>();
}
// ブロックリストは不変のため singleton 登録（DisposableEmailChecker の設計）
builder.Services.AddSingleton<IDisposableEmailChecker, DisposableEmailChecker>();

// マジックリンクログイン（Phase D-2）関連サービス
// 時間・回数ポリシーは MagicLinkOptions に集約。未設定でも既定値で動作し、
// 構成セクション "MagicLink"（例: MagicLink__RetentionDays）があれば上書きされる。
builder.Services.Configure<MagicLinkOptions>(
    builder.Configuration.GetSection(MagicLinkOptions.SectionName));
builder.Services.AddScoped<IMagicLinkService, MagicLinkService>();
builder.Services.AddScoped<IPasskeyRegistrationTokenService, PasskeyRegistrationTokenService>();
// 期限切れトークン（マジックリンク / パスキー登録トークン）の日次クリーンアップ（既定の保持期間 7 日）
builder.Services.AddHostedService<MagicLinkCleanupService>();
builder.Services.AddHostedService<WebAuthnChallengeCleanupService>();

// 課金（EcAuthDocs#119）。フラグは既定 false なので、配線しなければ課金 API / Webhook は 404 のまま。
// Stripe の API キー等は StripeGateway がテナント別設定（Stripe:SecretKey:{tenant}）から読む。
// Billing:Provider=Fake はローカル / CI E2E 用で、Production では起動を拒否する（金銭を扱う経路にダミーを残さない）。
builder.Services.Configure<BillingOptions>(builder.Configuration.GetSection(BillingOptions.SectionName));
// 未知の値（書き間違い）は起動時に止める。黙って Stripe 扱いにすると、Fake のつもりの環境で本物の Stripe を叩きうる。
var billingProvider = BillingOptions.ResolveProvider(builder.Configuration[$"{BillingOptions.SectionName}:Provider"]);
if (billingProvider == BillingOptions.FakeProvider)
{
    if (builder.Environment.IsProduction())
    {
        throw new InvalidOperationException("Billing:Provider=Fake は Production 環境では使用できません。");
    }
    builder.Services.AddSingleton<FakeStripeGateway>();
    builder.Services.AddSingleton<IStripeGateway>(sp => sp.GetRequiredService<FakeStripeGateway>());
}
else
{
    builder.Services.AddSingleton<IStripeGateway, StripeGateway>();
}
builder.Services.AddSingleton<IPricingCalculator, PricingCalculator>();
builder.Services.AddScoped<IPricingPlanResolver, PricingPlanResolver>();
builder.Services.AddScoped<IBillingService, BillingService>();
// 月次請求（EcAuthDocs#119 PR-2）。ジョブは常に登録し、Billing:InvoicingEnabled が false の間は確認だけして何もしない。
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IMonthlyInvoicingService, MonthlyInvoicingService>();
builder.Services.AddHostedService<MonthlyInvoicingHostedService>();

// client_secret 等の保存時暗号化（EcAuthDocs#106）。
// Development はローカル例外として平文パススルー、それ以外は Key Vault の CryptographyClient で暗号化する。
// KeyVaultKeyId は非秘密の鍵 URL のため app_settings（ClientSecretProtection__KeyVaultKeyId）で渡す。
//
// 通常のデプロイ順序は「インフラ（鍵配線）→ アプリ」を維持する。ただし保険として、非 Development でも
// 鍵 URL が未設定の場合は例外で起動失敗させず PlaintextSecretProtector にフォールバックする。これにより
// 万一インフラ配線より先にアプリがデプロイされても、client_secret は現状どおり平文で動作し（元々平文の
// ため回帰なし）、鍵を設定した時点で暗号化へ自動的に切り替わる。フォールバック時は運用者が気づけるよう
// 起動ログ（stdout → AppServiceConsoleLogs）に警告を出す。
var clientSecretKeyVaultKeyId = builder.Configuration["ClientSecretProtection:KeyVaultKeyId"];
var usePlaintextSecretProtector = builder.Environment.IsDevelopment()
    || string.IsNullOrEmpty(clientSecretKeyVaultKeyId);
if (usePlaintextSecretProtector && !builder.Environment.IsDevelopment())
{
    Console.Error.WriteLine(
        "[WARN] ClientSecretProtection:KeyVaultKeyId が未設定のため PlaintextSecretProtector に" +
        "フォールバックします。client_secret は暗号化されません（鍵配線後に暗号化が有効化されます）。");
}
builder.Services.AddSecretProtection(options =>
{
    options.UsePlaintext = usePlaintextSecretProtector;
    options.KeyVaultKeyId = clientSecretKeyVaultKeyId;
});
// 起動直後に Key Vault 経路（MSI トークン・鍵・復号クライアント）を温める。新インスタンスの初回復号が
// 8 秒超かかり E2E がタイムアウトした（EcAuth#532 の本番 verify）ため。結果は /healthz が返し、
// デプロイ後の verify はこれを見て E2E の開始を待つ。平文フォールバック時は何もしない。
builder.Services.AddSingleton(new SecretProtectorWarmupState(enabled: !usePlaintextSecretProtector));
builder.Services.AddHostedService<SecretProtectorWarmupService>();

// データベース初期化（シーダー）
builder.Services.AddScoped<IDbSeeder, OrganizationClientSeeder>();
builder.Services.AddScoped<IDbSeeder, AccountsOrganizationSeeder>();
builder.Services.AddScoped<IDbSeeder, B2BPasskeySeeder>();
builder.Services.AddScoped<DbInitializer>();
// Fido2.NetLib設定（動的RP IDに対応するためリクエストごとに設定を変更する必要あり）
// ここではデフォルト設定を登録し、実際のRP IDはB2BPasskeyService内で動的に処理
builder.Services.AddSingleton<IFido2>(sp =>
{
    // デフォルト設定（実際の使用時はクライアントごとのRP IDを使用）
    var config = new Fido2Configuration
    {
        ServerDomain = builder.Configuration["Fido2:ServerDomain"] ?? "localhost",
        ServerName = builder.Configuration["Fido2:ServerName"] ?? "EcAuth",
        Origins = new HashSet<string> { builder.Configuration["Fido2:Origin"] ?? "https://localhost" }
    };
    return new Fido2(config);
});
// Add services to the container.
builder.Services.AddDbContext<EcAuthDbContext>((sp, options) =>
{
    var tenantService = sp.GetRequiredService<ITenantService>();
    options.UseSqlServer(
        builder.Configuration["ConnectionStrings:EcAuthDbContext"],
        sqlOptions =>
        {
            // リクエスト経路向けの上限（EcAuth#536）。起動時マイグレーションだけは
            // 下の MigrateAsync 呼び出しで個別に延ばす。
            sqlOptions.CommandTimeout(DatabaseResilience.RequestCommandTimeoutSeconds);

            // 一過性の接続断（10054 / 10053 / 233 / 40613 等）を再試行する。
            // タイムアウト（SqlException -2）は EF Core の既定で再試行対象外
            // （操作が完了していても投げられうるため）なので、CommandTimeout × 回数に膨らむことはない。
            // BeginTransactionAsync を張る経路は DatabaseResilience.ExecuteInRetryableUnitAsync で
            // 包む必要がある（包み忘れは DatabaseResilienceTests が検出する）。
            sqlOptions.EnableRetryOnFailure(
                maxRetryCount: DatabaseResilience.MaxRetryCount,
                maxRetryDelay: DatabaseResilience.MaxRetryDelay,
                errorNumbersToAdd: null);
        }
    );

    // EF Core 9のマイグレーション時の自動トランザクション管理警告を無視
    // 参照: https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-9.0/breaking-changes
    // これにより、マイグレーション内でDbContextを作成する既存のパターンが動作します
    options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.MigrationsUserTransactionWarning));
});
builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = new ApiVersion(1, 0);
    options.AssumeDefaultVersionWhenUnspecified = true;
    options.ReportApiVersions = true;
    options.ApiVersionReader = new UrlSegmentApiVersionReader();
}).AddApiExplorer(options =>
{
    options.SubstituteApiVersionInUrl = true;
});
// Platform API（テナント横断）の CORS 設定
builder.Services.AddCors(options =>
{
    options.AddPolicy(PlatformApiConstants.CorsPolicy, policy =>
    {
        var allowedOrigins = NormalizeOrigins(
            builder.Configuration.GetSection("PlatformApi:AllowedOrigins").Get<string[]>());
        if (allowedOrigins.Length == 0)
        {
            throw new InvalidOperationException("PlatformApi:AllowedOrigins が appsettings に定義されていません。");
        }
        policy.WithOrigins(allowedOrigins)
              .SetIsOriginAllowedToAllowWildcardSubdomains()
              .AllowAnyHeader()
              .WithMethods("GET", "OPTIONS");
    });

    // Account 申込 API（/api/signup）の CORS 設定。
    // 申込フォーム／確認ページはフロントエンド（Cloudflare Pages）から配信され、API は別ホスト
    // （accounts.ec-auth.io / stg-accounts.ec-auth.io）に露出するためクロスオリジンになる。
    // 本番フロントは ec-auth.io / www.ec-auth.io。staging プレビュー Pages など追加のオリジンは
    // Signup:AllowedOrigins（本番 Terraform app_settings で注入）で上書きする。
    // ※ accounts / stg-accounts は B2B パスキー org 用テナント（= API のホスト）であって
    //    フロントの配信元ではない点に注意（フォールバックには含めない）。
    options.AddPolicy(IdentityProvider.Controllers.SignupController.CorsPolicy, policy =>
    {
        var allowedOrigins = NormalizeOrigins(
            builder.Configuration.GetSection("Signup:AllowedOrigins").Get<string[]>());
        if (allowedOrigins.Length == 0)
        {
            allowedOrigins = new[] { "https://ec-auth.io", "https://www.ec-auth.io" };
        }
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .WithMethods("GET", "POST", "OPTIONS");
    });
});
// SignupApiCors にテナント別の PR プレビューのオリジンを足す（PreviewOriginCorsPolicyProvider）。
// AddCors が登録する DefaultCorsPolicyProvider を置き換え、内部で委譲する。
builder.Services.AddTransient<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider, PreviewOriginCorsPolicyProvider>();
builder.Services.AddControllers();
builder.Services.AddMvc();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Application Insights / OpenTelemetry
// 接続文字列は環境変数 APPLICATIONINSIGHTS_CONNECTION_STRING 経由で供給される。
// SDK は接続文字列未設定時に起動失敗例外を投げるため、設定がある場合のみ有効化する。
// （ローカル dev / CI 等では未設定 → SDK 無効、Azure staging/production では設定あり → 有効）
var appInsightsConnectionString =
    Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING");
if (!string.IsNullOrWhiteSpace(appInsightsConnectionString))
{
    builder.Services.AddOpenTelemetry().UseAzureMonitor();
}

var app = builder.Build();

// データベース初期化（シーダー実行）
using (var scope = app.Services.CreateScope())
{
    var dbInitializer = scope.ServiceProvider.GetRequiredService<DbInitializer>();
    var context = scope.ServiceProvider.GetRequiredService<EcAuthDbContext>();
    var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    try
    {
        // RUN_MIGRATIONS_ON_STARTUP=true の場合のみマイグレーションを自動適用する。
        // compose.yaml のみで設定しており、ローカル dev / CI / Azure の本番環境では適用されない。
        if (configuration.GetValue<bool>("RUN_MIGRATIONS_ON_STARTUP"))
        {
            logger.LogInformation("Applying database migrations on startup...");
            // backfill を含むマイグレーションはリクエスト経路の CommandTimeout では足りない。
            // この DbContext は続く DbInitializer と共有するため、完了後に既定へ戻す。
            context.Database.SetCommandTimeout(DatabaseResilience.MigrationCommandTimeoutSeconds);
            try
            {
                await context.Database.MigrateAsync();
            }
            finally
            {
                context.Database.SetCommandTimeout(null);
            }
        }

        await dbInitializer.InitializeAsync(context, configuration);
    }
    catch (Exception ex)
    {
        if (app.Environment.IsDevelopment())
        {
            // 開発環境ではシード失敗時に起動を停止（問題を即座に検知）
            logger.LogError(ex, "DbInitializer failed. Stopping application in Development environment.");
            throw;
        }
        else
        {
            // 本番環境ではシード失敗時も起動を継続（サービス可用性を優先）
            logger.LogError(ex, "DbInitializer failed. Continuing startup in Production environment.");
        }
    }
}

// Configure the HTTP request pipeline.

// リバースプロキシ（Cloudflare）からの実クライアント IP 復元。RemoteIpAddress を参照する
// 後続のミドルウェア・OpenTelemetry instrumentation（Application Insights の client_IP）より
// 前に置く必要があるため、パイプライン先頭で実行する。
app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// 静的ファイルの配信（B2Bパスキーテストページ用）
// 本番環境では DEFAULT_ORGANIZATION_TENANT_NAME のサブドメインからのリクエストのみ許可
if (app.Environment.IsProduction())
{
    var allowedTenant = Environment.GetEnvironmentVariable("DEFAULT_ORGANIZATION_TENANT_NAME") ?? "";
    app.UseWhen(
        context =>
        {
            var host = context.Request.Host.Host;
            var segments = host.Split('.');
            return segments.Length > 2 && segments[0].Equals(allowedTenant, StringComparison.OrdinalIgnoreCase);
        },
        appBuilder => appBuilder.UseStaticFiles()
    );
}
else
{
    app.UseStaticFiles();
}

// Platform API の CORS ミドルウェア（/platform/ パスのみ適用）
app.UseWhen(
    context => context.Request.Path.StartsWithSegments(PlatformApiConstants.PathPrefix),
    appBuilder => appBuilder.UseCors(PlatformApiConstants.CorsPolicy)
);

app.UseMiddleware<TenantMiddleware>();

// Account 申込 API（/api/signup）の CORS。Controller の [EnableCors] 属性で
// SignupController.CorsPolicy を適用するため、パイプラインに CORS ミドルウェアを配置する。
// PR プレビューの許可はテナント別（PreviewOriginCorsPolicyProvider が ITenantService を見る）なので、
// TenantMiddleware の後に置く。
app.UseCors();

// 開発環境ではHTTPSリダイレクトを無効化（E2Eテストのため）
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseAuthorization();

app.MapControllers();

// ヘルスチェックエンドポイント。
// version はビルド時に埋めた git SHA 付きの InformationalVersion（CI が -p:SourceRevisionId を渡す）。
// デプロイ直後は旧コンテナが応答し続ける窓があり（EcAuth#532 で旧プロセスが verify 開始後 10 秒近く
// 応答していた）、version を見ないと「温めたのは旧ビルド」になる。secret_protector は Key Vault 経路の
// 温まり具合（SecretProtectorWarmupService）。どちらも DB 疎通とは独立なので status には影響させない。
var informationalVersion = typeof(Program).Assembly
    .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?
    .InformationalVersion ?? "unknown";
app.MapGet("/healthz", async (EcAuthDbContext dbContext, SecretProtectorWarmupState warmup) =>
{
    var secretProtector = warmup.Status switch
    {
        SecretProtectorWarmupStatus.NotApplicable => "n/a",
        SecretProtectorWarmupStatus.Cold => "cold",
        SecretProtectorWarmupStatus.Warm => "warm",
        _ => "failed",
    };
    try
    {
        // データベース接続確認
        await dbContext.Database.CanConnectAsync();
        return Results.Ok(new
        {
            status = "healthy",
            database = "connected",
            version = informationalVersion,
            secret_protector = secretProtector,
        });
    }
    catch (Exception ex)
    {
        return Results.Json(
            new
            {
                status = "unhealthy",
                database = "disconnected",
                version = informationalVersion,
                secret_protector = secretProtector,
                error = ex.Message,
            },
            statusCode: 503
        );
    }
});

app.Run();

// CORS の WithOrigins は origin を完全一致（scheme + host + port）で比較するため、
// 末尾スラッシュ付き・前後空白・空値が混入するとマッチしない。設定ミス時の原因切り分けが
// 難しくなるのを避けるため、両 CORS ポリシーのフォールバック値を共通でサニタイズする。
// （正規化後に空かどうかの扱いは呼び出し側で判断する: PlatformApi は例外、Signup は既定値）
static string[] NormalizeOrigins(string[]? origins) =>
    (origins ?? Array.Empty<string>())
        .Select(o => o?.Trim().TrimEnd('/'))
        .Where(o => !string.IsNullOrWhiteSpace(o))
        .Select(o => o!)
        .Distinct()
        .ToArray();
