using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Asp.Versioning;
using IdentityProvider.Data;
using IdentityProvider.Exceptions;
using IdentityProvider.Filters;
using IdentityProvider.Models;
using IdentityProvider.Services;
using IdpUtilities.Security;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace IdentityProvider.Controllers
{
    /// <summary>
    /// マイページ（ec-auth.io）向けの Account API。
    /// AccessToken[SubjectType=Account] を必須とし、Account が管理する Organization の
    /// Client 情報（client_id / client_secret）の参照・secret 再生成を提供する。
    ///
    /// このエンドポイントは accounts / stg-accounts テナントでのみ機能する（Account トークンは
    /// これらのテナントのコンソール Client からのみ発行されるため、SubjectType.Account の
    /// 検証がテナント限定を担保する）。CORS は SignupApiCors（ec-auth.io / www）を流用する。
    /// </summary>
    [Route("v{version:apiVersion}/account")]
    [ApiController]
    [ApiVersion("1.0")]
    [EnableCors(SignupController.CorsPolicy)]
    // client_secret を返す経路があるため、レスポンスをキャッシュさせない。
    [NoStore]
    public class AccountController : ControllerBase
    {
        /// <summary>redirect_uri の登録上限。EC-CUBE 1 サイトあたり数件で足りる想定の安全弁。</summary>
        private const int MaxRedirectUris = 20;

        /// <summary>redirect_uri 1 件の最大長。ブラウザ・プロキシが安全に扱える範囲に合わせる。</summary>
        private const int MaxRedirectUriLength = 2048;

        /// <summary>RP ID の登録上限。</summary>
        private const int MaxAllowedRpIds = 20;

        /// <summary>Client 追加時の app_name の最大長（表示名なので UI が扱える範囲に抑える）。</summary>
        private const int MaxAppNameLength = 100;

        /// <summary>RP ID 1 件の最大長（RFC 1035 のドメイン名上限）。</summary>
        private const int MaxRpIdLength = 253;

        /// <summary>
        /// <c>Client.AllowedRpIdsJson</c> の <c>[MaxLength(2000)]</c> に合わせたシリアライズ後の上限。
        /// </summary>
        private const int MaxAllowedRpIdsJsonLength = 2000;

        private readonly EcAuthDbContext _context;
        private readonly ITokenService _tokenService;
        private readonly IAccountService _accountService;
        private readonly ISecretProtector _secretProtector;
        private readonly IOrganizationProvisioningService _provisioning;
        private readonly IUsageReportService _usageReport;
        private readonly ILogger<AccountController> _logger;

        public AccountController(
            EcAuthDbContext context,
            ITokenService tokenService,
            IAccountService accountService,
            ISecretProtector secretProtector,
            IOrganizationProvisioningService provisioning,
            IUsageReportService usageReport,
            ILogger<AccountController> logger)
        {
            _context = context;
            _tokenService = tokenService;
            _accountService = accountService;
            _secretProtector = secretProtector;
            _provisioning = provisioning;
            _usageReport = usageReport;
            _logger = logger;
        }

        /// <summary>
        /// GET /v1/account/clients
        /// 呼び出し Account が管理する Organization に属する Client 一覧を返す。
        ///
        /// client_secret は **含めない**。一覧に全 Client の平文 secret を載せると、
        /// マイページに XSS が 1 箇所でも入った時点で管理下の全 Client の secret が
        /// 一度に流出する（単一障害点になる）ため、参照はユーザーの明示操作を伴う
        /// <see cref="RevealSecret"/> で 1 件ずつ行う。
        /// </summary>
        [HttpGet("clients")]
        public async Task<IActionResult> GetClients()
        {
            var subject = await ValidateAccountTokenAsync();
            if (subject == null)
            {
                return Unauthorized(new
                {
                    error = "invalid_token",
                    error_description = "有効な Account アクセストークンが必要です。"
                });
            }

            var managed = await _accountService.GetManagedOrganizationsAsync(subject);
            var orgIds = managed.Select(m => m.OrganizationId).ToHashSet();

            // 管理対象が無ければ Client も無いので、DB を引かず空一覧を返す。
            if (orgIds.Count == 0)
            {
                return Ok(new { clients = Array.Empty<object>() });
            }

            // 管理対象 Organization は顧客テナント（別テナント）のため IgnoreQueryFilters で横断取得する。
            var clients = await _context.Clients
                .IgnoreQueryFilters()
                .Include(c => c.Organization)
                .Include(c => c.RedirectUris)
                .Where(c => c.OrganizationId != null && orgIds.Contains(c.OrganizationId.Value))
                .ToListAsync();

            var result = new List<object>(clients.Count);
            foreach (var c in clients)
            {
                result.Add(new
                {
                    id = c.Id,
                    client_id = c.ClientId,
                    // 値そのものは返さず、設定済みかどうかだけを返す（UI のマスク表示用）。
                    has_secret = !string.IsNullOrEmpty(c.ClientSecret),
                    app_name = c.AppName,
                    subject_type = SubjectTypeName(c),
                    is_sandbox = c.Organization?.IsSandbox ?? false,
                    organization_code = c.Organization?.Code,
                    organization_name = c.Organization?.Name,
                    redirect_uris = c.RedirectUris.Select(r => r.Uri).ToArray(),
                    allowed_rp_ids = c.AllowedRpIds.ToArray()
                });
            }

            return Ok(new { clients = result });
        }

        /// <summary>
        /// POST /v1/account/clients/{id}/secret
        /// 指定 Client の client_secret を再生成する。呼び出し Account が管理する
        /// Organization に属する Client のみ許可する。生成した平文を1回だけ返す。
        /// </summary>
        [HttpPost("clients/{id:int}/secret")]
        public async Task<IActionResult> RegenerateSecret(int id)
        {
            var (client, subject, failure) = await ResolveOwnedClientAsync(id, "rotate secret");
            if (failure != null)
            {
                return failure;
            }

            var newSecret = GenerateClientSecret();
            client!.ClientSecret = await _secretProtector.ProtectAsync(newSecret);
            client.UpdatedAt = DateTimeOffset.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogInformation("client_secret regenerated for client {ClientId} by account {Subject}", client.ClientId, subject);

            return Ok(new
            {
                id = client.Id,
                client_id = client.ClientId,
                client_secret = newSecret
            });
        }

        /// <summary>
        /// POST /v1/account/clients/{id}/secret/reveal
        /// 指定 Client の client_secret を 1 件だけ復号して返す。ユーザーが「表示」を
        /// 明示操作したときのみ呼ばれる想定で、一覧 API では secret を返さない。
        ///
        /// 参照系だが副作用（復号・監査ログ）を伴い、URL や履歴に残さないため POST とする。
        /// </summary>
        [HttpPost("clients/{id:int}/secret/reveal")]
        public async Task<IActionResult> RevealSecret(int id)
        {
            var (client, subject, failure) = await ResolveOwnedClientAsync(id, "reveal secret");
            if (failure != null)
            {
                return failure;
            }

            var revealed = string.IsNullOrEmpty(client!.ClientSecret)
                ? string.Empty
                : await _secretProtector.UnprotectAsync(client.ClientSecret);

            _logger.LogInformation("client_secret revealed for client {ClientId} by account {Subject}", client.ClientId, subject);

            return Ok(new
            {
                id = client.Id,
                client_id = client.ClientId,
                client_secret = revealed
            });
        }

        /// <summary>
        /// POST /v1/account/clients/{id}/redirect-uris
        /// 指定 Client の redirect_uri をリストごと全置換する。
        ///
        /// PUT ではなく POST なのは、CORS ポリシー <c>SignupApiCors</c> が GET / POST / OPTIONS
        /// 限定のため（Program.cs）。プリフライトで PUT / DELETE を通す設定変更をせずに済むよう、
        /// 部分更新ではなくリスト全置換のセマンティクスで組む。
        /// </summary>
        [HttpPost("clients/{id:int}/redirect-uris")]
        public async Task<IActionResult> UpdateRedirectUris(int id, [FromBody] RedirectUrisDto? body)
        {
            var (client, subject, failure) = await ResolveOwnedClientAsync(id, "update redirect_uris");
            if (failure != null)
            {
                return failure;
            }

            var (uris, invalid) = NormalizeRedirectUris(body?.RedirectUris);
            if (invalid != null)
            {
                return invalid;
            }

            // 全置換。既存行を消してから入れ直す（RedirectUri は Client 従属で他から参照されない）。
            var existing = await _context.RedirectUris
                .IgnoreQueryFilters()
                .Where(r => r.ClientId == client!.Id)
                .ToListAsync();
            _context.RedirectUris.RemoveRange(existing);

            var now = DateTimeOffset.UtcNow;
            foreach (var uri in uris!)
            {
                _context.RedirectUris.Add(new RedirectUri
                {
                    ClientId = client!.Id,
                    Uri = uri,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }

            client!.UpdatedAt = now;
            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "redirect_uris replaced for client {ClientId} by account {Subject} (count {Count})",
                client.ClientId, subject, uris.Count);

            return Ok(new
            {
                id = client.Id,
                client_id = client.ClientId,
                redirect_uris = uris.ToArray()
            });
        }

        /// <summary>
        /// POST /v1/account/clients/{id}/allowed-rp-ids
        /// 指定 Client の allowed_rp_ids をリストごと全置換する。POST を使う理由は
        /// <see cref="UpdateRedirectUris"/> と同じ。
        ///
        /// 自分が管理していないドメインを RP ID に入れても攻撃には使えない（WebAuthn は
        /// origin と RP ID の一致を要求するため、そのドメインの origin でページを配信できない
        /// 限りセレモニーが成立せず、作られる資格情報も自 Organization に閉じる）ため、
        /// 所有権の確認は課さない。ただし変更は監査ログに残す。
        ///
        /// 一方で、他の Organization の Client が既に持つホストは登録できない
        /// （<see cref="IOrganizationProvisioningService.EnsureHostsAvailableAsync"/>）。ドメインの占有は
        /// 申込・サイト追加時にこのホスト単位で判定しており、ここで素通しにすると占有チェックの
        /// 迂回路になる（EcAuthDocs#121 項目 1）。管理下の Organization 同士（本番とサンドボックス、
        /// 同一 Organization 内の Client 間）の重複は許可する。
        /// </summary>
        [HttpPost("clients/{id:int}/allowed-rp-ids")]
        public async Task<IActionResult> UpdateAllowedRpIds(int id, [FromBody] AllowedRpIdsDto? body)
        {
            var (client, subject, failure) = await ResolveOwnedClientAsync(id, "update allowed_rp_ids");
            if (failure != null)
            {
                return failure;
            }

            var (rpIds, invalid) = NormalizeAllowedRpIds(body?.AllowedRpIds);
            if (invalid != null)
            {
                return invalid;
            }

            var managedForRpIds = await _accountService.GetManagedOrganizationsAsync(subject!);
            try
            {
                await _provisioning.EnsureHostsAvailableAsync(
                    rpIds!, HttpContext.RequestAborted,
                    field: "allowed_rp_ids",
                    ownedOrganizationIds: managedForRpIds.Select(m => m.OrganizationId).ToHashSet());
            }
            catch (SignupValidationException ex)
            {
                return FromValidationException(ex);
            }

            // getter は毎回新しいリストを返すため Add では永続化されない。リストごと再代入する。
            client!.AllowedRpIds = rpIds!;
            client.UpdatedAt = DateTimeOffset.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "allowed_rp_ids replaced for client {ClientId} by account {Subject} (count {Count})",
                client.ClientId, subject, rpIds!.Count);

            return Ok(new
            {
                id = client.Id,
                client_id = client.ClientId,
                allowed_rp_ids = rpIds.ToArray()
            });
        }

        // ---- サイト（Organization）の一覧・追加・削除 ----

        /// <summary>
        /// GET /v1/account/organizations
        /// 呼び出し Account が管理するサイト（Organization）の一覧を返す。
        ///
        /// 論理削除済みのサイトは含まない（<see cref="IAccountService.GetManagedOrganizationsAsync"/>
        /// が除外する）。本番とテストの対応は <c>parent_organization_id</c> で表現し、
        /// UI 側はこれを使って本番の下にテストをぶら下げて表示する。
        /// </summary>
        [HttpGet("organizations")]
        public async Task<IActionResult> GetOrganizations()
        {
            var subject = await ValidateAccountTokenAsync();
            if (subject == null)
            {
                return Unauthorized(new
                {
                    error = "invalid_token",
                    error_description = "有効な Account アクセストークンが必要です。"
                });
            }

            var managed = await _accountService.GetManagedOrganizationsAsync(subject);
            var orgIds = managed.Select(m => m.OrganizationId).ToHashSet();
            var maxSites = await GetMaxSitesAsync(subject);

            if (orgIds.Count == 0)
            {
                return Ok(new
                {
                    organizations = Array.Empty<object>(),
                    max_sites = maxSites,
                    production_site_count = 0
                });
            }

            // 管理対象 Organization は顧客テナント（別テナント）のため IgnoreQueryFilters で横断取得する。
            // 削除済みは orgIds の時点で除外済み。
            var organizations = await _context.Organizations
                .IgnoreQueryFilters()
                .Where(o => orgIds.Contains(o.Id))
                .OrderBy(o => o.Id)
                .ToListAsync();

            var clients = await _context.Clients
                .IgnoreQueryFilters()
                .Include(c => c.RedirectUris)
                .Where(c => c.OrganizationId != null && orgIds.Contains(c.OrganizationId.Value))
                .ToListAsync();

            var clientsByOrganization = organizations.ToDictionary(
                o => o.Id,
                o => clients.Where(c => c.OrganizationId == o.Id).OrderBy(c => c.Id).ToList());

            var roleBySubject = managed.ToDictionary(m => m.OrganizationId, m => m.Role);

            var result = organizations.Select(o => new
            {
                id = o.Id,
                code = o.Code,
                name = o.Name,
                is_sandbox = o.IsSandbox,
                parent_organization_id = o.ParentOrganizationId,
                role = roleBySubject.TryGetValue(o.Id, out var role) ? role : null,
                created_at = o.CreatedAt,
                clients = clientsByOrganization[o.Id]
                    .Select(c => new
                    {
                        id = c.Id,
                        client_id = c.ClientId,
                        // 値そのものは返さない（一覧に secret を載せない方針。RevealSecret を使う）。
                        has_secret = !string.IsNullOrEmpty(c.ClientSecret),
                        app_name = c.AppName,
                        // b2b = 管理画面用、b2c = フロント用（EcAuth#603）。
                        subject_type = SubjectTypeName(c),
                        // 管理画面用 Client に対応するフロント用 Client の id（無ければ null）と、追加できるか。
                        customer_client_id = c.SubjectType == SubjectType.B2B
                            ? _provisioning.FindCustomerClient(c, clientsByOrganization[o.Id])?.Id
                            : null,
                        can_add_customer_client = _provisioning.CanAddCustomerClient(c, clientsByOrganization[o.Id]),
                        redirect_uris = c.RedirectUris.Select(r => r.Uri).ToArray(),
                        allowed_rp_ids = c.AllowedRpIds.ToArray(),
                        created_at = c.CreatedAt
                    })
                    .ToArray()
            }).ToArray();

            // 上限（max_sites）の単位は本番 Organization 配下の Client 数（EcAuthDocs#121 項目 3）。
            // 1 Organization に複数のサイト（Client）がぶら下がるようになったため、Organization 数では
            // 「1 組織に 10 サイト」を止められない。サンドボックス Org 配下の Client は数えない。
            // フロント用（B2C）は管理画面用と対で 1 サイトなので数えない（EcAuth#603）。
            var productionOrgIds = organizations.Where(o => !o.IsSandbox).Select(o => o.Id).ToHashSet();

            return Ok(new
            {
                organizations = result,
                max_sites = maxSites,
                production_site_count = clients.Count(c => c.SubjectType != SubjectType.B2C
                    && productionOrgIds.Contains(c.OrganizationId!.Value))
            });
        }

        /// <summary>
        /// GET /v1/account/usage?year_month=2026-08
        /// 呼び出し Account が管理する Organization / Client の利用状況（MAU）を返す（EcAuthDocs#45）。
        ///
        /// <para>
        /// 請求に使うのは <c>clients[].monthly_active_users</c>（Client 単位、EcAuthDocs#119）。
        /// <c>organizations[].monthly_active_users</c> は Organization 単位の distinct で参考値。
        /// Client 別の合計との差が「同一人物が複数 Client で認証した多重カウント」を示す。
        /// <c>registered_b2b_users</c> はその月の数ではなく <c>as_of</c> 時点のスナップショット。
        /// </para>
        /// <para>
        /// <c>year_month</c> 未指定は JST の当月。未来月は 422（ゼロで返すと「集計されていない」と誤解されるため）。
        /// サンドボックス Org も <c>is_billable = false</c> を付けて返す（マイページはサイト一覧を全部出す）。
        /// </para>
        /// </summary>
        [HttpGet("usage")]
        public async Task<IActionResult> GetUsage([FromQuery] string? year_month = null)
        {
            var subject = await ValidateAccountTokenAsync();
            if (subject == null)
            {
                return Unauthorized(new
                {
                    error = "invalid_token",
                    error_description = "有効な Account アクセストークンが必要です。"
                });
            }

            var current = UsageMonth.Current();
            UsageMonth month;
            if (year_month == null)
            {
                month = current;
            }
            else if (!UsageMonth.TryParse(year_month, out var parsed))
            {
                return InvalidInput("invalid_request", "year_month は yyyy-MM 形式で指定してください。", "year_month");
            }
            else if (parsed > current)
            {
                return InvalidInput("invalid_request", "year_month に未来の月は指定できません。", "year_month");
            }
            else
            {
                month = parsed;
            }

            var managed = await _accountService.GetManagedOrganizationsAsync(subject);
            var orgIds = managed.Select(m => m.OrganizationId).ToHashSet();

            var report = await _usageReport.GetReportAsync(
                new IUsageReportService.UsageReportQuery(month, orgIds, IncludeNonBillable: true),
                HttpContext.RequestAborted);

            return Ok(new
            {
                year_month = report.Month.Value,
                as_of = report.AsOf,
                organizations = report.Organizations.Select(o => new
                {
                    organization_id = o.OrganizationId,
                    code = o.Code,
                    name = o.Name,
                    is_sandbox = o.IsSandbox,
                    is_billable = o.IsBillable,
                    monthly_active_users = o.MonthlyActiveUsers,
                    clients = o.Clients.Select(c => new
                    {
                        id = c.Id,
                        client_id = c.ClientId,
                        app_name = c.AppName,
                        subject_type = c.SubjectType.ToString().ToLowerInvariant(),
                        monthly_active_users = c.MonthlyActiveUsers,
                        registered_b2b_users = c.RegisteredB2BUsers
                    }).ToArray()
                }).ToArray()
            });
        }

        /// <summary>
        /// POST /v1/account/organizations
        /// サイト（Organization + Client + RsaKeyPair + AccountOrganization）を 1 件追加する。
        ///
        /// <para>
        /// 申込で本番・テストの片方しか登録しなかった場合の復旧手段であり、サイトを増やす唯一の
        /// 動線でもある（EcAuth#482）。生成ロジックは申込フローと同じ
        /// <see cref="IOrganizationProvisioningService"/> を通す。
        /// </para>
        /// <para>
        /// 制約は 2 つ。(1) 本番サイトは 1 アカウントあたり <c>account.max_sites</c> 件まで。
        /// (2) テストサイトは本番 1 件につき 1 件まで（<c>parent_organization_id</c> で紐づけ、
        /// DB のフィルター付きユニークインデックスでも担保）。
        /// </para>
        /// </summary>
        [HttpPost("organizations")]
        public async Task<IActionResult> CreateOrganization([FromBody] CreateOrganizationDto? body)
        {
            var subject = await ValidateAccountTokenAsync();
            if (subject == null)
            {
                return Unauthorized(new
                {
                    error = "invalid_token",
                    error_description = "有効な Account アクセストークンが必要です。"
                });
            }

            if (body == null || string.IsNullOrWhiteSpace(body.SiteUrl))
            {
                return InvalidInput("invalid_request", "site_url を指定してください。", "site_url");
            }

            var ecCubeVersion = NormalizeEcCubeVersion(body.EcCubeVersion);
            if (ecCubeVersion == null)
            {
                return InvalidInput(
                    "unsupported_version", "対応していない EC-CUBE バージョンです。", "ec_cube_version");
            }

            var account = await _context.Accounts
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(a => a.Subject == subject);
            if (account == null)
            {
                return Unauthorized(new
                {
                    error = "invalid_token",
                    error_description = "有効な Account アクセストークンが必要です。"
                });
            }

            var managed = await _accountService.GetManagedOrganizationsAsync(subject);
            var orgIds = managed.Select(m => m.OrganizationId).ToHashSet();

            // 削除済みは orgIds に含まれないため、以降のカウント・親検索はすべて有効な Org のみが対象。
            var ownedOrganizations = orgIds.Count == 0
                ? new List<Organization>()
                : await _context.Organizations
                    .IgnoreQueryFilters()
                    .Where(o => orgIds.Contains(o.Id))
                    .ToListAsync();

            int? parentOrganizationId = null;
            if (body.IsSandbox)
            {
                if (body.ParentOrganizationId == null)
                {
                    return InvalidInput(
                        "invalid_request",
                        "テストサイトを追加するには、紐づける本番サイト（parent_organization_id）を指定してください。",
                        "parent_organization_id");
                }

                var parent = ownedOrganizations.FirstOrDefault(o => o.Id == body.ParentOrganizationId.Value);
                if (parent == null || parent.IsSandbox)
                {
                    // 管理外の Org を指定された場合も、テスト Org を親に指定された場合も同じ扱い。
                    // 他アカウントの Organization の存在を漏らさないため理由は区別しない。
                    return InvalidInput(
                        "invalid_parent",
                        "紐づける本番サイトが見つかりません。",
                        "parent_organization_id");
                }

                var sandboxExists = ownedOrganizations.Any(o => o.ParentOrganizationId == parent.Id);
                if (sandboxExists)
                {
                    return InvalidInput(
                        "sandbox_already_exists",
                        "この本番サイトには既にテストサイトが登録されています。"
                            + "作り直す場合は既存のテストサイトを削除してから追加してください。",
                        "parent_organization_id");
                }

                parentOrganizationId = parent.Id;
            }
            SiteEntry site;
            try
            {
                site = _provisioning.BuildSite(body.SiteUrl, body.IsSandbox, "site_url");
                await _provisioning.EnsureOrganizationCodesAvailableAsync(
                    new[] { site }, HttpContext.RequestAborted, ownedOrganizationIds: orgIds);
            }
            catch (SignupValidationException ex)
            {
                return FromValidationException(ex);
            }

            // 一過性の接続断で再試行されると、この単位（行ロック → 再検証 → 払い出し → コミット）が
            // 丸ごと再実行される。ChangeTracker は各試行の先頭で空になるため、上で読んだ account /
            // ownedOrganizations は参照専用として扱い、更新対象はロック取得後に読み直す。
            // client_secret は返さない（一覧に載せないのと同じ理由）。UI は reveal で 1 件ずつ取得する。
            IActionResult CreatedResponse(ProvisionedSite provisioned) =>
                Created($"/v1/account/organizations/{provisioned.Organization.Id}", new
                {
                    id = provisioned.Organization.Id,
                    code = provisioned.Organization.Code,
                    name = provisioned.Organization.Name,
                    is_sandbox = provisioned.Organization.IsSandbox,
                    parent_organization_id = provisioned.Organization.ParentOrganizationId,
                    created_at = provisioned.Organization.CreatedAt,
                    client = ClientSummary(provisioned.Client),
                    customer_client = ClientSummary(provisioned.CustomerClient)
                });

            return await _context.ExecuteInRetryableUnitAsync<IActionResult>(async (isRetry, cancellationToken) =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                ProvisionedSite provisioned;
                try
                {
                    // サイト構成を変える操作は本番・サンドボックスを問わずアカウント行を排他ロックする。
                    // DeleteOrganization も同じ行を取るため、このアカウントの追加・削除は直列化される。
                    var lockedAccount = await LockAccountForUpdateAsync(subject, cancellationToken);
                    if (lockedAccount == null)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return Unauthorized(new
                        {
                            error = "invalid_token",
                            error_description = "有効な Account アクセストークンが必要です。"
                        });
                    }

                    // ロック取得後に管理下 Org を引き直す。ロック待ちの間に別リクエストがコミットした
                    // 追加・削除を取り込む必要があるため、トランザクション開始前に読んだ
                    // ownedOrganizations は使えない。
                    var lockedManaged = await _accountService.GetManagedOrganizationsAsync(subject);
                    var lockedOrgIds = lockedManaged.Select(m => m.OrganizationId).ToHashSet();

                    if (isRetry)
                    {
                        // 前回の試行がコミット済みで応答だけが接続断で失われた場合（EF Core docs の
                        // idempotency issue）、このリクエストの組織コードのサイトが既に管理下にある。
                        // やり直すと本番は site_limit_exceeded、それ以外は組織コードのユニーク制約で
                        // 409 になるため、作成済みのサイトをそのまま 201 で返す。組織コードは事前に
                        // 未使用を確認しており、管理下にあるなら前回の試行が作ったものと判断できる。
                        var alreadyCreated = await _context.Organizations
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(o => lockedOrgIds.Contains(o.Id)
                                && o.Code == site.Code
                                && o.IsSandbox == body.IsSandbox
                                && o.DeletedAt == null,
                                cancellationToken);
                        if (alreadyCreated != null)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            var existingClients = await _context.Clients
                                .IgnoreQueryFilters()
                                .Include(c => c.RedirectUris)
                                .Where(c => c.OrganizationId == alreadyCreated.Id)
                                .ToListAsync(cancellationToken);
                            _logger.LogWarning(
                                "前回の試行がコミット済みだったためサイト追加を成功として扱います: Subject={Subject}, OrganizationId={OrganizationId}, Code={Code}",
                                subject, alreadyCreated.Id, alreadyCreated.Code);
                            return CreatedResponse(new ProvisionedSite(
                                alreadyCreated,
                                existingClients.First(c => c.SubjectType == SubjectType.B2B),
                                existingClients.First(c => c.SubjectType == SubjectType.B2C)));
                        }
                    }

                    if (body.IsSandbox)
                    {
                        // 親をロック下で再検証する。事前チェックはトランザクション外のスナップショットに
                        // 基づくため、その後に親が削除されていることがある。ここで見ないと、
                        // 論理削除済みの親を指す有効なサンドボックスが残る（削除側は「まだ存在しない子」を
                        // カスケードできないため、あとから直る見込みも無い）。
                        var parentIsUsable = lockedOrgIds.Contains(parentOrganizationId!.Value)
                            && await _context.Organizations
                                .IgnoreQueryFilters()
                                .AnyAsync(o => o.Id == parentOrganizationId.Value
                                    && !o.IsSandbox
                                    && o.DeletedAt == null,
                                    cancellationToken);

                        if (!parentIsUsable)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            return InvalidInput(
                                "invalid_parent",
                                "紐づける本番サイトが見つかりません。",
                                "parent_organization_id");
                        }

                        // 同じ親への並行追加もここで弾く（DB のフィルター付きユニークインデックスが
                        // 最終防衛線だが、409 ではなく理由の分かる 422 を返せるようにする）。
                        var sandboxTaken = await _context.Organizations
                            .IgnoreQueryFilters()
                            .AnyAsync(o => o.ParentOrganizationId == parentOrganizationId.Value
                                && o.DeletedAt == null,
                                cancellationToken);

                        if (sandboxTaken)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            return InvalidInput(
                                "sandbox_already_exists",
                                "この本番サイトには既にテストサイトが登録されています。"
                                    + "作り直す場合は既存のテストサイトを削除してから追加してください。",
                                "parent_organization_id");
                        }
                    }
                    else
                    {
                        // 「アカウントあたりの本番サイト数」は集計値であり DB 制約として表現できない。
                        // ロック無しでカウントすると、同一アカウントの並行リクエストが同じスナップショットを
                        // 読んで両方とも上限未満と判定し、上限を超えて作成できてしまう。既存の DB 制約は
                        // どちらもこれを止められない:
                        //   - IX_organization_parent_organization_id_active は parent_organization_id が
                        //     非 null の行だけが対象で、本番 Org（null）は含まれない
                        //   - organization.Code のユニーク制約は、別ドメイン同士なら衝突しない
                        // 単位は本番 Org 配下の Client 数。本番 Org を 1 つ作ると Client も 1 件増えるので
                        // 「既に上限なら作れない」の判定は Client 数で行う。
                        var productionCount = await CountProductionClientsAsync(lockedOrgIds, cancellationToken);

                        if (productionCount >= lockedAccount.MaxSites)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            return SiteLimitExceeded(lockedAccount.MaxSites);
                        }
                    }

                    provisioned = await _provisioning.ProvisionAsync(
                        site,
                        account.DisplayName ?? site.Host,
                        ecCubeVersion,
                        subject,
                        parentOrganizationId,
                        cancellationToken);

                    await transaction.CommitAsync(cancellationToken);
                }
                catch (DbUpdateException ex) when (DatabaseResilience.IsUniqueConstraintViolation(ex))
                {
                    await transaction.RollbackAsync(cancellationToken);

                    // 事前チェックをすり抜けた並行追加（同じ組織コード / 同じ親へのテストサイト 2 件）。
                    // ユニーク制約違反だけを 409 にする。一過性の接続断を包んだ DbUpdateException まで
                    // ここで握ると再試行戦略が働かないため、それ以外は外へ逃がす（トランザクションは
                    // await using の Dispose でロールバックされる）。
                    _logger.LogWarning(ex,
                        "サイト追加が競合しました: Subject={Subject}, Code={Code}", subject, site.Code);
                    return Conflict(new
                    {
                        error = "organization_already_exists",
                        error_description = "サイトの登録が競合しました。時間をおいて再度お試しください。",
                        field = "site_url"
                    });
                }

                _logger.LogInformation(
                    "サイトを追加しました: Subject={Subject}, OrganizationId={OrganizationId}, Code={Code}, IsSandbox={IsSandbox}, ParentOrganizationId={ParentOrganizationId}",
                    subject, provisioned.Organization.Id, provisioned.Organization.Code,
                    provisioned.Organization.IsSandbox, parentOrganizationId);

                return CreatedResponse(provisioned);
            }, HttpContext.RequestAborted);
        }

        /// <summary>
        /// POST /v1/account/organizations/{id}/clients
        /// 既存のサイト（Organization）に Client を 1 件追加する（EcAuthDocs#121 項目 3）。
        ///
        /// <para>
        /// Organization = 組織、Client = アプリケーション（EC-CUBE / WordPress 等）。同じ組織で
        /// 複数のサイトを運用する顧客が、サイトごとに Organization（テナントサブドメイン・RSA 鍵・
        /// マイページのカード）を増やさずに済むようにする。生成規則は
        /// <see cref="IOrganizationProvisioningService.AddClientAsync"/> に集約し、申込やサイト追加が
        /// 作る最初の Client と同じ形にする。
        /// </para>
        /// <para>
        /// 制約: (1) 追加先は呼び出し Account が管理する未削除の Organization（管理外・削除済み・
        /// 存在しない Organization はいずれも 404 に揃える）。(2) 本番 Organization への追加は
        /// 本番 Client の合計が <c>account.max_sites</c> 未満のときだけ（サンドボックス Organization への
        /// 追加は数えない）。(3) サイトのホストが他の Organization に占有されていないこと
        /// （<see cref="IOrganizationProvisioningService.EnsureHostsAvailableAsync"/>。管理下の
        /// Organization 内での重複は許可する）。
        /// </para>
        /// <para>
        /// Client を減らす経路は無い（EcAuthDocs#144）。誤って追加した場合も、当面は Organization ごと
        /// 削除するしかない。
        /// </para>
        /// </summary>
        [HttpPost("organizations/{id:int}/clients")]
        public async Task<IActionResult> AddClient(int id, [FromBody] AddClientDto? body)
        {
            var subject = await ValidateAccountTokenAsync();
            if (subject == null)
            {
                return Unauthorized(new
                {
                    error = "invalid_token",
                    error_description = "有効な Account アクセストークンが必要です。"
                });
            }

            if (body == null || string.IsNullOrWhiteSpace(body.SiteUrl))
            {
                return InvalidInput("invalid_request", "site_url を指定してください。", "site_url");
            }

            var ecCubeVersion = NormalizeEcCubeVersion(body.EcCubeVersion);
            if (ecCubeVersion == null)
            {
                return InvalidInput(
                    "unsupported_version", "対応していない EC-CUBE バージョンです。", "ec_cube_version");
            }

            var appName = body.AppName?.Trim();
            if (appName != null && appName.Length > MaxAppNameLength)
            {
                return InvalidInput(
                    "invalid_request", $"app_name は {MaxAppNameLength} 文字以内で指定してください。", "app_name");
            }

            IActionResult NotFoundResult()
            {
                _logger.LogWarning(
                    "Account {Subject} attempted to add a client to organization {OrganizationId} without ownership",
                    subject, id);
                return NotFound(new
                {
                    error = "not_found",
                    error_description = "対象のサイトが見つかりません。"
                });
            }

            // 削除済みの Org は管理対象から外れるため、削除済み・管理外・存在しない Org はすべて 404。
            var managed = await _accountService.GetManagedOrganizationsAsync(subject);
            var orgIds = managed.Select(m => m.OrganizationId).ToHashSet();
            if (!orgIds.Contains(id))
            {
                return NotFoundResult();
            }

            SiteEntry site;
            try
            {
                // 組織コードは追加先 Org のものを使うため、site.Code（このホストからの導出値）は使わない。
                // isSandbox はコード導出にしか影響しないので false 固定でよい。
                site = _provisioning.BuildSite(body.SiteUrl, isSandbox: false, "site_url");
                await _provisioning.EnsureHostsAvailableAsync(
                    _provisioning.BuildAllowedRpIds(site.Host), HttpContext.RequestAborted,
                    ownedOrganizationIds: orgIds);
            }
            catch (SignupValidationException ex)
            {
                return FromValidationException(ex);
            }

            // client_secret は返さない（一覧に載せないのと同じ理由）。UI は reveal で 1 件ずつ取得する。
            IActionResult CreatedResponse(Organization organization, Client client) =>
                Created($"/v1/account/organizations/{organization.Id}", new
                {
                    organization_id = organization.Id,
                    id = client.Id,
                    client_id = client.ClientId,
                    has_secret = !string.IsNullOrEmpty(client.ClientSecret),
                    app_name = client.AppName,
                    redirect_uris = client.RedirectUris.Select(r => r.Uri).ToArray(),
                    allowed_rp_ids = client.AllowedRpIds.ToArray(),
                    created_at = client.CreatedAt
                });

            // client_id は試行の外で採番し、再試行をまたいで固定する（ConfirmAsync が subject を
            // 固定するのと同じ）。Client には自然キーが無く、同一 Organization に同じ初期
            // redirect_uri の Client が複数あってよい（EC-CUBE と WordPress の同居がまさにそれ）ため、
            // 「前回の試行がコミット済みか」を redirect_uri で判定すると、無関係な既存 Client を
            // 今回の成果として返してしまい、要求された Client が作られない。client_id は
            // IX_client_client_id でユニークなので、この値で引けば前回の試行が残した行にしか一致しない。
            // 組織コードは追加先 Org のもの（管理下であることは上で確認済み）。
            var organizationCode = await _context.Organizations
                .IgnoreQueryFilters()
                .Where(o => o.Id == id)
                .Select(o => o.Code)
                .FirstAsync(HttpContext.RequestAborted);
            var clientId = _provisioning.NewClientId(organizationCode);

            return await _context.ExecuteInRetryableUnitAsync<IActionResult>(async (isRetry, cancellationToken) =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                Organization organization;
                Client client;
                try
                {
                    // CreateOrganization / DeleteOrganization と同じアカウント行を排他ロックする。
                    // 本番 Client 数の上限判定は集計値なので、ロック無しだと並行追加で上限を超えうる。
                    // Organization の削除ともここで直列化され、削除済みの Org に Client を足す窓が閉じる。
                    var lockedAccount = await LockAccountForUpdateAsync(subject, cancellationToken);
                    if (lockedAccount == null)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return Unauthorized(new
                        {
                            error = "invalid_token",
                            error_description = "有効な Account アクセストークンが必要です。"
                        });
                    }

                    // ロック取得後に管理下 Org を引き直す（ロック待ちの間に削除されていることがある）。
                    var lockedManaged = await _accountService.GetManagedOrganizationsAsync(subject);
                    var lockedOrgIds = lockedManaged.Select(m => m.OrganizationId).ToHashSet();
                    if (!lockedOrgIds.Contains(id))
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return NotFoundResult();
                    }

                    organization = await _context.Organizations
                        .IgnoreQueryFilters()
                        .FirstAsync(o => o.Id == id, cancellationToken);

                    if (isRetry)
                    {
                        // 前回の試行がコミット済みで応答だけが接続断で失われた場合（EF Core docs の
                        // idempotency issue）、試行間で固定した client_id の Client が既にある。
                        // やり直すと同じサイトの Client が 2 件できるため、前回の試行の成果として
                        // 201 で返す。client_id はユニークなので、既存の別 Client には一致しない。
                        var alreadyCreated = await _context.Clients
                            .IgnoreQueryFilters()
                            .Include(c => c.RedirectUris)
                            .FirstOrDefaultAsync(c => c.ClientId == clientId, cancellationToken);
                        if (alreadyCreated != null)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            _logger.LogWarning(
                                "前回の試行がコミット済みだったため Client 追加を成功として扱います: Subject={Subject}, OrganizationId={OrganizationId}, ClientId={ClientId}",
                                subject, id, alreadyCreated.ClientId);
                            return CreatedResponse(organization, alreadyCreated);
                        }
                    }

                    if (!organization.IsSandbox)
                    {
                        var productionCount = await CountProductionClientsAsync(lockedOrgIds, cancellationToken);
                        if (productionCount >= lockedAccount.MaxSites)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            return SiteLimitExceeded(lockedAccount.MaxSites);
                        }
                    }

                    // ホスト占有の再検証。事前チェックはトランザクション外のスナップショットに基づくため、
                    // その後に別の申込が同じホストで Organization を作っていることがある。ホスト単位の
                    // DB 制約は無いので、ここで見なければ同一ホストが 2 組織にぶら下がる。
                    // 事前チェックを通った後の衝突は競合なので 409 で返す。
                    try
                    {
                        await _provisioning.EnsureHostsAvailableAsync(
                            _provisioning.BuildAllowedRpIds(site.Host), cancellationToken,
                            statusCode: 409, ownedOrganizationIds: lockedOrgIds);
                    }
                    catch (SignupValidationException ex)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return FromValidationException(ex);
                    }

                    client = await _provisioning.AddClientAsync(
                        organization,
                        site,
                        appName ?? site.Host,
                        ecCubeVersion,
                        clientId,
                        cancellationToken);

                    await transaction.CommitAsync(cancellationToken);
                }
                catch (DbUpdateException ex) when (DatabaseResilience.IsUniqueConstraintViolation(ex))
                {
                    await transaction.RollbackAsync(cancellationToken);

                    // client_id は GUID 付きで実質衝突しないため、ここに来るのは想定外の制約違反。
                    // 一過性の接続断を包んだ DbUpdateException まで握ると再試行戦略が働かないため、
                    // ユニーク制約違反だけを 409 にする。
                    _logger.LogWarning(ex,
                        "Client 追加が競合しました: Subject={Subject}, OrganizationId={OrganizationId}, Host={Host}",
                        subject, id, site.Host);
                    return Conflict(new
                    {
                        error = "client_already_exists",
                        error_description = "Client の登録が競合しました。時間をおいて再度お試しください。",
                        field = "site_url"
                    });
                }

                _logger.LogInformation(
                    "Client を追加しました: Subject={Subject}, OrganizationId={OrganizationId}, ClientId={ClientId}, Host={Host}",
                    subject, organization.Id, client.ClientId, site.Host);

                return CreatedResponse(organization, client);
            }, HttpContext.RequestAborted);
        }

        /// <summary>
        /// POST /v1/account/clients/{id}/customer-client
        /// 管理画面用（B2B）の Client に対応する、フロント用（B2C）の Client を追加する（EcAuth#603）。
        ///
        /// <para>
        /// 新しい申込・サイト追加では両方が作られる。この API は、それより前に作られたサイトのためのもの。
        /// 設定は管理画面用の Client から写すので、入力は要らない。フロント用は管理画面用と対で
        /// 1 サイトなので、<c>account.max_sites</c> の枠は使わない。
        /// </para>
        /// </summary>
        [HttpPost("clients/{id:int}/customer-client")]
        public async Task<IActionResult> AddCustomerClient(int id)
        {
            var (source, subject, failure) = await ResolveOwnedClientAsync(id, "add customer client");
            if (failure != null)
            {
                return failure;
            }

            if (source!.SubjectType != SubjectType.B2B)
            {
                return InvalidInput(
                    "invalid_client_type",
                    "お客様ログイン用の Client は、管理者ログイン用の Client に対して追加します。",
                    "id");
            }

            var organizationId = source.OrganizationId!.Value;
            var organizationCode = await _context.Organizations
                .IgnoreQueryFilters()
                .Where(o => o.Id == organizationId)
                .Select(o => o.Code)
                .FirstAsync(HttpContext.RequestAborted);
            // 試行の外で採番し、再試行をまたいで固定する（AddClient と同じ理由）。
            var clientId = _provisioning.NewCustomerClientId(organizationCode);

            return await _context.ExecuteInRetryableUnitAsync<IActionResult>(async (isRetry, cancellationToken) =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

                // サイト構成を変える他の操作と同じアカウント行をロックする。二重クリックで 2 件できるのと、
                // 削除中のサイトに Client を足すのを防ぐ。
                var lockedAccount = await LockAccountForUpdateAsync(subject!, cancellationToken);
                var lockedManaged = await _accountService.GetManagedOrganizationsAsync(subject!);
                if (lockedAccount == null || !lockedManaged.Any(m => m.OrganizationId == organizationId))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return NotFound(new
                    {
                        error = "not_found",
                        error_description = "対象の Client が見つかりません。"
                    });
                }

                var organizationClients = await _context.Clients
                    .IgnoreQueryFilters()
                    .Include(c => c.RedirectUris)
                    .Where(c => c.OrganizationId == organizationId)
                    .ToListAsync(cancellationToken);

                // 前回の試行がコミット済みで、応答だけが接続断で失われた場合。
                var alreadyCreated = isRetry
                    ? organizationClients.FirstOrDefault(c => c.ClientId == clientId)
                    : null;
                if (alreadyCreated != null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return Created($"/v1/account/organizations/{organizationId}", ClientSummary(alreadyCreated));
                }

                var lockedSource = organizationClients.First(c => c.Id == id);
                if (!_provisioning.CanAddCustomerClient(lockedSource, organizationClients))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return Conflict(new
                    {
                        error = "customer_client_already_exists",
                        error_description = "お客様ログイン用の Client は既に登録されています。",
                        field = "id"
                    });
                }

                var client = await _provisioning.AddCustomerClientAsync(
                    lockedSource, organizationCode, clientId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                _logger.LogInformation(
                    "フロント用 Client を追加しました: Subject={Subject}, OrganizationId={OrganizationId}, SourceClientDbId={SourceClientDbId}, ClientId={ClientId}",
                    subject, organizationId, id, client.ClientId);

                return Created($"/v1/account/organizations/{organizationId}", ClientSummary(client));
            }, HttpContext.RequestAborted);
        }

        /// <summary>
        /// 作成した Client の応答。client_secret は返さない（UI は reveal で 1 件ずつ取得する）。
        /// </summary>
        private static object ClientSummary(Client client) => new
        {
            id = client.Id,
            client_id = client.ClientId,
            subject_type = SubjectTypeName(client),
            has_secret = !string.IsNullOrEmpty(client.ClientSecret),
            redirect_uris = client.RedirectUris.Select(r => r.Uri).ToArray(),
            allowed_rp_ids = client.AllowedRpIds.ToArray()
        };

        private static string SubjectTypeName(Client client) => client.SubjectType.ToString().ToLowerInvariant();

        /// <summary>
        /// POST /v1/account/organizations/{id}/delete
        /// サイトを論理削除する。
        ///
        /// <para>
        /// <c>DELETE</c> ではなく POST なのは CORS ポリシー <c>SignupApiCors</c> が
        /// GET / POST / OPTIONS 限定のため（<see cref="UpdateRedirectUris"/> と同じ理由）。
        /// またレコードを消さない以上、DELETE のセマンティクスとも合わない。
        /// </para>
        /// <para>
        /// **物理削除はしない**。将来の課金は Organization 単位の集計になるため、解約済みサイトも
        /// 残す必要がある。組織コードも解放しない（同じコードで作り直せると集計で別サイトの
        /// 利用期間が混ざる）ため、削除したドメインは再登録できない。
        /// </para>
        /// <para>
        /// 本番サイトを削除すると、紐づくテストサイトも同時に論理削除する。親だけ消えて
        /// 孤立したテストサイトが残ると、UI 上どの本番に属するか分からなくなるため。
        /// </para>
        /// </summary>
        [HttpPost("organizations/{id:int}/delete")]
        public async Task<IActionResult> DeleteOrganization(int id)
        {
            var subject = await ValidateAccountTokenAsync();
            if (subject == null)
            {
                return Unauthorized(new
                {
                    error = "invalid_token",
                    error_description = "有効な Account アクセストークンが必要です。"
                });
            }

            IActionResult NotFoundResult()
            {
                _logger.LogWarning(
                    "Account {Subject} attempted to delete organization {OrganizationId} without ownership",
                    subject, id);
                return NotFound(new
                {
                    error = "not_found",
                    error_description = "対象のサイトが見つかりません。"
                });
            }

            // 削除済みの Org は管理対象から外れるため、二重削除もここで 404 になる。
            // 存在しない Org と管理外の Org も同じ 404 に揃える（存在を漏らさない）。
            // ロック取得前の早期リターン（ロックを取らずに済む分、無駄な待ちを避ける）。
            var managed = await _accountService.GetManagedOrganizationsAsync(subject);
            if (!managed.Any(m => m.OrganizationId == id))
            {
                return NotFoundResult();
            }

            // CreateOrganization と同じく再試行の 1 単位として実行する（行ロック → 再検証 → 論理削除 → コミット）。
            // 論理削除は冪等なので、コミット中の接続断で状態不明のまま再実行されても結果は変わらない。
            return await _context.ExecuteInRetryableUnitAsync<IActionResult>(async (isRetry, cancellationToken) =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

                // CreateOrganization と同じアカウント行を排他ロックする。これが無いと
                // 「サンドボックス追加」と「その親の削除」がすれ違い、削除側は自分のスナップショットに
                // 無い（＝まだコミットされていない）子をカスケードできないため、論理削除済みの親を指す
                // 有効なサンドボックスが残る。
                var lockedAccount = await LockAccountForUpdateAsync(subject, cancellationToken);
                if (lockedAccount == null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return Unauthorized(new
                    {
                        error = "invalid_token",
                        error_description = "有効な Account アクセストークンが必要です。"
                    });
                }

                // ロック取得後に管理下 Org を引き直す。ロック待ちの間にコミットされたサンドボックスを
                // カスケード対象に含めるため、ロック前の一覧は使えない。
                var lockedManaged = await _accountService.GetManagedOrganizationsAsync(subject);
                var lockedOrgIds = lockedManaged.Select(m => m.OrganizationId).ToHashSet();

                // ロック待ちの間に別リクエストが先に削除していれば、ここで管理対象から外れている。
                if (!lockedOrgIds.Contains(id))
                {
                    await transaction.RollbackAsync(cancellationToken);

                    if (isRetry)
                    {
                        // 前回の試行がコミット済みで応答だけが接続断で失われた場合（EF Core docs の
                        // idempotency issue）、対象は論理削除済みで管理対象から外れている。通常の
                        // 二重削除（404）と区別するため、再試行時に限り、自分が owner の行が削除済みなら
                        // 成功として返す。子サンドボックスは同一トランザクションで同じ deleted_at を
                        // 持つので、それで絞る。
                        var deletedTarget = await _context.Organizations
                            .IgnoreQueryFilters()
                            .Where(o => o.Id == id && o.DeletedAt != null
                                && _context.AccountOrganizations.Any(ao => ao.OrganizationId == o.Id && ao.AccountSubject == subject))
                            .Select(o => new { o.Id, o.DeletedAt })
                            .FirstOrDefaultAsync(cancellationToken);
                        if (deletedTarget != null)
                        {
                            var deletedIds = await _context.Organizations
                                .IgnoreQueryFilters()
                                .Where(o => (o.Id == id || o.ParentOrganizationId == id) && o.DeletedAt == deletedTarget.DeletedAt)
                                .Select(o => o.Id)
                                .ToListAsync(cancellationToken);
                            _logger.LogWarning(
                                "前回の試行がコミット済みだったためサイト削除を成功として扱います: Subject={Subject}, OrganizationIds={OrganizationIds}",
                                subject, string.Join(",", deletedIds));
                            return Ok(new
                            {
                                deleted_organization_ids = deletedIds.ToArray(),
                                deleted_at = deletedTarget.DeletedAt
                            });
                        }
                    }

                    return NotFoundResult();
                }

                var owned = await _context.Organizations
                    .IgnoreQueryFilters()
                    .Where(o => lockedOrgIds.Contains(o.Id))
                    .ToListAsync(cancellationToken);

                var target = owned.First(o => o.Id == id);

                // 本番サイトの配下にあるテストサイトも巻き込んで削除する。
                var targets = new List<Organization> { target };
                if (!target.IsSandbox)
                {
                    targets.AddRange(owned.Where(o => o.ParentOrganizationId == target.Id));
                }

                var now = DateTimeOffset.UtcNow;
                foreach (var organization in targets)
                {
                    organization.DeletedAt = now;
                    organization.UpdatedAt = now;
                }

                await _context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                _logger.LogInformation(
                    "サイトを削除しました（論理削除）: Subject={Subject}, OrganizationIds={OrganizationIds}",
                    subject, string.Join(",", targets.Select(o => o.Id)));

                return Ok(new
                {
                    deleted_organization_ids = targets.Select(o => o.Id).ToArray(),
                    deleted_at = now
                });
            }, HttpContext.RequestAborted);
        }

        /// <summary>
        /// Account 行を排他ロックして読む。**呼び出し側でトランザクションを開始しておくこと。**
        ///
        /// <para>
        /// このアカウントのサイト構成を変更する操作（追加・削除）が共通で取る唯一の直列化ポイント。
        /// SQL Server では <c>WITH (UPDLOCK, HOLDLOCK)</c> を付けて行ロックを取り、同一アカウントの
        /// 並行リクエストをトランザクション終了まで待たせる。UPDLOCK は更新ロックを即座に取って
        /// ロック昇格時のデッドロックを避け、HOLDLOCK はコミットまでロックを保持して
        /// 「読んだ後に別トランザクションが Organization を変更する」窓を塞ぐ。
        /// </para>
        /// <para>
        /// 追加と削除で同じ行を取ることが重要。別々のロックにすると、サンドボックス追加と
        /// その親の削除がすれ違い、削除済みの親を指す有効なサンドボックスが残る
        /// （削除側は「まだ存在しない子」をカスケードできない）。
        /// </para>
        /// <para>
        /// InMemory プロバイダ（ユニットテスト）は生 SQL を実行できないため、通常の読み取りに
        /// フォールバックする。この分岐によりロックの実挙動はユニットテストでは検証できないので、
        /// 並行時の振る舞いは実 SQL Server に対する E2E
        /// （<c>account_site_limit_concurrency.spec.ts</c> /
        /// <c>account_site_delete_concurrency.spec.ts</c>）で担保する。
        /// </para>
        /// </summary>
        /// <returns>Account が見つからない場合は null。読み取り専用（AsNoTracking）。</returns>
        private async Task<Account?> LockAccountForUpdateAsync(string subject, CancellationToken ct)
        {
            if (!_context.Database.IsSqlServer())
            {
                return await _context.Accounts
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(a => a.Subject == subject, ct);
            }

            // FromSqlInterpolated はパラメータ化されるため、subject の値が SQL に直接埋まることはない。
            var locked = await _context.Accounts
                .FromSqlInterpolated(
                    $"SELECT * FROM dbo.account WITH (UPDLOCK, HOLDLOCK) WHERE subject = {subject}")
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync(ct);

            return locked.Count == 0 ? null : locked[0];
        }

        /// <summary>
        /// 管理下の本番 Organization 配下にある Client の数を返す。<c>account.max_sites</c> の単位
        /// （EcAuthDocs#121 項目 3）。サンドボックス Organization 配下の Client は数えない。
        /// フロント用（B2C）も、管理画面用と対で 1 サイトなので数えない（EcAuth#603）。
        /// 管理下 Org（<paramref name="managedOrgIds"/>）は削除済みを含まない前提
        /// （<see cref="IAccountService.GetManagedOrganizationsAsync"/> が除外する）。
        /// **上限判定に使うときは Account 行のロック下で呼ぶこと。**
        /// </summary>
        private async Task<int> CountProductionClientsAsync(IReadOnlySet<int> managedOrgIds, CancellationToken ct)
        {
            if (managedOrgIds.Count == 0)
            {
                return 0;
            }

            return await _context.Clients
                .IgnoreQueryFilters()
                .CountAsync(c => c.OrganizationId != null
                    && managedOrgIds.Contains(c.OrganizationId.Value)
                    && c.SubjectType != SubjectType.B2C
                    && !c.Organization!.IsSandbox,
                    ct);
        }

        private IActionResult SiteLimitExceeded(int maxSites)
        {
            return InvalidInput(
                "site_limit_exceeded",
                $"登録できる本番サイトは {maxSites} 件までです。"
                    + "不要なサイトを削除するか、サポートにお問い合わせください。",
                "site_url");
        }

        /// <summary>
        /// 呼び出し Account の本番サイト上限を返す（一覧表示のための補助情報）。
        /// 実際の上限判定は <see cref="CreateOrganization"/> がトランザクション内で
        /// <see cref="LoadMaxSitesForUpdateAsync"/> を使って行う。
        /// </summary>
        private async Task<int> GetMaxSitesAsync(string subject)
        {
            var maxSites = await _context.Accounts
                .IgnoreQueryFilters()
                .Where(a => a.Subject == subject)
                .Select(a => (int?)a.MaxSites)
                .FirstOrDefaultAsync();

            return maxSites ?? Account.DefaultMaxSites;
        }

        /// <summary>
        /// ec_cube_version を検証する。未指定は 4 系として扱う（現行の主流であり、
        /// 2 系のコールバックパスとの違いは追加後に redirect_uri 編集で直せる）。
        /// 対応していない値は null を返す。
        /// </summary>
        private static string? NormalizeEcCubeVersion(string? version)
        {
            var v = version?.Trim();
            if (string.IsNullOrEmpty(v))
            {
                return "4";
            }

            return v is "2" or "4" or "other" ? v : null;
        }

        /// <summary>
        /// プロビジョニング側のバリデーション例外を、この API のエラー形式に変換する。
        /// </summary>
        private IActionResult FromValidationException(SignupValidationException ex)
        {
            return StatusCode(ex.StatusCode, new
            {
                error = ex.Error,
                error_description = ex.ErrorDescription,
                field = ex.Field
            });
        }

        // ---- 入力の正規化・検証 ----

        /// <summary>
        /// redirect_uri のリストを検証・正規化する。空要素は捨て、重複は先勝ちで畳む。
        ///
        /// authenticate/verify は登録値と**序数完全一致**で比較する（B2BPasskeyController）。
        /// 一方 EC-CUBE プラグインが組み立てる URL のホストは Host ヘッダ由来で常に小文字なので、
        /// scheme とホストだけ小文字＋Punycode に寄せ、パス・クエリは入力のまま残す
        /// （パスは大文字小文字を区別するため勝手に畳まない）。
        /// </summary>
        private (List<string>? Uris, IActionResult? Failure) NormalizeRedirectUris(List<string>? input)
        {
            if (input == null)
            {
                return (null, InvalidInput("invalid_request", "redirect_uris を配列で指定してください。", "redirect_uris"));
            }

            var result = new List<string>();
            for (var i = 0; i < input.Count; i++)
            {
                // 入力値そのものはエラーに載せない。redirect_uri は user:pass@ を含みうるので、
                // 反映するとブラウザのエラーレポートやプロキシのログにパスワードが残る。
                // 代わりに入力配列での位置（1 始まり）を返し、どの欄かは呼び出し側で分かるようにする。
                var position = i + 1;
                var trimmed = input[i]?.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }

                if (trimmed.Length > MaxRedirectUriLength)
                {
                    return (null, InvalidInput(
                        "invalid_redirect_uri",
                        $"{position} 件目の redirect_uri が長すぎます（{MaxRedirectUriLength} 文字以内）。",
                        "redirect_uris"));
                }

                if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                    || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrEmpty(uri.Host))
                {
                    return (null, InvalidInput(
                        "invalid_redirect_uri",
                        $"{position} 件目の redirect_uri は https:// で始まる正しい URL を指定してください。",
                        "redirect_uris"));
                }

                // RFC 6749 Section 3.1.2: リダイレクト先にフラグメントは含められない。
                if (!string.IsNullOrEmpty(uri.Fragment))
                {
                    return (null, InvalidInput(
                        "invalid_redirect_uri",
                        $"{position} 件目の redirect_uri にフラグメント（#）は指定できません。",
                        "redirect_uris"));
                }

                // userinfo 付き URL は表示上のホストを偽装できるため受け付けない。
                if (!string.IsNullOrEmpty(uri.UserInfo))
                {
                    return (null, InvalidInput(
                        "invalid_redirect_uri",
                        $"{position} 件目の redirect_uri にユーザー情報（user:pass@）は指定できません。",
                        "redirect_uris"));
                }

                var authority = uri.IsDefaultPort
                    ? uri.IdnHost.ToLowerInvariant()
                    : $"{uri.IdnHost.ToLowerInvariant()}:{uri.Port}";
                var normalized = $"https://{authority}{uri.PathAndQuery}";

                // 保存されるのは正規化後の値。IDN の Punycode 化やパスのパーセントエンコードで
                // 入力より伸びうるため、上限は正規化後にも当てる。
                if (normalized.Length > MaxRedirectUriLength)
                {
                    return (null, InvalidInput(
                        "invalid_redirect_uri",
                        $"{position} 件目の redirect_uri が長すぎます（正規化後 {MaxRedirectUriLength} 文字以内）。",
                        "redirect_uris"));
                }

                if (!result.Contains(normalized, StringComparer.Ordinal))
                {
                    result.Add(normalized);
                }
            }

            if (result.Count == 0)
            {
                return (null, InvalidInput(
                    "invalid_redirect_uri",
                    "redirect_uri を 1 件以上指定してください。空にすると認証が完了できなくなります。",
                    "redirect_uris"));
            }

            if (result.Count > MaxRedirectUris)
            {
                return (null, InvalidInput(
                    "invalid_redirect_uri",
                    $"redirect_uri は {MaxRedirectUris} 件までです。",
                    "redirect_uris"));
            }

            return (result, null);
        }

        /// <summary>
        /// allowed_rp_ids のリストを検証・正規化する。空要素は捨て、重複は先勝ちで畳む。
        ///
        /// RP ID は WebAuthn の valid domain string（登録可能ドメイン名）でなければならない。
        /// スキーム・ポート・パスを含む文字列や IP アドレスは <c>navigator.credentials.*</c> の
        /// 時点で必ず失敗するため、保存前に弾いて設定ミスを即時に返す。
        /// </summary>
        private (List<string>? RpIds, IActionResult? Failure) NormalizeAllowedRpIds(List<string>? input)
        {
            if (input == null)
            {
                return (null, InvalidInput("invalid_request", "allowed_rp_ids を配列で指定してください。", "allowed_rp_ids"));
            }

            var result = new List<string>();
            for (var i = 0; i < input.Count; i++)
            {
                // redirect_uri 側と同じ理由で入力値は載せない（"user:pass@host" のような
                // 資格情報を含む文字列もここに到達しうる）。位置だけを返す。
                var position = i + 1;
                var trimmed = input[i]?.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }

                var normalized = NormalizeRpId(trimmed);
                if (normalized == null)
                {
                    return (null, InvalidInput(
                        "invalid_rp_id",
                        $"{position} 件目の RP ID はドメイン名だけを指定してください"
                            + "（スキーム・ポート・パス・IP アドレスは不可）。",
                        "allowed_rp_ids"));
                }

                if (!result.Contains(normalized, StringComparer.Ordinal))
                {
                    result.Add(normalized);
                }
            }

            if (result.Count == 0)
            {
                return (null, InvalidInput(
                    "invalid_rp_id",
                    "RP ID を 1 件以上指定してください。空にするとパスキーが使えなくなります。",
                    "allowed_rp_ids"));
            }

            if (result.Count > MaxAllowedRpIds)
            {
                return (null, InvalidInput(
                    "invalid_rp_id",
                    $"RP ID は {MaxAllowedRpIds} 件までです。",
                    "allowed_rp_ids"));
            }

            // 保存先カラムの上限を超えると SQL Server 側で失敗するため、シリアライズ後の長さで確認する。
            if (JsonSerializer.Serialize(result).Length > MaxAllowedRpIdsJsonLength)
            {
                return (null, InvalidInput(
                    "invalid_rp_id",
                    "RP ID の合計が長すぎます。件数を減らしてください。",
                    "allowed_rp_ids"));
            }

            return (result, null);
        }

        /// <summary>
        /// RP ID を小文字 Punycode に正規化する。valid domain string でなければ null を返す。
        /// ブラウザが送る Host ヘッダは Punycode なので、IDN は ASCII に寄せてから保存する
        /// （<c>SignupService</c> が初期値を作るときと同じ扱い）。
        /// </summary>
        private static string? NormalizeRpId(string value)
        {
            if (value.Length > MaxRpIdLength)
            {
                return null;
            }

            string ascii;
            try
            {
                ascii = new IdnMapping().GetAscii(value).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                // IdnMapping は空ラベル・不正文字・長すぎるラベルで ArgumentException を投げる。
                return null;
            }

            // 末尾ドット（絶対 FQDN 表記）とラベルの空要素は WebAuthn の RP ID として使えない。
            if (ascii.StartsWith('.') || ascii.EndsWith('.') || ascii.Contains(".."))
            {
                return null;
            }

            // Dns 以外（IPv4 / IPv6 / 解釈不能）はすべて拒否する。
            // "example.jp:443" や "https://example.jp" は Unknown になるのでここで落ちる。
            return Uri.CheckHostName(ascii) == UriHostNameType.Dns ? ascii : null;
        }

        /// <summary>入力エラーを申込 API と同じ形（error / error_description / field）で返す。</summary>
        private IActionResult InvalidInput(string error, string description, string field)
        {
            return UnprocessableEntity(new
            {
                error,
                error_description = description,
                field
            });
        }

        /// <summary>
        /// <c>POST /v1/account/clients/{id}/redirect-uris</c> のリクエストボディ（snake_case）。
        /// </summary>
        public sealed class RedirectUrisDto
        {
            [JsonPropertyName("redirect_uris")]
            public List<string>? RedirectUris { get; set; }
        }

        /// <summary>
        /// <c>POST /v1/account/clients/{id}/allowed-rp-ids</c> のリクエストボディ（snake_case）。
        /// </summary>
        public sealed class AllowedRpIdsDto
        {
            [JsonPropertyName("allowed_rp_ids")]
            public List<string>? AllowedRpIds { get; set; }
        }

        /// <summary>
        /// <c>POST /v1/account/organizations/{id}/clients</c> のリクエストボディ（snake_case）。
        /// </summary>
        public sealed class AddClientDto
        {
            /// <summary>追加するサイトの URL（https 必須）。ホストが allowed_rp_ids、パスが redirect_uri の基点になる。</summary>
            [JsonPropertyName("site_url")]
            public string? SiteUrl { get; set; }

            /// <summary>
            /// 初期 redirect_uri のコールバックパスを決める（"2" / "4" / "other"）。
            /// 未指定は "4"。
            /// </summary>
            [JsonPropertyName("ec_cube_version")]
            public string? EcCubeVersion { get; set; }

            /// <summary>
            /// Client の表示名（Client.AppName）。同じ Organization に複数の Client が並ぶため、
            /// マイページでどのサイトか判別する用途。未指定はサイトのホスト名。
            /// </summary>
            [JsonPropertyName("app_name")]
            public string? AppName { get; set; }
        }

        /// <summary>
        /// <c>POST /v1/account/organizations</c> のリクエストボディ（snake_case）。
        /// </summary>
        public sealed class CreateOrganizationDto
        {
            /// <summary>追加するサイトの URL（https 必須）。</summary>
            [JsonPropertyName("site_url")]
            public string? SiteUrl { get; set; }

            /// <summary>テストサイトとして追加する場合 true。</summary>
            [JsonPropertyName("is_sandbox")]
            public bool IsSandbox { get; set; }

            /// <summary>
            /// テストサイトを紐づける本番サイトの Organization Id。
            /// <c>is_sandbox = true</c> のときのみ必須。
            /// </summary>
            [JsonPropertyName("parent_organization_id")]
            public int? ParentOrganizationId { get; set; }

            /// <summary>
            /// 初期 redirect_uri のコールバックパスを決める（"2" / "4" / "other"）。
            /// 未指定は "4"。
            /// </summary>
            [JsonPropertyName("ec_cube_version")]
            public string? EcCubeVersion { get; set; }
        }

        /// <summary>
        /// アクセストークンを検証し、指定 Client が呼び出し Account の管理対象 Organization に
        /// 属するかを確認する。問題があれば <c>failure</c> にそのまま返すべきレスポンスを詰めて返す。
        /// 存在しない Client と権限の無い Client はいずれも 404 に揃える（存在を漏らさない）。
        /// </summary>
        private async Task<(Client? Client, string? Subject, IActionResult? Failure)> ResolveOwnedClientAsync(
            int id, string operation)
        {
            var subject = await ValidateAccountTokenAsync();
            if (subject == null)
            {
                return (null, null, Unauthorized(new
                {
                    error = "invalid_token",
                    error_description = "有効な Account アクセストークンが必要です。"
                }));
            }

            IActionResult NotFoundResult()
            {
                _logger.LogWarning(
                    "Account {Subject} attempted to {Operation} for client {ClientDbId} without ownership",
                    subject, operation, id);
                return NotFound(new
                {
                    error = "not_found",
                    error_description = "対象の Client が見つかりません。"
                });
            }

            var managed = await _accountService.GetManagedOrganizationsAsync(subject);
            var orgIds = managed.Select(m => m.OrganizationId).ToHashSet();

            // 管理対象が無ければ所有権チェックは必ず失敗するため、DB を引かず 404 を返す。
            if (orgIds.Count == 0)
            {
                return (null, subject, NotFoundResult());
            }

            var client = await _context.Clients
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(c => c.Id == id);

            // 所有権チェック: 対象 Client の Organization が呼び出し Account の管理対象か
            if (client == null || client.OrganizationId == null || !orgIds.Contains(client.OrganizationId.Value))
            {
                return (null, subject, NotFoundResult());
            }

            return (client, subject, null);
        }

        /// <summary>
        /// Authorization: Bearer を検証し、SubjectType=Account のトークンのみ受理する（<see cref="AccountTokenAuthentication"/>）。
        /// 有効な場合は subject を返し、そうでなければ null を返す。
        /// </summary>
        private Task<string?> ValidateAccountTokenAsync()
            => AccountTokenAuthentication.ValidateAccountTokenAsync(HttpContext.Request, _tokenService);

        /// <summary>
        /// SignupService と同一形式（32バイトのランダム値を Base64URL）で client_secret を生成する。
        /// </summary>
        private static string GenerateClientSecret()
        {
            var bytes = RandomNumberGenerator.GetBytes(32);
            return Base64UrlTextEncoder.Encode(bytes);
        }
    }
}
