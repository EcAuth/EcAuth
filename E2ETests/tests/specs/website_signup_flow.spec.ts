import { test, expect, BrowserContext, Locator, Page } from '@playwright/test';
import { createMailbox, extractToken, Mailbox } from '../helpers/mailbox';

/**
 * ecauth-website（ec-auth.io）のフロントを実バックエンドに通すフル結合 E2E。
 *
 * ecauth-website リポジトリ側の E2E（e2e/tests/*.spec.ts）は API を page.route() で
 * スタブするため高速に回るが、**実 API との契約齟齬・実 CORS・実 WebAuthn** は検出できない。
 * 本 spec がその層を担当する:
 *
 *   確認メール URL がフロントを指すか（Signup:ConfirmBaseUrl の配線）
 *     → /signup/confirm/ で確定（クロスオリジン CORS）
 *     → accounts の /passkey/register で実パスキー登録（登録トークンをフラグメントで受け渡し）
 *     → Frontend:BaseUrl 経由でマイページへ復帰
 *     → /mypage/ から PKCE で認可開始 → accounts で実パスキー認証 → 認可コード
 *     → /auth/callback が /v1/token でトークン交換（public client・PKCE）
 *     → /v1/account/organizations でサイト一覧、secret の reveal / 再生成
 *     → マイページの編集 UI から redirect_uri / allowed_rp_ids を実 API で全置換
 *     → リカバリ（マジックリンク）でも同じマイページに着地する
 *     → マイページの「Client を追加」で既存サイトに 2 つ目の Client を足し、そのホストは別申込で取れない
 *
 * 前提（CI では playwright.yml が用意する）:
 *   - IdentityProvider が https://localhost:8081 で稼働し、accounts.ec-auth.io に解決すること
 *   - ecauth-website を hugo server --tlsAuto で E2E_WEBSITE_BASE_URL に配信していること
 *     （配信する ref に Client 設定の編集 UI が含まれること。無い場合は skip せず**失敗**させる。
 *       DOM の有無で skip すると、削除・セレクタ変更・描画失敗という本来検出すべき回帰まで
 *       「機能が無いだけ」と誤認し、CI が緑のまま通ってしまうため）
 *   - サーバ側が以下を website のオリジンに向けて配線していること
 *       Signup__AllowedOrigins__0 / Frontend__BaseUrl /
 *       Signup__ConfirmBaseUrl__accounts / MagicLink__BaseUrl__accounts / ACCOUNTS_REDIRECT_URI
 *
 * ホスト名解決は playwright.config.ts の --host-resolver-rules が
 * ec-auth.io / accounts.ec-auth.io をいずれも 127.0.0.1 に向ける。
 */

/** フロントの配信元。未設定ならこの spec 全体をスキップする（他リポジトリの成果物に依存するため）。 */
const WEBSITE_BASE = process.env.E2E_WEBSITE_BASE_URL;

