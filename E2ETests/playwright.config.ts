import { defineConfig, devices } from '@playwright/test';

/**
 * Read environment variables from file.
 * https://github.com/motdotla/dotenv
 */
// import dotenv from 'dotenv';
// import path from 'path';
// dotenv.config({ path: path.resolve(__dirname, '.env') });

/**
 * See https://playwright.dev/docs/test-configuration.
 */
export default defineConfig({
  testDir: './tests',
  /* Run tests in files in parallel */
  fullyParallel: true,
  /* Fail the build on CI if you accidentally left test.only in the source code. */
  forbidOnly: !!process.env.CI,
  /* Retry on CI only */
  retries: process.env.CI ? 2 : 0,
  /* Opt out of parallel tests on CI. */
  workers: process.env.CI ? 1 : undefined,
  /* Reporter to use. See https://playwright.dev/docs/test-reporters */
  reporter: 'html',
  /* Shared settings for all the projects below. See https://playwright.dev/docs/api/class-testoptions. */
  use: {
    /* Base URL to use in actions like `await page.goto('/')`. */
    // baseURL: 'http://127.0.0.1:3000',

    /* Collect trace when retrying the failed test. See https://playwright.dev/docs/trace-viewer */
    trace: 'on-first-retry',
    screenshot: {
      mode: 'only-on-failure',
      fullPage: true,
    },
    video: 'retain-on-failure',
    ignoreHTTPSErrors: true,
    // Docker環境でのホスト名解決のため
    extraHTTPHeaders: {},
    // mockopenidproviderのホスト名を127.0.0.1にマッピング
    baseURL: undefined,
  },

  /* Configure projects for major browsers */
  projects: [
    {
      name: 'chromium',
      use: {
        ...devices['Desktop Chrome'],
        // ホスト名解決のマッピング。
        // - accounts.ec-auth.io: Account 申込フローの passkey 登録/認証で使う accounts テナント
        //   （3 セグメント以上で TenantMiddleware が tenant=accounts に解決）。CI / ローカル両方で必要。
        //   WebAuthn の rp_id を origin と一致させ、B2BUser 解決を accounts テナントで行うため、
        //   passkey ページはこのホストで配信する。
        // - ec-auth.io: ecauth-website（Hugo）のフロント配信元。website_signup_flow spec が
        //   本番と同じホスト名でフロントを開くために必要（MAP は完全一致なので accounts とは別に要る）。
        //   crypto.subtle（PKCE）は secure context 必須で、ec-auth.io は localhost 扱いされないため、
        //   フロントは hugo server --tlsAuto の HTTPS で配信する（証明書は ignoreHTTPSErrors で許容）。
        // - mockopenidprovider: ローカル Docker 環境の MockIdP 解決（GitHub Actions では不要）。
        launchOptions: {
          args: [
            '--host-resolver-rules=' + [
              'MAP accounts.ec-auth.io 127.0.0.1',
              'MAP ec-auth.io 127.0.0.1',
              // - *.test:443: EC-CUBE プラグイン結合 E2E の店舗。ホスト側の 443 は CI の runner で
              //   使用中のことがあるため、Caddy は別のポートで公開する。URL はポート無しのまま、
              //   接続先だけを差し替える（ポートは eccube-e2e.sh が渡す）。下の *.test より先に置く。
              ...(process.env.E2E_HTTPS_PORT
                ? [`MAP *.test:443 127.0.0.1:${process.env.E2E_HTTPS_PORT}`]
                : []),
              // - *.test: 申込で作られた顧客 Client を検証する spec が使う疑似サイトホスト
              //   （signup_client_b2b_login.spec.ts）。WebAuthn は rp_id と origin の一致を
              //   要求するため、申込サイトのホスト名で IdP を開けるようにする。
              //   .test は RFC 6761 の予約 TLD で公開解決されないため、実在ドメインと衝突しない。
              //   TenantMiddleware が先頭セグメントをテナント名にするのは 3 セグメント以上の
              //   ときだけなので、2 セグメントに保てば既定テナントに解決される。
              'MAP *.test 127.0.0.1',
              ...(process.env.CI
                ? []
                : ['MAP mockopenidprovider:8081 127.0.0.1:9091', 'MAP mockopenidprovider:8080 127.0.0.1:9090']),
            ].join(','),
          ],
        },
      },
    },

    // {
    //   name: 'firefox',
    //   use: { ...devices['Desktop Firefox'] },
    // },

    // {
    //   name: 'webkit',
    //   use: { ...devices['Desktop Safari'] },
    // },

    /* Test against mobile viewports. */
    // {
    //   name: 'Mobile Chrome',
    //   use: { ...devices['Pixel 5'] },
    // },
    // {
    //   name: 'Mobile Safari',
    //   use: { ...devices['iPhone 12'] },
    // },

    /* Test against branded browsers. */
    // {
    //   name: 'Microsoft Edge',
    //   use: { ...devices['Desktop Edge'], channel: 'msedge' },
    // },
    // {
    //   name: 'Google Chrome',
    //   use: { ...devices['Desktop Chrome'], channel: 'chrome' },
    // },
  ],
  outputDir: 'test-results/',
  /* Run your local dev server before starting the tests */
  // webServer: {
  //   command: 'npm run start',
  //   url: 'http://127.0.0.1:3000',
  //   reuseExistingServer: !process.env.CI,
  // },
});
