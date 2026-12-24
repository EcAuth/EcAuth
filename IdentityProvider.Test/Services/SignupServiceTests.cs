using System.Security.Cryptography;
using System.Text;
using IdentityProvider.Exceptions;
using IdentityProvider.Models;
using IdentityProvider.Services;
using IdentityProvider.Test.TestHelpers;
using IdpUtilities.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace IdentityProvider.Test.Services
{
    public class SignupServiceTests
    {
        private const string Tenant = "accounts";
        /// <summary>受付テナントの管理コンソール Client（AccountsOrganizationSeeder が投入するものに相当）。</summary>
        private const string AccountsClientId = "ecauth-admin-console-test";

        private readonly ILogger<SignupService> _logger;

        public SignupServiceTests()
        {
            var loggerFactory = LoggerFactory.Create(builder => builder.AddConsole());
            _logger = loggerFactory.CreateLogger<SignupService>();
        }

        // ---- テストセットアップ ----

        private static MockTenantService CreateTenantService()
        {
            var tenantService = new MockTenantService();
            tenantService.SetTenant(Tenant);
            return tenantService;
        }

        /// <summary>
        /// 確認トークンのハッシュ化（SignupService と同方式）。テスト用にレコードを直接投入する際に使用する。
        /// </summary>
        private static string HashToken(string token) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

        /// <summary>
        /// メール送信に渡された確認 URL から生トークン（token クエリ）を取り出す。
        /// DB にはハッシュのみ保存されるため、Request 後に confirm するにはメール URL 経由でトークンを得る。
        /// </summary>
        private static string ExtractTokenFromConfirmUrl(string confirmUrl)
        {
            var uri = new Uri(confirmUrl);
            var query = uri.Query.TrimStart('?');
            var token = query
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .Where(kv => kv.Length == 2 && kv[0] == "token")
                .Select(kv => Uri.UnescapeDataString(kv[1]))
                .FirstOrDefault();
            Assert.False(string.IsNullOrEmpty(token));
            return token!;
        }

        /// <summary>
        /// 受付テナント Org (Code=TenantName) と管理コンソール Client（SubjectType.Account）を投入した
        /// InMemory コンテキストを生成する。account_owner の identity は管理コンソール Client を発行元に
        /// するため、confirm には Client が必須（<paramref name="withAccountsClient"/> = false で欠落を再現）。
        /// </summary>
        private static EcAuthDbContext CreateContextWithAccountsOrg(ITenantService tenantService, bool withAccountsClient = true)
        {
            var context = TestDbContextHelper.CreateInMemoryContext(tenantService: tenantService);
            context.Organizations.Add(new Organization
            {
                Id = 1,
                Code = Tenant,
                Name = "EcAuth Accounts",
                TenantName = Tenant
            });
            if (withAccountsClient)
            {
                context.Clients.Add(new Client
                {
                    Id = 1,
                    ClientId = AccountsClientId,
                    // public client は空 secret（AccountsOrganizationSeeder と同じ）
                    ClientSecret = string.Empty,
                    AppName = "EcAuth Accounts Console",
                    OrganizationId = 1,
                    SubjectType = SubjectType.Account
                });
            }
            context.SaveChanges();
            return context;
        }

        private static IConfiguration CreateConfiguration(bool withConfirmBaseUrl = true)
        {
            var values = new Dictionary<string, string?>();
            if (withConfirmBaseUrl)
            {
                // ConfirmBaseUrl はフロントエンド（確認ページ）の配信元。accounts テナントは本番フロント ec-auth.io。
                values[$"Signup:ConfirmBaseUrl:{Tenant}"] = "https://ec-auth.io";
            }
            return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        }

        private SignupService CreateService(
            EcAuthDbContext context,
            ITenantService tenantService,
            out Mock<IEmailService> emailServiceMock,
            out Mock<IDisposableEmailChecker> disposableCheckerMock,
            bool withConfirmBaseUrl = true,
            IPreviewOriginResolver? previewOrigins = null)
        {
            emailServiceMock = new Mock<IEmailService>();
            disposableCheckerMock = new Mock<IDisposableEmailChecker>();
            disposableCheckerMock.Setup(x => x.IsDisposable(It.IsAny<string>())).Returns(false);

            return new SignupService(
                context,
                tenantService,
                emailServiceMock.Object,
                disposableCheckerMock.Object,
                CreateConfiguration(withConfirmBaseUrl),
                _logger,
                new PasskeyRegistrationTokenService(context, Mock.Of<ILogger<PasskeyRegistrationTokenService>>()),
                new OrganizationProvisioningService(context, new PlaintextSecretProtector()),
                previewOrigins ?? Mock.Of<IPreviewOriginResolver>());
        }

        /// <summary>
        /// Request を実行し、メール送信に渡された生トークンを取得する。
        /// </summary>
        private async Task<string> RequestAndCaptureTokenAsync(SignupService service, Mock<IEmailService> emailMock, SignupInput input)
        {
            string? capturedUrl = null;
            emailMock
                .Setup(x => x.SendSignupConfirmationAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, string, string, CancellationToken>((_, _, url, _) => capturedUrl = url)
                .Returns(Task.CompletedTask);

            await service.RequestAsync(input);
            Assert.NotNull(capturedUrl);
            return ExtractTokenFromConfirmUrl(capturedUrl!);
        }

        // SignupService の DNS ラベル上限（MaxOrganizationCodeLength）。
        private const int MaxOrganizationCodeLength = 63;

        // 導出後がちょうど MaxOrganizationCodeLength になるホスト。
        // "a" * 60 + ".jp" -> "a" * 60 + "-jp" = 63 文字。
        private static readonly string MaxLengthHost = new string('a', 60) + ".jp";

        private static SignupInput ValidInput() => new()
        {
            Email = "owner@example.com",
            OrganizationName = "Example Shop",
            ContactName = "山田 太郎",
            ProductionSiteUrl = "https://shop.example.jp",
            EcCubeVersion = "4"
        };

        // ---- RequestAsync 正常系 ----

        [Fact]
        public async Task RequestAsync_ValidInput_PersistsRequestAndSendsEmail()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var token = await RequestAndCaptureTokenAsync(service, emailMock, ValidInput());

            var stored = await context.SignupRequests.IgnoreQueryFilters().FirstAsync();
            Assert.Equal("owner@example.com", stored.Email);
            Assert.Equal(Tenant, stored.TenantName);
            Assert.Null(stored.ConfirmedAt);
            // DB には生トークンではなくハッシュが保存されている。
            Assert.Equal(HashToken(token), stored.ConfirmTokenHash);
            Assert.NotEqual(token, stored.ConfirmTokenHash);
        }

        [Fact]
        public async Task RequestAsync_ConfirmUrlPointsToSignupConfirm()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            string? capturedUrl = null;
            emailMock
                .Setup(x => x.SendSignupConfirmationAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, string, string, CancellationToken>((_, _, url, _) => capturedUrl = url)
                .Returns(Task.CompletedTask);

            await service.RequestAsync(ValidInput());

            Assert.NotNull(capturedUrl);
            Assert.StartsWith("https://", capturedUrl);
            Assert.Contains("/signup/confirm?token=", capturedUrl);
        }

        [Fact]
        public async Task RequestAsync_FromPreviewOrigin_ConfirmUrlPointsToPreview()
        {
            // PR プレビュー（EcAuthDocs#159）からの申込は、確認ページもそのプレビューへ向ける。
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var previewOrigins = new Mock<IPreviewOriginResolver>();
            previewOrigins.Setup(p => p.ResolveRequestOrigin()).Returns("https://abc.ecauth-website-stg.pages.dev");
            var service = CreateService(context, tenantService, out var emailMock, out _, previewOrigins: previewOrigins.Object);

            string? capturedUrl = null;
            emailMock
                .Setup(x => x.SendSignupConfirmationAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, string, string, CancellationToken>((_, _, url, _) => capturedUrl = url)
                .Returns(Task.CompletedTask);

            await service.RequestAsync(ValidInput());

            Assert.NotNull(capturedUrl);
            Assert.StartsWith("https://abc.ecauth-website-stg.pages.dev/signup/confirm?token=", capturedUrl);
        }

        [Fact]
        public async Task RequestAsync_MissingConfirmBaseUrl_Throws()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _, withConfirmBaseUrl: false);

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RequestAsync(ValidInput()));
        }

        [Fact]
        public async Task RequestAsync_HyphenatedTenant_UsesSanitizedConfigKey()
        {
            // 環境変数名にハイフンを使えない（Azure Linux App Service が拒否）ため、
            // テナント "stg-accounts" の設定キーは "stg_accounts" に正規化される。
            const string hyphenTenant = "stg-accounts";
            var tenantService = new MockTenantService();
            tenantService.SetTenant(hyphenTenant);

            using var context = TestDbContextHelper.CreateInMemoryContext(tenantService: tenantService);
            context.Organizations.Add(new Organization
            {
                Id = 1,
                Code = hyphenTenant,
                Name = "EcAuth Stg Accounts",
                TenantName = hyphenTenant
            });
            context.SaveChanges();

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    // stg_accounts のフロントは専用プレビュー Pages（値はテスト上任意。ここではキー正規化を検証）。
                    ["Signup:ConfirmBaseUrl:stg_accounts"] = "https://stg-preview.ec-auth.io"
                })
                .Build();

            var emailMock = new Mock<IEmailService>();
            string? capturedUrl = null;
            emailMock
                .Setup(x => x.SendSignupConfirmationAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, string, string, CancellationToken>((_, _, url, _) => capturedUrl = url)
                .Returns(Task.CompletedTask);
            var disposableMock = new Mock<IDisposableEmailChecker>();
            disposableMock.Setup(x => x.IsDisposable(It.IsAny<string>())).Returns(false);

            var service = new SignupService(
                context, tenantService, emailMock.Object, disposableMock.Object, config, _logger,
                new PasskeyRegistrationTokenService(context, Mock.Of<ILogger<PasskeyRegistrationTokenService>>()),
                new OrganizationProvisioningService(context, new PlaintextSecretProtector()),
                Mock.Of<IPreviewOriginResolver>());

            await service.RequestAsync(ValidInput());

            Assert.NotNull(capturedUrl);
            Assert.StartsWith("https://stg-preview.ec-auth.io/signup/confirm?token=", capturedUrl);
        }

        // ---- RequestAsync バリデーションエラー ----

        [Fact]
        public async Task RequestAsync_InvalidEmail_ThrowsInvalidEmail()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            var input = ValidInput() with { Email = "not-an-email" };
            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("invalid_email", ex.Error);
            Assert.Equal("email", ex.Field);
            Assert.Equal(422, ex.StatusCode);
        }

        [Fact]
        public async Task RequestAsync_DisposableEmail_ThrowsDisposableEmail()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out var disposableMock);
            disposableMock.Setup(x => x.IsDisposable(It.IsAny<string>())).Returns(true);

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(ValidInput()));
            Assert.Equal("disposable_email", ex.Error);
            Assert.Equal("email", ex.Field);
        }

        [Fact]
        public async Task RequestAsync_EmptyOrganizationName_ThrowsInvalidOrganizationName()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            var input = ValidInput() with { OrganizationName = "   " };
            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("invalid_organization_name", ex.Error);
            Assert.Equal("organization_name", ex.Field);
        }

        [Fact]
        public async Task RequestAsync_NoSiteUrl_ThrowsInvalidSiteUrl()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            var input = ValidInput() with { ProductionSiteUrl = null, TestSiteUrl = null };
            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("invalid_site_url", ex.Error);
        }

        [Fact]
        public async Task RequestAsync_NonHttpsSiteUrl_ThrowsInvalidSiteUrl()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            var input = ValidInput() with { ProductionSiteUrl = "http://shop.example.jp" };
            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("invalid_site_url", ex.Error);
        }

        [Fact]
        public async Task RequestAsync_UnsupportedVersion_ThrowsUnsupportedVersion()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            var input = ValidInput() with { EcCubeVersion = "3" };
            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("unsupported_version", ex.Error);
            Assert.Equal("ec_cube_version", ex.Field);
        }

        /// <summary>
        /// 既存の顧客 Org を、そのサイトのホストを allowed_rp_ids に持つ Client 付きで投入する。
        /// ドメインの占有は Client のホスト単位で判定する（EcAuthDocs#121 項目 1）ため、
        /// Organization だけを置いても占有の衝突にはならない。
        /// </summary>
        private static async Task SeedExistingSiteAsync(
            EcAuthDbContext context, int orgId, string code, string host,
            bool isSandbox = false, DateTimeOffset? deletedAt = null)
        {
            context.Organizations.Add(new Organization
            {
                Id = orgId,
                Code = code,
                Name = "Existing",
                TenantName = code,
                IsSandbox = isSandbox,
                DeletedAt = deletedAt
            });
            context.Clients.Add(new Client
            {
                Id = orgId * 10,
                ClientId = $"ec-{code}-existing",
                ClientSecret = "secret",
                AppName = "Existing",
                OrganizationId = orgId,
                SubjectType = SubjectType.B2B,
                AllowedRpIds = new List<string> { host }
            });
            await context.SaveChangesAsync();
        }

        [Fact]
        public async Task RequestAsync_OrganizationCodeAlreadyExists_ThrowsOrganizationAlreadyExists()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            // 既存の顧客 Org (Code=shop-example-jp) を投入して衝突させる
            await SeedExistingSiteAsync(context, 2, "shop-example-jp", "shop.example.jp");

            var service = CreateService(context, tenantService, out _, out _);

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(ValidInput()));
            Assert.Equal("organization_already_exists", ex.Error);
            Assert.Equal(422, ex.StatusCode);
        }

        /// <summary>
        /// ドメインの占有は Client のホスト（allowed_rp_ids）単位で判定する。組織コードの形
        /// （旧規則の接尾辞なし / 新規則の -sandbox）に関わらず、別アカウントが既に使っている
        /// ホストはテストサイトとしても登録できない。
        /// </summary>
        [Theory]
        // 旧規則（接尾辞なし）で登録済みのサンドボックス Org。移行しないので必ず残る。
        [InlineData("stg-example-jp", true)]
        // 本番として登録済みのドメイン。別アカウントがテストサイトとして横取りできてはいけない。
        [InlineData("stg-example-jp", false)]
        // 新規則で登録済みのサンドボックス Org。
        [InlineData("stg-example-jp-sandbox", true)]
        public async Task RequestAsync_TestSiteDomainAlreadyTaken_ThrowsOrganizationAlreadyExists(
            string existingCode, bool existingIsSandbox)
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            await SeedExistingSiteAsync(context, 2, existingCode, "stg.example.jp", isSandbox: existingIsSandbox);

            var service = CreateService(context, tenantService, out _, out _);

            // 別アカウントが同じドメインをテストサイトとして申し込む。
            // 本番サイトは必須なので、衝突しない別ドメインを本番に置いてテスト側だけを衝突させる。
            var input = ValidInput() with
            {
                Email = "another@example.com",
                ProductionSiteUrl = "https://another-shop.example.jp",
                TestSiteUrl = "https://stg.example.jp"
            };

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("organization_already_exists", ex.Error);
            Assert.Equal("test_site_url", ex.Field);
            Assert.False(await context.SignupRequests.IgnoreQueryFilters().AnyAsync());
        }

        [Fact]
        public async Task RequestAsync_ProductionDomainAlreadyTakenBySandbox_ThrowsOrganizationAlreadyExists()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            // 逆方向: 旧規則のサンドボックス Org が居るドメインを本番として申し込む。
            await SeedExistingSiteAsync(context, 2, "stg-example-jp", "stg.example.jp", isSandbox: true);

            var service = CreateService(context, tenantService, out _, out _);
            var input = ValidInput() with
            {
                Email = "another@example.com",
                ProductionSiteUrl = "https://stg.example.jp"
            };

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("organization_already_exists", ex.Error);
            Assert.Equal("production_site_url", ex.Field);
        }

        /// <summary>
        /// 既存 Organization に 2 つ目以降の Client を足した場合（EcAuthDocs#121 項目 3）、そのホストは
        /// どの組織コードにも写らない。組織コード単位の占有判定では別の申込者が同じホストで新しい
        /// Organization を作れてしまうため、Client のホスト単位で弾く。
        /// </summary>
        [Fact]
        public async Task RequestAsync_HostOwnedBySecondClientOfAnotherOrganization_ThrowsOrganizationAlreadyExists()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            // 組織コードは最初のサイト（shop.example.jp）由来。2 つ目の Client は wp.example.jp を持つ。
            await SeedExistingSiteAsync(context, 2, "shop-example-jp", "shop.example.jp");
            context.Clients.Add(new Client
            {
                Id = 21,
                ClientId = "ec-shop-example-jp-second",
                ClientSecret = "secret",
                AppName = "WordPress",
                OrganizationId = 2,
                SubjectType = SubjectType.B2B,
                AllowedRpIds = new List<string> { "wp.example.jp" }
            });
            await context.SaveChangesAsync();

            var service = CreateService(context, tenantService, out _, out _);
            var input = ValidInput() with
            {
                Email = "another@example.com",
                ProductionSiteUrl = "https://wp.example.jp"
            };

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("organization_already_exists", ex.Error);
            Assert.Equal("production_site_url", ex.Field);
        }

        [Theory]
        // www. の有無だけが違うドメイン（導出後は同じ shop-example-jp になる）
        [InlineData("https://shop.example.jp", "https://www.shop.example.jp")]
        // 完全に同じ URL。テスト環境を別ドメインで持てない顧客がサンドボックスを得る経路。
        [InlineData("https://shop.example.jp", "https://shop.example.jp")]
        // 同一ホストのサブディレクトリ運用。redirect_uri も別になるので併存できる。
        [InlineData("https://shop.example.jp", "https://shop.example.jp/stg/")]
        public async Task ConfirmAsync_TestSiteOnSameDomain_CreatesSandboxOrganization(
            string productionUrl, string testUrl)
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with { ProductionSiteUrl = productionUrl, TestSiteUrl = testUrl };
            var token = await RequestAndCaptureTokenAsync(service, emailMock, input);
            await service.ConfirmAsync(token);

            // 以前はテスト Org を黙って作らずに済ませており、テスト環境を別ドメインで持たない
            // 顧客は検証にも本番 Org を使うしかなかった（EcAuth#482 の問題 2）。
            // サンドボックス Org には -sandbox が付くので、同じドメインでも両方作れる。
            var customerOrgs = await context.Organizations
                .IgnoreQueryFilters()
                .Where(o => o.Code != Tenant)
                .ToListAsync();
            Assert.Equal(2, customerOrgs.Count);
            Assert.Contains(customerOrgs, o => o.Code == "shop-example-jp" && !o.IsSandbox);
            Assert.Contains(customerOrgs, o => o.Code == "shop-example-jp-sandbox" && o.IsSandbox);
        }

        /// <summary>
        /// 組織コードはテナント名になり <c>{tenant}.ec-auth.io</c> の 1 ラベルを構成するため、
        /// DNS のラベル上限（63）を超えると Org は作れてもそのサブドメインに到達できない。
        /// 導出後ちょうど 63 文字になるホストを使い、<c>-sandbox</c> の 8 文字**だけ**で
        /// 上限を超えることを固定する（本番として申し込めば通ることは下のテストで確認する）。
        /// テスト URL に別のサブドメインを足すと、その分で先に上限を超えてしまい、
        /// 接尾辞を消してもテストが通る＝接尾辞の寄与を検証できなくなる。
        /// </summary>
        [Fact]
        public async Task RequestAsync_SandboxSuffixExceedsDnsLabelLimit_ThrowsInvalidSiteUrl()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            // 本番は上限に収まる短いドメイン。上限超過はテスト側の接尾辞だけが原因になる。
            var input = ValidInput() with
            {
                ProductionSiteUrl = "https://shop.example.jp",
                TestSiteUrl = $"https://{MaxLengthHost}"
            };

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("invalid_site_url", ex.Error);
            Assert.Equal(422, ex.StatusCode);
            Assert.Equal("test_site_url", ex.Field);
            Assert.False(await context.SignupRequests.IgnoreQueryFilters().AnyAsync());
        }

        [Fact]
        public async Task RequestAsync_HostAtDnsLabelLimit_IsAcceptedAsProduction()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            // 上のテストと同じホスト。本番には接尾辞が付かないので 63 文字ちょうどで通る。
            // これがあることで、上のテストの失敗が -sandbox に由来すると言い切れる。
            var input = ValidInput() with
            {
                ProductionSiteUrl = $"https://{MaxLengthHost}",
                TestSiteUrl = null
            };

            var token = await RequestAndCaptureTokenAsync(service, emailMock, input);
            await service.ConfirmAsync(token);

            var customerOrg = await context.Organizations
                .IgnoreQueryFilters()
                .SingleAsync(o => o.Code != Tenant);
            Assert.Equal(MaxOrganizationCodeLength, customerOrg.Code.Length);
            Assert.False(customerOrg.IsSandbox);
        }

        // ---- 組織コード導出 ----

        [Fact]
        public async Task RequestAsync_DerivesOrganizationCodeFromHost()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            // shop.example.jp -> shop-example-jp
            var token = await RequestAndCaptureTokenAsync(service, emailMock, ValidInput());

            // confirm して顧客 Org が shop-example-jp で生成されることを確認する
            await service.ConfirmAsync(token);

            var customerOrg = await context.Organizations
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(o => o.Code == "shop-example-jp");
            Assert.NotNull(customerOrg);
        }

        [Fact]
        public async Task ConfirmAsync_IdnHost_DerivesPunycodeAsciiCode()
        {
            // IDN（例: 日本.jp）は IdnHost で Punycode（xn--wgv71a.jp）になり、
            // 組織コードは ASCII 英数字のみ・非空になる（旧実装では "jp" に潰れ衝突した）。
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with { ProductionSiteUrl = "https://日本.jp" };
            var token = await RequestAndCaptureTokenAsync(service, emailMock, input);
            await service.ConfirmAsync(token);

            var customerOrg = await context.Organizations
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(o => o.Code != Tenant);
            Assert.NotNull(customerOrg);
            Assert.NotEqual("jp", customerOrg!.Code);
            Assert.Matches("^[a-z0-9-]+$", customerOrg.Code);
            Assert.StartsWith("xn-", customerOrg.Code);
        }

        [Fact]
        public async Task RequestAsync_EmailTooLong_Throws422NotDbError()
        {
            // Email カラムは nvarchar(255)。255 超は DB 例外（500）ではなく 422 で弾く。
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            var longEmail = new string('a', 250) + "@example.com"; // 262 文字
            var input = ValidInput() with { Email = longEmail };

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("invalid_email", ex.Error);
            Assert.Equal("email", ex.Field);
            Assert.Equal(422, ex.StatusCode);
        }

        // ---- ConfirmAsync 正常系 ----

        [Fact]
        public async Task ConfirmAsync_ProductionOnly_CreatesOneOrganization()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var token = await RequestAndCaptureTokenAsync(service, emailMock, ValidInput());

            var confirmed = await service.ConfirmAsync(token);

            Assert.NotNull(confirmed.Request.ConfirmedAt);
            Assert.False(string.IsNullOrEmpty(confirmed.RegistrationToken));
            var customerOrgs = await context.Organizations
                .IgnoreQueryFilters()
                .Where(o => o.Code != Tenant)
                .ToListAsync();
            Assert.Single(customerOrgs);

            // Account / B2BUser / Client / RsaKeyPair / AccountOrganization の生成を確認
            var account = await context.Accounts.IgnoreQueryFilters().FirstOrDefaultAsync();
            Assert.NotNull(account);
            var b2bUser = await context.B2BUsers.IgnoreQueryFilters().FirstOrDefaultAsync();
            Assert.NotNull(b2bUser);
            Assert.Equal(account!.Subject, b2bUser!.Subject);
            Assert.Equal("account_owner", b2bUser.UserType);
            // 識別子は管理コンソール Client を発行元とする identity 行に、Account.email を
            // 正規化 + ハッシュ化して保持する（平文 email は B2BUser 側には保持しない）。
            var identity = await context.B2BUserIdentities.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(b2bUser.Subject, identity.B2BSubject);
            Assert.Equal(B2BIssuerKey.ForClient(AccountsClientId), identity.IssuerKey);
            Assert.Equal(AccountsClientId, identity.ClientId);
            Assert.Equal(ExternalIdHasher.Hash(account.Email), identity.ExternalId);
            // 顧客 Org に管理画面用とフロント用の Client が 1 つずつ作られる（受付テナントの管理コンソール Client は除く）
            var subjectTypes = await context.Clients.IgnoreQueryFilters()
                .Where(c => c.OrganizationId != 1).OrderBy(c => c.Id).Select(c => c.SubjectType).ToListAsync();
            Assert.Equal(new[] { SubjectType.B2B, SubjectType.B2C }, subjectTypes);
            Assert.Single(await context.RsaKeyPairs.IgnoreQueryFilters().ToListAsync());
            Assert.Single(await context.AccountOrganizations.ToListAsync());
        }

        [Fact]
        public async Task ConfirmAsync_ProductionAndTestDifferentHosts_CreatesTwoOrganizations()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with
            {
                ProductionSiteUrl = "https://shop.example.jp",
                TestSiteUrl = "https://test.example.jp"
            };
            var token = await RequestAndCaptureTokenAsync(service, emailMock, input);

            await service.ConfirmAsync(token);

            var customerOrgs = await context.Organizations
                .IgnoreQueryFilters()
                .Where(o => o.Code != Tenant)
                .ToListAsync();
            Assert.Equal(2, customerOrgs.Count);
            Assert.Contains(customerOrgs, o => o.Code == "shop-example-jp" && !o.IsSandbox);
            // ホストが分かれていてもサンドボックス側には -sandbox が付く。テナント名だけで
            // 本番かサンドボックスかが判別でき、プラグインの接続先 URL にもそれが現れる。
            Assert.Contains(customerOrgs, o => o.Code == "test-example-jp-sandbox" && o.IsSandbox);
        }

        /// <summary>
        /// テストサイトだけの申込は受け付けない。許すと紐づく本番の無いサンドボックス Org
        /// （parent_organization_id が null）ができ、「1 本番あたりテストは 1 件」の判定
        /// （AccountController が ParentOrganizationId で数える）をすり抜けて、後から本番を
        /// 追加したときにサンドボックスが 2 件並ぶ状態を作れてしまう。
        /// </summary>
        [Fact]
        public async Task RequestAsync_TestSiteOnly_ThrowsInvalidSiteUrl()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            var input = ValidInput() with
            {
                ProductionSiteUrl = null,
                TestSiteUrl = "https://test.example.jp"
            };

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.RequestAsync(input));
            Assert.Equal("invalid_site_url", ex.Error);
            Assert.Equal("production_site_url", ex.Field);
            Assert.False(await context.SignupRequests.IgnoreQueryFilters().AnyAsync());
        }

        [Fact]
        public async Task ConfirmAsync_ProductionAndTestSite_LinksSandboxToProduction()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with
            {
                ProductionSiteUrl = "https://shop.example.jp",
                TestSiteUrl = "https://test.example.jp"
            };
            var token = await RequestAndCaptureTokenAsync(service, emailMock, input);
            await service.ConfirmAsync(token);

            var production = await context.Organizations
                .IgnoreQueryFilters()
                .SingleAsync(o => o.Code == "shop-example-jp");
            var sandbox = await context.Organizations
                .IgnoreQueryFilters()
                .SingleAsync(o => o.Code == "test-example-jp-sandbox");

            Assert.True(sandbox.IsSandbox);
            Assert.Null(production.ParentOrganizationId);
            // 申込時点で本番とテストが紐づくため、孤立サンドボックスは生まれない。
            Assert.Equal(production.Id, sandbox.ParentOrganizationId);
        }

        // ---- ConfirmAsync: Client の初期値（redirect_uri / allowed_rp_ids）----

        /// <summary>
        /// Request → Confirm を通し、指定した組織コードの Org に作られた Client を返す。
        /// </summary>
        private async Task<Client> ConfirmAndGetClientAsync(
            SignupService service,
            Mock<IEmailService> emailMock,
            EcAuthDbContext context,
            SignupInput input,
            string organizationCode)
        {
            var token = await RequestAndCaptureTokenAsync(service, emailMock, input);
            await service.ConfirmAsync(token);

            var org = await context.Organizations
                .IgnoreQueryFilters()
                .FirstAsync(o => o.Code == organizationCode);
            return await context.Clients
                .IgnoreQueryFilters()
                .Include(c => c.RedirectUris)
                .FirstAsync(c => c.OrganizationId == org.Id);
        }

        [Theory]
        // EC-CUBE 4 系プラグインのコールバックは Route "/ecauth/callback"。
        [InlineData("4", "https://shop.example.jp/ecauth/callback")]
        // EC-CUBE 2 系プラグインは HTTPS_URL . 'ecauth/callback.php'。
        [InlineData("2", "https://shop.example.jp/ecauth/callback.php")]
        // EC-CUBE 以外は 4 系と同じパスを初期値にする。
        [InlineData("other", "https://shop.example.jp/ecauth/callback")]
        public async Task ConfirmAsync_RegistersPluginCallbackAsRedirectUri(string version, string expectedUri)
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with { EcCubeVersion = version };
            var client = await ConfirmAndGetClientAsync(service, emailMock, context, input, "shop-example-jp");

            // サイトのトップ URL は実際のコールバックにならないため登録しない。
            var uris = client.RedirectUris!.Select(r => r.Uri).ToList();
            Assert.Equal(new[] { expectedUri }, uris);
        }

        [Fact]
        public async Task ConfirmAsync_SiteUrlWithSubdirectory_KeepsBasePathInRedirectUri()
        {
            // EC-CUBE 2 系・4 系ともサブディレクトリインストールがあり得る。
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with
            {
                ProductionSiteUrl = "https://shop.example.jp/store/",
                EcCubeVersion = "2"
            };
            var client = await ConfirmAndGetClientAsync(service, emailMock, context, input, "shop-example-jp");

            Assert.Equal(
                "https://shop.example.jp/store/ecauth/callback.php",
                client.RedirectUris!.Single().Uri);
        }

        [Theory]
        // トップページとして "…/index.php" を貼られるケース。
        [InlineData("https://shop.example.jp/store/index.php", "https://shop.example.jp/store/ecauth/callback")]
        // index 以外のウェブ文書でもファイル名として落とす。
        [InlineData("https://shop.example.jp/top.php", "https://shop.example.jp/ecauth/callback")]
        [InlineData("https://shop.example.jp/store/index.html", "https://shop.example.jp/store/ecauth/callback")]
        public async Task ConfirmAsync_SiteUrlEndsWithWebDocument_DropsFileNameFromBasePath(
            string siteUrl, string expectedUri)
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with { ProductionSiteUrl = siteUrl };
            var client = await ConfirmAndGetClientAsync(service, emailMock, context, input, "shop-example-jp");

            Assert.Equal(expectedUri, client.RedirectUris!.Single().Uri);
        }

        [Theory]
        // ドットを含むディレクトリ名（末尾スラッシュ無し）をファイル名と誤判定してはいけない。
        [InlineData("https://shop.example.jp/ec-cube-4.2", "https://shop.example.jp/ec-cube-4.2/ecauth/callback")]
        [InlineData("https://shop.example.jp/shop.jp", "https://shop.example.jp/shop.jp/ecauth/callback")]
        public async Task ConfirmAsync_SiteUrlEndsWithDottedDirectory_KeepsDirectoryInBasePath(
            string siteUrl, string expectedUri)
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with { ProductionSiteUrl = siteUrl };
            var client = await ConfirmAndGetClientAsync(service, emailMock, context, input, "shop-example-jp");

            Assert.Equal(expectedUri, client.RedirectUris!.Single().Uri);
        }

        [Fact]
        public async Task ConfirmAsync_SiteUrlWithNonDefaultPort_KeepsPortInRedirectUriButNotInRpId()
        {
            // redirect_uri は完全一致検証のためポートが必要。RP ID はポートを含まないドメイン名。
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with { ProductionSiteUrl = "https://shop.example.jp:8443/" };
            var client = await ConfirmAndGetClientAsync(service, emailMock, context, input, "shop-example-jp");

            Assert.Equal(
                "https://shop.example.jp:8443/ecauth/callback",
                client.RedirectUris!.Single().Uri);
            Assert.Equal(new[] { "shop.example.jp" }, client.AllowedRpIds);
        }

        [Fact]
        public async Task ConfirmAsync_WwwHost_AllowsBothWwwAndApexRpIds()
        {
            // www 付きで申込んでも apex ドメインの管理画面からパスキーを登録できるようにする。
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with { ProductionSiteUrl = "https://www.example.jp" };
            var client = await ConfirmAndGetClientAsync(service, emailMock, context, input, "example-jp");

            Assert.Equal(new[] { "www.example.jp", "example.jp" }, client.AllowedRpIds);
            Assert.Equal("https://www.example.jp/ecauth/callback", client.RedirectUris!.Single().Uri);
        }

        [Fact]
        public async Task ConfirmAsync_SubdomainHost_AllowsSingleRpId()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var client = await ConfirmAndGetClientAsync(
                service, emailMock, context, ValidInput(), "shop-example-jp");

            Assert.Equal(new[] { "shop.example.jp" }, client.AllowedRpIds);
        }

        [Fact]
        public async Task ConfirmAsync_IdnHost_UsesPunycodeInRedirectUriAndRpId()
        {
            // ブラウザが送る Host ヘッダは Punycode なので、プラグインが組み立てる
            // redirect_uri / rp_id と一致させるには初期値も Punycode である必要がある。
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var punycodeHost = new Uri("https://日本.jp").IdnHost;
            var input = ValidInput() with { ProductionSiteUrl = "https://日本.jp" };

            var customerCode = await RequestAndCaptureTokenAsync(service, emailMock, input);
            await service.ConfirmAsync(customerCode);

            var org = await context.Organizations
                .IgnoreQueryFilters()
                .FirstAsync(o => o.Code != Tenant);
            var client = await context.Clients
                .IgnoreQueryFilters()
                .Include(c => c.RedirectUris)
                .FirstAsync(c => c.OrganizationId == org.Id);

            Assert.Equal($"https://{punycodeHost}/ecauth/callback", client.RedirectUris!.Single().Uri);
            Assert.Equal(new[] { punycodeHost }, client.AllowedRpIds);
        }

        [Fact]
        public async Task ConfirmAsync_ProductionAndTest_EachClientGetsOwnCallback()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var input = ValidInput() with
            {
                ProductionSiteUrl = "https://shop.example.jp",
                TestSiteUrl = "https://test.example.jp/store/",
                EcCubeVersion = "2"
            };
            var token = await RequestAndCaptureTokenAsync(service, emailMock, input);
            await service.ConfirmAsync(token);

            var clients = await context.Clients
                .IgnoreQueryFilters()
                .Include(c => c.Organization)
                .Include(c => c.RedirectUris)
                .ToListAsync();

            var production = clients.Where(c => c.Organization!.Code == "shop-example-jp").ToList();
            var sandbox = clients.Where(c => c.Organization!.Code == "test-example-jp-sandbox").ToList();
            // 管理画面用とフロント用の 2 件ずつ。どちらも自分のサイトのコールバックを持つ。
            Assert.Equal(2, production.Count);
            Assert.Equal(2, sandbox.Count);
            Assert.All(production, c => Assert.Equal("https://shop.example.jp/ecauth/callback.php", c.RedirectUris!.Single().Uri));
            Assert.All(sandbox, c => Assert.Equal("https://test.example.jp/store/ecauth/callback.php", c.RedirectUris!.Single().Uri));
        }

        // ---- ConfirmAsync 異常系 ----

        [Fact]
        public async Task ConfirmAsync_WithoutAccountsClient_ThrowsNotConfigured()
        {
            // 受付テナントに管理コンソール Client が無いと account_owner の identity を作れない。
            // 識別子の置き場は identity だけ（旧 b2b_user.external_id へのフォールバックは無い）なので、
            // identity 無しの Account を作らず設定不備として 500 で止める。
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService, withAccountsClient: false);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            var token = await RequestAndCaptureTokenAsync(service, emailMock, ValidInput());

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.ConfirmAsync(token));
            Assert.Equal("signup_not_configured", ex.Error);
            Assert.Equal(500, ex.StatusCode);

            // トランザクションごと破棄され、Account / B2BUser / 顧客 Org は残らない
            Assert.Empty(await context.Accounts.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await context.B2BUsers.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await context.Organizations.IgnoreQueryFilters().Where(o => o.Code != Tenant).ToListAsync());
        }

        [Fact]
        public async Task ConfirmAsync_InvalidToken_Throws()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.ConfirmAsync("nonexistent"));
            Assert.Equal("invalid_token", ex.Error);
        }

        [Fact]
        public async Task ConfirmAsync_ExpiredToken_Throws()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            context.SignupRequests.Add(new SignupRequest
            {
                ConfirmTokenHash = HashToken("expired-token"),
                Email = "owner@example.com",
                OrganizationName = "Example Shop",
                ProductionSiteUrl = "https://shop.example.jp",
                EcCubeVersion = "4",
                TenantName = Tenant,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-25)
            });
            await context.SaveChangesAsync();

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.ConfirmAsync("expired-token"));
            Assert.Equal("token_expired", ex.Error);
        }

        /// <summary>
        /// 本番サイト URL 必須化（EcAuth#482）より前に保存された申込は、本番 URL を持たないまま
        /// 確認待ちになっている可能性がある。再バリデーションに任せると「本番サイト URL を
        /// 入力してください」が返るが、確認画面には入力欄が無いため利用者は何もできない。
        /// 再申込しかないことが伝わる専用エラーに振り替えていることを固定する。
        /// </summary>
        [Fact]
        public async Task ConfirmAsync_PendingRequestWithoutProductionUrl_ThrowsNeedsResubmission()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            // RequestAsync は本番必須になったのでこの状態は作れない。デプロイ前に保存された
            // 申込を再現するため、SignupRequest を直接投入する。
            context.SignupRequests.Add(new SignupRequest
            {
                ConfirmTokenHash = HashToken("legacy-token"),
                Email = "owner@example.com",
                OrganizationName = "Example Shop",
                ProductionSiteUrl = null,
                TestSiteUrl = "https://test.example.jp",
                EcCubeVersion = "4",
                TenantName = Tenant,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-1)
            });
            await context.SaveChangesAsync();

            var ex = await Assert.ThrowsAsync<SignupValidationException>(
                () => service.ConfirmAsync("legacy-token"));

            Assert.Equal("signup_needs_resubmission", ex.Error);
            Assert.Equal(422, ex.StatusCode);
            // 入力欄のある画面が無いため、指し示すのは token（＝この申込そのもの）。
            Assert.Equal("token", ex.Field);
            // Organization は作られず、申込も未確認のまま残る。
            Assert.False(await context.Organizations.IgnoreQueryFilters().AnyAsync(o => o.Code != Tenant));
            Assert.Null((await context.SignupRequests.IgnoreQueryFilters().SingleAsync()).ConfirmedAt);
        }

        [Fact]
        public async Task ConfirmAsync_AlreadyConfirmedToken_Throws()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            context.SignupRequests.Add(new SignupRequest
            {
                ConfirmTokenHash = HashToken("confirmed-token"),
                Email = "owner@example.com",
                OrganizationName = "Example Shop",
                ProductionSiteUrl = "https://shop.example.jp",
                EcCubeVersion = "4",
                TenantName = Tenant,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                ConfirmedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-1)
            });
            await context.SaveChangesAsync();

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.ConfirmAsync("confirmed-token"));
            Assert.Equal("already_confirmed", ex.Error);
        }

        [Fact]
        public async Task ConfirmAsync_OrganizationCodeCollision_Throws409()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            // 申込を受け付けた後で、confirm 前に同じホストのサイトが別の Org として作成された
            // ケースを再現する（組織コードは別で衝突しないので、ホスト単位の占有判定で検知する）。
            var token = await RequestAndCaptureTokenAsync(service, emailMock, ValidInput());

            await SeedExistingSiteAsync(context, 99, "race-example-jp", "shop.example.jp");

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.ConfirmAsync(token));
            Assert.Equal("organization_already_exists", ex.Error);
            Assert.Equal(409, ex.StatusCode);
        }

        [Fact]
        public async Task ConfirmAsync_SameEmailDifferentSiteUrl_ThrowsEmailAlreadyRegistered()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out var emailMock, out _);

            // 1 回目: shop.example.jp で confirm → 受付 Org に Account が作られる。
            var firstToken = await RequestAndCaptureTokenAsync(service, emailMock, ValidInput());
            await service.ConfirmAsync(firstToken);

            // 2 回目: 同一メール・異なるサイト URL（another.example.jp）で申込 → confirm。
            // 組織コードは衝突しないが、受付 Org に同一メールの Account が既存のため
            // 事前チェック A で email_already_registered（409）として弾かれる。
            var secondInput = ValidInput() with { ProductionSiteUrl = "https://another.example.jp" };
            var secondToken = await RequestAndCaptureTokenAsync(service, emailMock, secondInput);

            var ex = await Assert.ThrowsAsync<SignupValidationException>(() => service.ConfirmAsync(secondToken));
            Assert.Equal("email_already_registered", ex.Error);
            Assert.Equal("email", ex.Field);
            Assert.Equal(409, ex.StatusCode);
        }

        // ---- GetStatusAsync ----

        [Fact]
        public async Task GetStatusAsync_UnknownToken_ReturnsNotFound()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            Assert.Equal(SignupStatus.NotFound, await service.GetStatusAsync("nonexistent"));
        }

        [Fact]
        public async Task GetStatusAsync_PendingConfirmedExpired()
        {
            var tenantService = CreateTenantService();
            using var context = CreateContextWithAccountsOrg(tenantService);
            var service = CreateService(context, tenantService, out _, out _);

            context.SignupRequests.AddRange(
                new SignupRequest
                {
                    ConfirmTokenHash = HashToken("pending-token"),
                    Email = "a@example.com",
                    OrganizationName = "A",
                    ProductionSiteUrl = "https://a.example.jp",
                    EcCubeVersion = "4",
                    TenantName = Tenant,
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
                },
                new SignupRequest
                {
                    ConfirmTokenHash = HashToken("confirmed-token"),
                    Email = "b@example.com",
                    OrganizationName = "B",
                    ProductionSiteUrl = "https://b.example.jp",
                    EcCubeVersion = "4",
                    TenantName = Tenant,
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                    ConfirmedAt = DateTimeOffset.UtcNow
                },
                new SignupRequest
                {
                    ConfirmTokenHash = HashToken("expired-token"),
                    Email = "c@example.com",
                    OrganizationName = "C",
                    ProductionSiteUrl = "https://c.example.jp",
                    EcCubeVersion = "4",
                    TenantName = Tenant,
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1)
                });
            await context.SaveChangesAsync();

            Assert.Equal(SignupStatus.Pending, await service.GetStatusAsync("pending-token"));
            Assert.Equal(SignupStatus.Confirmed, await service.GetStatusAsync("confirmed-token"));
            Assert.Equal(SignupStatus.Expired, await service.GetStatusAsync("expired-token"));
        }
    }
}