test.describe.serial('ecauth-website フロント × EcAuth 実バックエンドの結合 E2E', () => {
  test.skip(
    !WEBSITE_BASE,
    'E2E_WEBSITE_BASE_URL が未設定のためスキップ（ecauth-website を hugo server で配信し、'
      + 'サーバ側の Frontend__BaseUrl / Signup__AllowedOrigins をそのオリジンに合わせて起動すること）'
  );

  const websiteBase = (WEBSITE_BASE ?? '').replace(/\/$/, '');
  const accountsHost = process.env.E2E_ACCOUNTS_HOST || 'accounts.ec-auth.io';
  const accountsPageBaseUrl = process.env.E2E_ACCOUNTS_PAGE_URL || `https://${accountsHost}:8081`;

  // run ごとに一意化（前回 run の残存データとの衝突を回避）。
  const runSuffix = `${Date.now()}-${Math.floor(Math.random() * 1000)}`;
  const email = `e2e-website-${runSuffix}@example.com`;
  const productionSiteHost = `web-${runSuffix}.example.com`;
  // 既存サイトに足す 2 つ目の Client（WordPress 想定）のホスト。
  const secondClientHost = `wp-${runSuffix}.example.com`;
  const expectedOrgCode = productionSiteHost.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');

  let mailbox: Mailbox;
  let context: BrowserContext;
  let page: Page;

  let confirmToken: string;

  test.beforeAll(async ({ browser }) => {
    // 本 spec は全経路をブラウザ（フロント）から通すため、API 直叩き用のコンテキストは持たない。
    // 確認メールの本文だけは受信口から読む必要がある。
    mailbox = await createMailbox();

    context = await browser.newContext({ ignoreHTTPSErrors: true });
    await context.credentials.install();

    // サーバーが返す timeout=0 を上書きする（既存 B2B / Account spec と同じ対処）。
    // ページ遷移をまたぐため addInitScript で全ページに適用する。
    await context.addInitScript(() => {
      const originalCreate = navigator.credentials.create.bind(navigator.credentials);
      navigator.credentials.create = (options?: CredentialCreationOptions) => {
        if (options?.publicKey && (!options.publicKey.timeout || options.publicKey.timeout === 0)) {
          options.publicKey.timeout = 60000;
        }
        return originalCreate(options);
      };
      const originalGet = navigator.credentials.get.bind(navigator.credentials);
      navigator.credentials.get = (options?: CredentialRequestOptions) => {
        if (options?.publicKey && (!options.publicKey.timeout || options.publicKey.timeout === 0)) {
          options.publicKey.timeout = 60000;
        }
        return originalGet(options);
      };
    });

    page = await context.newPage();
    // 失敗時の切り分けのため、フロント JS の例外とコンソールエラーを拾う。
    page.on('pageerror', (e) => console.log('[pageerror]', e.message));
    page.on('console', (msg) => {
      if (msg.type() === 'error') {
        console.log('[console.error]', msg.text());
      }
    });
  });

  test.afterAll(async () => {
    // 後始末は互いに独立させる（cleanup の失敗で dispose / close を落とさない）。
    await Promise.allSettled([mailbox?.cleanup(email), context?.close()]);
    await mailbox?.dispose();
  });

  test('申込フォーム（/signup/）から実 API に申し込め、確認メールの URL がフロントを指す', async () => {
    test.setTimeout(30000);

    await page.goto(`${websiteBase}/signup/`);
    await page.fill('#email', email);
    await page.fill('#org', `E2E Website Org ${runSuffix}`);
    await page.fill('#contact', 'E2E Tester');
    await page.fill('#prod', `https://${productionSiteHost}`);
    await page.locator('input[name="ec_cube_version"][value="4"]').check();
    await page.click('#submit-btn');

    // クロスオリジン（ec-auth.io → accounts.ec-auth.io）の CORS もここで通る。
    const status = page.locator('#status');
    await expect(status).toHaveClass(/ok/, { timeout: 15000 });
    await expect(status).toContainText('確認メールを送信しました');

    const message = await mailbox.waitForMessage(email, { subjectIncludes: 'お申し込み確認' });

    // Signup:ConfirmBaseUrl がフロントに向いていること（バックエンド→フロントの URL 契約）。
    const body = message.text || message.html;
    expect(body).toContain(`${websiteBase}/signup/confirm?token=`);

    confirmToken = extractToken(body);
    expect(confirmToken.length).toBeGreaterThan(10);
  });

  test('確認ページ（/signup/confirm/）が実 API で申込を確定し、パスキー登録へ誘導する', async () => {
    test.setTimeout(30000);

    // バックエンドはスラッシュ無しの URL を発行する。静的配信側が
    // クエリを保持したまま /signup/confirm/ へリダイレクトすること自体も検証対象。
    await page.goto(`${websiteBase}/signup/confirm?token=${encodeURIComponent(confirmToken)}`);
    await expect(page).toHaveURL(/\/signup\/confirm\/\?token=/);

    await page.click('#confirm-btn');

    const status = page.locator('#status');
    await expect(status).toHaveClass(/ok/, { timeout: 15000 });
    await expect(status).toContainText(email);
    await expect(page.locator('#next-step')).toBeVisible();
  });

  test('accounts（/passkey/register）で実パスキーを登録し、マイページへ復帰する', async () => {
    test.setTimeout(30000);

    await page.click('#passkey-btn');
    await page.waitForURL(new RegExp('/passkey/register'), { timeout: 15000 });

    // 登録トークンはフラグメントで渡っている（クエリには載らない）。
    const registerUrl = new URL(page.url());
    expect(registerUrl.origin).toBe(accountsPageBaseUrl);
    expect(registerUrl.search).not.toContain('token=');
    expect(new URLSearchParams(registerUrl.hash.replace(/^#/, '')).get('token')).toBeTruthy();

    await page.click('#reg-btn');

    const status = page.locator('#status');
    await expect(status).toBeVisible({ timeout: 15000 });
    const statusClass = await status.getAttribute('class');
    if (statusClass?.includes('err')) {
      console.log('Register error:', await status.textContent());
    }

    // Frontend:BaseUrl の配線どおり、フロントのマイページへ戻る。
    await page.waitForURL(`${websiteBase}/mypage/`, { timeout: 15000 });
    // 登録直後はまだアクセストークンが無いため、ログイン導線が出る。
    await expect(page.locator('#login-view')).toBeVisible();
  });

  test('マイページから PKCE で認可を開始し、パスキー認証 → トークン交換まで通る', async () => {
    test.setTimeout(45000);

    await page.click('#login-btn');
    await page.waitForURL(new RegExp('/passkey/authenticate'), { timeout: 15000 });

    // マイページが組み立てた認可リクエスト（PKCE 必須）。
    const authorizeUrl = new URL(page.url());
    expect(authorizeUrl.origin).toBe(accountsPageBaseUrl);
    expect(authorizeUrl.searchParams.get('code_challenge_method')).toBe('S256');
    expect(authorizeUrl.searchParams.get('code_challenge')).toBeTruthy();
    expect(authorizeUrl.searchParams.get('state')).toBeTruthy();
    expect(authorizeUrl.searchParams.get('redirect_uri')).toBe(`${websiteBase}/auth/callback`);

    await page.click('#auth-btn');

    const status = page.locator('#status');
    await expect(status).toBeVisible({ timeout: 15000 });
    const statusClass = await status.getAttribute('class');
    if (statusClass?.includes('err')) {
      console.log('Authenticate error:', await status.textContent());
    }

    // 認可コードは /auth/callback（フロント）へ返り、auth-callback.js が /v1/token で交換して
    // マイページへ遷移する。中間の callback で止まらずマイページまで到達することを見る。
    await page.waitForURL(`${websiteBase}/mypage/`, { timeout: 20000 });
    await expect(page.locator('#app-view')).toBeVisible({ timeout: 15000 });
    await expect(page.locator('#login-view')).toBeHidden();
  });

  /** 申込で作られたサイトのカードのうち、管理者ログイン用の Client の欄。 */
  function adminClient(): Locator {
    return page
      .locator('.client-item')
      .filter({ hasText: expectedOrgCode })
      .locator('.ci-client[data-purpose="admin"]');
  }

  test('マイページが実 API からサイト一覧を取得して表示する', async () => {
    test.setTimeout(30000);

    // 申込で作られた顧客 Org が出ること（組織コードはサイト host から導出される）。
    // マイページは 1 カード = 1 サイト（Organization）で描画し、その配下に Client を出す。
    // カードのクラス名は Client 単位だった頃から .client-item のまま
    // （単位が変わっていないため据え置き。ecauth-website#29）。
    const card = page.locator('.client-item').filter({ hasText: expectedOrgCode });
    await expect(card).toHaveCount(1, { timeout: 15000 });

    // 申込で作られる Client は管理者ログイン用とお客様ログイン用の 2 件（EcAuth#603）。
    // client_id が画面の用途と食い違っていないことまで見る（取り違えるとログインできない）。
    await expect(card.locator('.ci-client')).toHaveCount(2);
    await expect(card.locator('.ci-client[data-purpose="customer"] code').first()).toContainText('-front-');
    const item = adminClient();
    await expect(item).toHaveCount(1);
    await expect(item.locator('code').first()).not.toContainText('-front-');

    const idRow = item.locator('.secret-row').filter({ hasText: 'Client ID' });
    await expect(idRow.locator('code')).not.toBeEmpty();

    // 一覧では secret を返さないため、既定はマスク表示。
    const secretRow = item.locator('.secret-row').filter({ hasText: 'Client Secret' });
    await expect(secretRow.locator('code')).toHaveText('•'.repeat(16));
  });

  test('client_secret を reveal し、再生成すると値が変わる', async () => {
    test.setTimeout(30000);

    const item = adminClient();
    const secretRow = item.locator('.secret-row').filter({ hasText: 'Client Secret' });

    await secretRow.getByRole('button', { name: '表示' }).click();
    await expect(secretRow.getByRole('button', { name: '隠す' })).toBeVisible({ timeout: 15000 });

    const revealed = (await secretRow.locator('code').textContent())?.trim() ?? '';
    // 暗号化保存された secret が復号されて返ること（マスクでも空でもない）。
    expect(revealed.length).toBeGreaterThan(10);
    expect(revealed).not.toBe('•'.repeat(16));

    page.once('dialog', (dialog) => dialog.accept());
    await secretRow.getByRole('button', { name: '再生成' }).click();

    await expect(page.locator('#list-status')).toHaveClass(/ok/, { timeout: 15000 });
    const regenerated = (await secretRow.locator('code').textContent())?.trim() ?? '';
    expect(regenerated.length).toBeGreaterThan(10);
    expect(regenerated).not.toBe(revealed);
  });

  /**
   * マイページの Client 設定セクション（ecauth-website の mypage.js が data-section で出す）。
   */
  function settingsSection(key: 'redirect_uris' | 'allowed_rp_ids') {
    return adminClient()
      .locator(`.ci-settings[data-section="${key}"]`);
  }

  /** 畳まれていれば開いて返す（reload すると details は閉じた状態に戻る）。 */
  async function openSettings(key: 'redirect_uris' | 'allowed_rp_ids') {
    const section = settingsSection(key);
    await expect(section).toHaveCount(1, { timeout: 15000 });
    if (!(await section.locator('.row-list').isVisible())) {
      await section.locator('summary').click();
    }
    await expect(section.locator('.row-list')).toBeVisible();
    return section;
  }

  /** 設定セクションの入力欄の値を表示順に取り出す。 */
  function inputValuesOf(section: Locator): Promise<string[]> {
    return section.locator('.row-input').evaluateAll((els) => els.map((e) => (e as HTMLInputElement).value));
  }

  /*
   * 以下の初期値アサーションは、期待値を productionSiteHost から**意図的に**組み立てている。
   *
   * CLAUDE.md の「redirect_uri / rp_id をテスト側で組み立てない」が禁じているのは
   * authenticate/verify に**送る値**（セレモニーの入力）であって、期待値ではない。
   * 期待値まで登録値に置き換えると「UI が API の返した値を表示している」ことしか見なくなり、
   * どんな誤った初期値が登録されていても通る恒真式になる — それは EcAuth#481 そのもの。
   *
   * 参照実装 signup_client_b2b_login.spec.ts も同じ使い分けをしている:
   *   :180 / :187  期待値は siteHost から組み立てて登録値と突き合わせる（回帰検出）
   *   :207 / :225  セレモニーに渡すのは API から取った registeredRpId / registeredRedirectUri
   * 画面に出ている値は mypage.js が GET /v1/account/organizations を描画したものなので、
   * 「登録値を使う」側の要請はブラウザ経由で既に満たされている。
   */

  test('マイページの編集 UI から redirect_uri を追加でき、実 API 側に残る', async () => {
    test.setTimeout(45000);

    const section = await openSettings('redirect_uris');

    // 申込が作る初期値は EC-CUBE 4 系のコールバック URL。プラグインが authenticate/verify に
    // 送る値と一致していることを、API 直叩きではなく画面越しに確認する。
    expect(await inputValuesOf(section)).toEqual([`https://${productionSiteHost}/ecauth/callback`]);

    const added = `https://${productionSiteHost}/shop/ecauth/callback`;
    await section.locator('.row-add').click();
    await section.locator('.row-input').nth(1).fill(added);
    await section.getByRole('button', { name: '保存' }).click();

    await expect(section.locator('[data-status="section"]')).toHaveClass(/ok/, { timeout: 15000 });
    await expect(section.locator('.ci-count')).toHaveText('2 件');

    // 画面の状態ではなく、取り直した一覧で永続化を確認する。
    await page.reload();
    const reloaded = await openSettings('redirect_uris');
    // redirect_uri の取得に ORDER BY は無いため、順序ではなく集合で比較する。
    expect((await inputValuesOf(reloaded)).slice().sort()).toEqual(
      [`https://${productionSiteHost}/ecauth/callback`, added].sort()
    );
  });

  test('RP ID の編集は確認ダイアログを経て保存され、サーバ側で正規化される', async () => {
    test.setTimeout(45000);

    const section = await openSettings('allowed_rp_ids');
    expect(await inputValuesOf(section)).toEqual([productionSiteHost]);

    // 大文字で入れてもサーバが小文字（Punycode）に正規化して返す。
    page.once('dialog', (dialog) => dialog.accept());
    await section.locator('.row-input').nth(0).fill(productionSiteHost.toUpperCase());
    await section.getByRole('button', { name: '保存' }).click();

    await expect(section.locator('[data-status="section"]')).toHaveClass(/ok/, { timeout: 15000 });
    expect(await inputValuesOf(section)).toEqual([productionSiteHost]);

    await page.reload();
    const reloaded = await openSettings('allowed_rp_ids');
    expect(await inputValuesOf(reloaded)).toEqual([productionSiteHost]);
  });

  test('実 API の 422 が入力値を含まない理由付きでフロントに表示される', async () => {
    test.setTimeout(45000);

    const section = await openSettings('redirect_uris');

    // https 必須。サーバは入力値をエラーに載せず「N 件目」という位置だけを返す
    // （redirect_uri は user:pass@ を含みうるため）。フロントの行番号と対応することまで見る。
    await section.locator('.row-input').nth(0).fill(`http://${productionSiteHost}/ecauth/callback`);
    await section.getByRole('button', { name: '保存' }).click();

    const status = section.locator('[data-status="section"]');
    await expect(status).toHaveClass(/err/, { timeout: 15000 });
    await expect(status).toContainText('1 件目');
    await expect(status).toContainText('https://');
    // 入力値そのものは反映されない（ログ・エラーレポートに資格情報を残さないため）。
    await expect(status).not.toContainText(productionSiteHost);

    // 失敗しても入力は保持され、直して再送できる状態のままであること。
    expect(await inputValuesOf(section)).toContain(`http://${productionSiteHost}/ecauth/callback`);
    await section.getByRole('button', { name: '取り消し' }).click();
  });

  test('リカバリ: /signin/ からマジックリンクを要求し、マイページに着地する', async () => {
    test.setTimeout(45000);

    // パスキーで得たトークンを捨て、未ログイン状態から始める。
    await page.goto(`${websiteBase}/mypage/`);
    await page.click('#logout-link');
    await expect(page.locator('#login-view')).toBeVisible();

    await page.goto(`${websiteBase}/signin/`);
    await page.fill('#email', email);
    await page.click('#submit-btn');
    await expect(page.locator('#status')).toHaveClass(/ok/, { timeout: 15000 });

    const mail = await mailbox.waitForMessage(email, { subjectIncludes: 'ログインリンク' });

    // MagicLink:BaseUrl がフロントに向いていること。
    const body = mail.text || mail.html;
    expect(body).toContain(`${websiteBase}/signin/magic-link?token=`);
    const magicToken = extractToken(body);

    await page.goto(`${websiteBase}/signin/magic-link?token=${encodeURIComponent(magicToken)}`);
    await expect(page).toHaveURL(/\/signin\/magic-link\/\?token=/);
    await page.click('#login-btn');

    // verify は認可コードではなくトークンを直接返すため /auth/callback を経由しない。
    await page.waitForURL(`${websiteBase}/mypage/`, { timeout: 20000 });
    await expect(page.locator('#app-view')).toBeVisible({ timeout: 15000 });
    await expect(page.locator('.client-item').filter({ hasText: expectedOrgCode })).toHaveCount(1);
  });

  test('申込フォームのサーバ側バリデーションがフロントに正しく伝わる', async () => {
    test.setTimeout(30000);

    // 確認済みのドメインで再申込すると organization_already_exists になる
    // （request 段階の EnsureOrganizationCodesAvailableAsync は 422 を返す）。
    // サーバの field 指定に応じてフロントが該当入力欄を invalid にすることまで見る。
    await page.goto(`${websiteBase}/signup/`);
    await page.fill('#email', `e2e-website-dup-${runSuffix}@example.com`);
    await page.fill('#org', `E2E Dup Org ${runSuffix}`);
    await page.fill('#contact', 'E2E Tester');
    await page.fill('#prod', `https://${productionSiteHost}`);
    await page.click('#submit-btn');

    const status = page.locator('#status');
    await expect(status).toHaveClass(/err/, { timeout: 15000 });
    await expect(status).toContainText('このドメインは既に EcAuth に登録されています');
    await expect(page.locator('#f-prod')).toHaveClass(/invalid/);
  });
  /*
   * 既存サイトへの Client 追加（EcAuthDocs#121 項目 3、ecauth-website#43）。
   * カード内の「Client を追加」フォームから実 API（POST /v1/account/organizations/{id}/clients）で
   * Client を足し、同じカードに並ぶこと、初期値が実 API に残ることを見る。
   *
   * 上の各テストは「管理者ログイン用の Client はサイトに 1 件」を前提にしている
   * （2 件になると strict mode で落ちる）ため、このテストは最後に置く。
   */
  test('マイページの「Client を追加」から実 API で Client を足し、同じカードに並ぶ', async () => {
    test.setTimeout(45000);

    await page.goto(`${websiteBase}/mypage/`);
    await expect(page.locator('#app-view')).toBeVisible({ timeout: 15000 });

    const item = page.locator('.client-item').filter({ hasText: expectedOrgCode });
    await expect(item).toHaveCount(1, { timeout: 15000 });
    await expect(item.locator('.ci-client')).toHaveCount(2);
    // お客様ログイン用は件数に数えない。
    await expect(page.locator('#site-usage')).toHaveText('1 / 10 件');

    await item.getByRole('button', { name: /Client を追加/ }).click();
    const form = item.locator('.client-add');
    await expect(form).toBeVisible();
    await form.locator('.ca-url').fill(`https://${secondClientHost}/blog/`);
    await form.locator('input[type="radio"][value="other"]').check();
    await form.locator('.ca-name').fill('WordPress');
    await form.getByRole('button', { name: '追加する' }).click();

    await expect(page.locator('#list-status')).toHaveClass(/ok/, { timeout: 15000 });
    await expect(page.locator('#list-status')).toContainText('Client を追加しました');

    // サイト（カード）は増えず、管理者ログイン用が 2 件になる。本番の残枠はその件数で数える。
    const reloaded = page.locator('.client-item').filter({ hasText: expectedOrgCode });
    await expect(reloaded).toHaveCount(1);
    await expect(reloaded.locator('.ci-client[data-purpose="admin"]')).toHaveCount(2);
    await expect(page.locator('#site-usage')).toHaveText('2 / 10 件');

    // 追加した Client は表示順ではなく表示名で選ぶ。GET /v1/account/organizations の clients[] は
    // 並び順を保証しておらず（OrderBy 無し）、フロントも受け取った順で描画するため、
    // .nth(1) だと順序が変わったときに既存 Client を掴んで以降の検証がずれる。
    // 既存 Client の表示名はサイトホスト（expectedOrgCode）なので 'WordPress' とは衝突しない。
    const added = reloaded.locator('.ci-client').filter({ has: page.locator('.ci-client-name', { hasText: 'WordPress' }) });
    await expect(added).toHaveCount(1);
    await expect(added.locator('.ci-client-name')).toHaveText('WordPress');

    // 追加 Client の初期 redirect_uri / RP ID は最初の Client と同じ規則で作られ、実 API に残る。
    const rpIds = added.locator('.ci-settings[data-section="allowed_rp_ids"]');
    await rpIds.locator('summary').click();
    expect(await inputValuesOf(rpIds)).toEqual([secondClientHost]);
    const redirectUris = added.locator('.ci-settings[data-section="redirect_uris"]');
    await redirectUris.locator('summary').click();
    expect(await inputValuesOf(redirectUris)).toEqual([`https://${secondClientHost}/blog/ecauth/callback`]);

    // 追加した Client には、お客様ログイン用を 1 クリックで足せる（既存の契約者と同じ導線）。
    await reloaded.locator('.ci-slot').getByRole('button', { name: /お客様ログイン用を追加/ }).click();
    await expect(page.locator('#list-status')).toContainText('お客様ログイン用', { timeout: 15000 });
    await expect(reloaded.locator('.ci-client[data-purpose="customer"]')).toHaveCount(2);
    await expect(reloaded.locator('.ci-slot')).toHaveCount(0);
    await expect(page.locator('#site-usage')).toHaveText('2 / 10 件');

    // 他の組織（受付テナント）が持つホストは追加できない。サーバの 422 がフォームに出る。
    await reloaded.getByRole('button', { name: /Client を追加/ }).click();
    await form.locator('.ca-url').fill(`https://${accountsHost}/`);
    await form.getByRole('button', { name: '追加する' }).click();
    const status = form.locator('[data-status="client-add"]');
    await expect(status).toHaveClass(/err/, { timeout: 15000 });
    await expect(status).toContainText('既に別のサイトとして登録されています');
  });

  test('追加した Client のホストは別の申込で登録できない（占有は Client のホスト単位）', async () => {
    test.setTimeout(30000);

    // 2 つ目の Client のホストはどの組織コードにも写らない。組織コード単位の占有判定のままだと
    // 別の申込者がこのホストで新しい Organization を作れてしまう（EcAuthDocs#121 項目 1）。
    await page.goto(`${websiteBase}/signup/`);
    await page.fill('#email', `e2e-website-wp-${runSuffix}@example.com`);
    await page.fill('#org', `E2E WP Org ${runSuffix}`);
    await page.fill('#contact', 'E2E Tester');
    await page.fill('#prod', `https://${secondClientHost}`);
    await page.click('#submit-btn');

    const status = page.locator('#status');
    await expect(status).toHaveClass(/err/, { timeout: 15000 });
    await expect(status).toContainText('このドメインは既に EcAuth に登録されています');
    await expect(page.locator('#f-prod')).toHaveClass(/invalid/);
  });
});
