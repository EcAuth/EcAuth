import { expect, Page } from '@playwright/test';
import type { Mailbox } from './mailbox';
import { ADMIN_BASE_2, PLUGIN_ID_2, submitAndExpectDialog2 } from './eccube-admin';

/**
 * EC-CUBE の店舗側（お客様）のパスキー操作。
 *
 * 管理画面用の eccube-admin.ts と対になる。
 */
export interface EcCubeCustomer {
  /** 導入したプラグインが、お客様用の設定欄を持つ版かどうか */
  isSupported(adminPage: Page, shopBaseUrl: string): Promise<boolean>;

  /** プラグイン設定画面で、お客様用の client_id / client_secret を保存する */
  saveClientCredentials(
    adminPage: Page,
    shopBaseUrl: string,
    clientId: string,
    clientSecret: string
  ): Promise<void>;

  /** 管理画面で本会員を 1 人作る */
  createCustomer(adminPage: Page, shopBaseUrl: string, email: string, password: string): Promise<void>;

  /** メールアドレスとパスワードでログインする */
  login(page: Page, shopBaseUrl: string, email: string, password: string): Promise<void>;

  /** マイページで、パスワードで本人確認をしてからパスキーを追加する */
  registerPasskey(page: Page, shopBaseUrl: string, password: string): Promise<void>;

  logout(page: Page, shopBaseUrl: string): Promise<void>;

  /** ログイン画面のパスキーボタンからログインし、マイページを開けることを確かめる */
  passkeyLogin(page: Page, shopBaseUrl: string): Promise<void>;

  /** 登録済みのパスキーで本人確認ができることを確かめる */
  reauthenticate(page: Page, shopBaseUrl: string): Promise<void>;

  /** マイページで唯一のパスキーを削除する */
  deletePasskey(page: Page, shopBaseUrl: string): Promise<void>;

  /** 会員登録の確認メールを有効にする。無効の店舗では、パスワードを決めない会員登録ができない */
  enableSignupConfirmation(adminPage: Page, shopBaseUrl: string): Promise<void>;

  /** パスワードを決めずに会員登録し、確認メールのリンクを開いた画面でパスキーを作る */
  signUpWithPasskey(page: Page, shopBaseUrl: string, mailbox: Mailbox, email: string): Promise<void>;

  /** マイページでメールアドレスを変える */
  changeEmail(page: Page, shopBaseUrl: string, email: string): Promise<void>;

  /** マイページから退会する */
  withdraw(page: Page, shopBaseUrl: string): Promise<void>;

  /** ログイン画面のパスキーボタンを押し、EcAuth がそのパスキーを知らないと答えることを確かめる */
  expectPasskeyRemoved(page: Page, shopBaseUrl: string): Promise<void>;
}

/**
 * パスワードでログインした直後に出る案内から、パスキーを設定する。4 系と 2 系で要素の ID は同じ。
 *
 * 案内を出さない版のプラグインでは何もせずに false を返す。
 */
export async function setUpPasskeyFromPrompt(page: Page): Promise<boolean> {
  if ((await page.locator('#ecauth-passkey-setup').count()) === 0) {
    return false;
  }
  await page.click('#ecauth-passkey-setup-button');
  await expect(page.locator('#ecauth-passkey-setup-done')).toBeVisible({ timeout: 30000 });
  // 「続ける」で、ログイン後に本来進むはずだった画面へ進む。移動先は本体が決める
  // （4 系の既定はトップページ、2 系はマイページ）ので、案内とログイン画面に残らないことだけを確かめる
  await Promise.all([
    page.waitForURL((url) => !url.pathname.includes('ecauth'), { timeout: 30000 }),
    page.click('#ecauth-passkey-setup-continue'),
  ]);
  expect(new URL(page.url()).pathname).not.toMatch(/login/);
  return true;
}

/**
 * マイページの一覧で「削除」を押し、確認に答える。確認の取り方がプラグインの版で違う。
 * 画面部品（auth-js 0.3.0）に載せ替える前の版は window.confirm、後の版は行の中の「削除する」。
 */
async function clickDeletePasskey(page: Page): Promise<void> {
  const inlineConfirm = page.locator('.ecauth-ui-confirm [data-ecauth-confirm]').first();
  const usesInlineConfirm = (await inlineConfirm.count()) > 0;
  if (!usesInlineConfirm) {
    page.once('dialog', (dialog) => dialog.accept());
  }
  await page.click('.ecauth-passkey-delete button[type="submit"]');
  if (usesInlineConfirm) {
    await inlineConfirm.click();
  }
}

const PASSKEY_LIST_4 = '#ecauth-passkey-list li';

export const eccube4Customer: EcCubeCustomer = {
  async isSupported(adminPage, shopBaseUrl) {
    await adminPage.goto(`${shopBaseUrl}/admin/ecauth_login43/config`);
    await expect(adminPage.locator('input[name="config[client_id]"]')).toBeVisible();
    return (await adminPage.locator('input[name="config[front_client_id]"]').count()) > 0;
  },

  async saveClientCredentials(adminPage, shopBaseUrl, clientId, clientSecret) {
    await adminPage.goto(`${shopBaseUrl}/admin/ecauth_login43/config`);
    await adminPage.fill('input[name="config[front_client_id]"]', clientId);
    await adminPage.fill('input[name="config[front_client_secret]"]', clientSecret);
    await adminPage.click('button[type="submit"]');
    await expect(adminPage.locator('.alert-success')).toBeVisible({ timeout: 30000 });
  },

  async createCustomer(adminPage, shopBaseUrl, email, password) {
    await adminPage.goto(`${shopBaseUrl}/admin/customer/new`);
    const field = (name: string) => adminPage.locator(`[name="admin_customer${name}"]`);
    await field('[name][name01]').fill('結合');
    await field('[name][name02]').fill('太郎');
    await field('[kana][kana01]').fill('ケツゴウ');
    await field('[kana][kana02]').fill('タロウ');
    await field('[postal_code]').fill('5300001');
    await field('[address][pref]').selectOption('27');
    await field('[address][addr01]').fill('大阪市北区梅田');
    await field('[address][addr02]').fill('1-1-1');
    await field('[email]').fill(email);
    await field('[phone_number]').fill('0600000000');
    await field('[plain_password][first]').fill(password);
    await field('[plain_password][second]').fill(password);
    // 本会員
    await field('[status]').selectOption('2');
    await adminPage.click('#customer_form button[type="submit"]');
    await expect(adminPage.locator('.alert-success')).toBeVisible({ timeout: 30000 });
  },

  async login(page, shopBaseUrl, email, password) {
    await page.goto(`${shopBaseUrl}/mypage/login`);
    await page.fill('#login_mypage input[name="login_email"]', email);
    await page.fill('#login_mypage input[name="login_pass"]', password);
    await Promise.all([
      page.waitForURL((url) => url.pathname !== '/mypage/login', { timeout: 30000 }),
      page.click('#login_mypage button[type="submit"]'),
    ]);
  },

  async registerPasskey(page, shopBaseUrl, password) {
    await page.goto(`${shopBaseUrl}/mypage/ecauth/passkey`);
    await page.click('#ecauth-passkey-add');
    await page.fill('#ecauth-passkey-password', password);
    await page.click('#ecauth-passkey-password-form button[type="submit"]');
    await page.click('#ecauth-passkey-create-button');
    await expect(page.locator('#ecauth-passkey-success')).toBeVisible({ timeout: 30000 });
    // 一覧は EcAuth から取得しているので、ここに出れば登録先と会員の対応が取れている
    await expect(page.locator(PASSKEY_LIST_4)).toHaveCount(1);
  },

  async logout(page, shopBaseUrl) {
    await page.goto(`${shopBaseUrl}/logout`);
    await page.goto(`${shopBaseUrl}/mypage/`);
    await expect(page).toHaveURL(/\/mypage\/login/);
  },

  async passkeyLogin(page, shopBaseUrl) {
    // ログインが必要な画面を開いてログイン画面に回されたところから始め、元の画面に戻ることも確かめる
    await page.goto(`${shopBaseUrl}/mypage/`);
    await expect(page).toHaveURL(/\/mypage\/login/);
    const button = page.locator('#login_mypage #ecauth-customer-login-button');
    await expect(button).toBeVisible();
    await Promise.all([page.waitForURL((url) => url.pathname === '/mypage/', { timeout: 30000 }), button.click()]);
    await expect(page.locator('body')).toContainText('結合 太郎');
  },

  async reauthenticate(page, shopBaseUrl) {
    await page.goto(`${shopBaseUrl}/mypage/ecauth/passkey`);
    await page.click('#ecauth-passkey-add');
    await page.click('#ecauth-passkey-reauth-button');
    await expect(page.locator('#ecauth-passkey-create-button')).toBeVisible({ timeout: 30000 });
  },

  async deletePasskey(page, shopBaseUrl) {
    await page.goto(`${shopBaseUrl}/mypage/ecauth/passkey`);
    await clickDeletePasskey(page);
    await expect(page.locator('#ecauth-passkey-success')).toBeVisible({ timeout: 30000 });
    // 一覧の取得に失敗したときも件数は 0 になるので、空と分かったときだけ出る文で確かめる
    await expect(page.getByText('登録済みのパスキーはありません。')).toBeVisible();
  },

  async enableSignupConfirmation(adminPage, shopBaseUrl) {
    await adminPage.goto(`${shopBaseUrl}/admin/setting/shop`);
    // 見た目はトグルで、チェックボックス自体は隠れている
    await adminPage.locator('#shop_master_option_customer_activate').setChecked(true, { force: true });
    await adminPage.click('form[name="form1"] button[type="submit"]');
    await expect(adminPage.locator('.alert-success')).toBeVisible({ timeout: 30000 });
    await expect(adminPage.locator('#shop_master_option_customer_activate')).toBeChecked();
  },

  async signUpWithPasskey(page, shopBaseUrl, mailbox, email) {
    await page.goto(`${shopBaseUrl}/entry`);
    const field = (name: string) => page.locator(`[name="entry${name}"]`);
    await field('[name][name01]').fill('結合');
    await field('[name][name02]').fill('太郎');
    await field('[kana][kana01]').fill('ケツゴウ');
    await field('[kana][kana02]').fill('タロウ');
    await field('[postal_code]').fill('5300001');
    await field('[address][pref]').selectOption('27');
    await field('[address][addr01]').fill('大阪市北区梅田');
    await field('[address][addr02]').fill('1-1-1');
    await field('[phone_number]').fill('0600000000');
    await field('[email][first]').fill(email);
    await field('[email][second]').fill(email);
    await field('[user_policy_check]').check();
    await field('[ecauth_passkey_signup]').check();
    await page.click('button[name="mode"][value="confirm"]');
    await page.click('button[name="mode"][value="complete"]');
    await page.waitForURL(/\/entry\/complete/, { timeout: 30000 });

    const message = await mailbox.waitForMessage(email, { subjectIncludes: '会員登録のご確認' });
    const activateUrl = message.text.match(/https:\/\/\S+\/entry\/activate\/\w+/)?.[0];
    expect(activateUrl, '確認メールに本会員登録の URL がありません').toBeTruthy();
    expect(activateUrl).toContain(`${shopBaseUrl}/`);
    await page.goto(activateUrl!);

    // プラグインは会員の変更を画面の応答の後に EcAuth へ送る。直前に別の会員がこのアドレスを
    // 手放したばかりだと、届くまでは断られる（subject_in_use）ので、ボタンを押し直して待つ。
    // 失敗の理由は画面では決まった文になるため、サーバーの応答を添える。
    await expect(async () => {
      const optionsPromise = page.waitForResponse(
        (res) => new URL(res.url()).pathname === '/ecauth/customer/passkey/entry/options',
        { timeout: 10000 }
      );
      await page.click('#ecauth-entry-passkey-button', { timeout: 5000 });
      const options = await optionsPromise;
      expect(options.status(), `entry/options の応答: ${options.ok() ? 'ok' : await options.text()}`).toBe(200);
    }).toPass({ intervals: [3000], timeout: 20000 });
    await expect(page.locator('#ecauth-entry-passkey-done')).toBeVisible({ timeout: 30000 });
  },

  async changeEmail(page, shopBaseUrl, email) {
    await page.goto(`${shopBaseUrl}/mypage/change`);
    await page.fill('[name="entry[email][first]"]', email);
    await page.fill('[name="entry[email][second]"]', email);
    await Promise.all([
      page.waitForURL(/\/mypage\/change_complete/, { timeout: 30000 }),
      page.click('.ec-RegisterRole__actions button[type="submit"]'),
    ]);
  },

  async withdraw(page, shopBaseUrl) {
    await page.goto(`${shopBaseUrl}/mypage/withdraw`);
    await page.click('.ec-withdrawRole button[value="confirm"]');
    await Promise.all([
      page.waitForURL(/\/mypage\/withdraw_complete/, { timeout: 30000 }),
      page.click('.ec-withdrawConfirmRole button[type="submit"]'),
    ]);
  },

  async expectPasskeyRemoved(page, shopBaseUrl) {
    // プラグインは退会を画面の応答の後に送るので、届くまで少し待つことがある。届く前は
    // EcAuth の検証が通り、店舗が該当する会員なしとして断るため、下の応答にはならない。
    await expect(async () => {
      await page.goto(`${shopBaseUrl}/mypage/login`);
      const verifyPromise = page.waitForResponse(
        (res) => new URL(res.url()).pathname === '/ecauth/customer/passkey/login/verify',
        { timeout: 10000 }
      );
      await page.click('#login_mypage #ecauth-customer-login-button');
      const verify = await verifyPromise;
      expect(verify.ok(), 'EcAuth が退会した会員のパスキーを受け付けました').toBe(false);
      expect(await verify.json()).toEqual({ error: 'unknown_credential' });
    }).toPass({ intervals: [3000], timeout: 30000 });
  },
};

// ---------------------------------------------------------------------------
// EC-CUBE 2 系
// ---------------------------------------------------------------------------

const PLUGIN_CONFIG_PATH_2 = `${ADMIN_BASE_2}load_plugin_config.php?plugin_id=${PLUGIN_ID_2}`;
const LOGIN_BUTTON_2 = '#login_mypage #ecauth-customer-login-button';

/** 会員登録画面と管理画面の会員登録で共通の項目を埋める。項目名は両方とも同じ */
async function fillCustomer2(page: Page, email: string): Promise<void> {
  const field = (name: string) => page.locator(`#form1 [name="${name}"]`);
  await field('name01').fill('結合');
  await field('name02').fill('太郎');
  await field('kana01').fill('ケツゴウ');
  await field('kana02').fill('タロウ');
  await field('zip01').fill('530');
  await field('zip02').fill('0001');
  await field('pref').selectOption('27');
  await field('addr01').fill('大阪市北区梅田');
  await field('addr02').fill('1-1-1');
  await field('tel01').fill('06');
  await field('tel02').fill('0000');
  await field('tel03').fill('0000');
  await field('email').fill(email);
  await field('reminder').selectOption('1');
  await field('reminder_answer').fill('結合テスト');
  await page.locator('#form1 [name="sex"][value="1"]').check();
  await page.locator('#form1 [name="mailmaga_flg"][value="3"]').check();
}

export const eccube2Customer: EcCubeCustomer = {
  async isSupported(adminPage, shopBaseUrl) {
    await adminPage.goto(`${shopBaseUrl}${PLUGIN_CONFIG_PATH_2}`);
    await expect(adminPage.locator('input[name="client_id"]')).toBeVisible();
    return (await adminPage.locator('input[name="front_client_id"]').count()) > 0;
  },

  async saveClientCredentials(adminPage, shopBaseUrl, clientId, clientSecret) {
    await adminPage.goto(`${shopBaseUrl}${PLUGIN_CONFIG_PATH_2}`);
    await adminPage.fill('input[name="front_client_id"]', clientId);
    await adminPage.fill('input[name="front_client_secret"]', clientSecret);
    await submitAndExpectDialog2(
      adminPage,
      () => adminPage.click('button:has-text("登録")'),
      '設定を保存しました'
    );
  },

  async createCustomer(adminPage, shopBaseUrl, email, password) {
    await adminPage.goto(`${shopBaseUrl}${ADMIN_BASE_2}customer/edit.php`);
    // 本会員
    await adminPage.locator('#form1 [name="status"][value="2"]').check();
    await fillCustomer2(adminPage, email);
    await adminPage.fill('#form1 [name="password"]', password);
    await adminPage.fill('#form1 [name="password02"]', password);
    await adminPage.click('a:has-text("確認ページへ")');
    await adminPage.click('a:has-text("この内容で登録する")');
    await expect(adminPage.locator('a:has-text("続けて登録を行う")')).toBeVisible({ timeout: 30000 });
  },

  async login(page, shopBaseUrl, email, password) {
    await page.goto(`${shopBaseUrl}/mypage/login.php`);
    await page.fill('#login_mypage input[name="login_email"]', email);
    await page.fill('#login_mypage input[name="login_pass"]', password);
    await page.click('#login_mypage #log');
    // パスキーを持たない会員は、マイページの前にパスキーの設定の案内へ進む版がある
    await expect(page.locator('.nav_ecauth_passkey, #ecauth-passkey-setup').first()).toBeVisible({ timeout: 30000 });
  },

  async registerPasskey(page, shopBaseUrl, password) {
    await page.goto(`${shopBaseUrl}/mypage/ecauth_passkey.php`);
    await page.click('#ecauth-passkey-add');
    await page.fill('#ecauth-passkey-password', password);
    await page.click('#ecauth-passkey-password-form button[type="submit"]');
    await page.click('#ecauth-passkey-create-button');
    await expect(page.locator('#ecauth-passkey-success')).toBeVisible({ timeout: 30000 });
    // 一覧は EcAuth から取得しているので、ここに出れば登録先と会員の対応が取れている
    await expect(page.locator('.ecauth-passkey-list li')).toHaveCount(1);
  },

  async logout(page, shopBaseUrl) {
    await page.goto(`${shopBaseUrl}/mypage/`);
    await page.click('input[alt="ログアウト"]');
    await expect(page.locator('input[alt="ログアウト"]')).toHaveCount(0, { timeout: 30000 });
  },

  async passkeyLogin(page, shopBaseUrl) {
    // ログインが必要な画面を開いてログイン画面に回されたところから始め、元の画面に戻ることも確かめる
    await page.goto(`${shopBaseUrl}/mypage/change.php`);
    await expect(page.locator(LOGIN_BUTTON_2)).toBeVisible();
    await page.click(LOGIN_BUTTON_2);
    await expect(page.locator('.nav_ecauth_passkey')).toBeVisible({ timeout: 30000 });
    expect(new URL(page.url()).pathname).toBe('/mypage/change.php');
    await expect(page.locator('#mypagecolumn .user_name')).toContainText('結合 太郎');
  },

  async reauthenticate(page, shopBaseUrl) {
    await page.goto(`${shopBaseUrl}/mypage/ecauth_passkey.php`);
    await page.click('#ecauth-passkey-add');
    await page.click('#ecauth-passkey-reauth-button');
    await expect(page.locator('#ecauth-passkey-create-button')).toBeVisible({ timeout: 30000 });
  },

  async deletePasskey(page, shopBaseUrl) {
    await page.goto(`${shopBaseUrl}/mypage/ecauth_passkey.php`);
    await clickDeletePasskey(page);
    await expect(page.locator('#ecauth-passkey-success')).toBeVisible({ timeout: 30000 });
    // 一覧の取得に失敗したときも件数は 0 になるので、空と分かったときだけ出る文で確かめる
    await expect(page.getByText('登録済みのパスキーはありません。')).toBeVisible();
  },

  async enableSignupConfirmation(adminPage, shopBaseUrl) {
    // 2 系の初期値は無効。店舗と同じく、パラメーター設定の画面で変える
    await adminPage.goto(`${shopBaseUrl}${ADMIN_BASE_2}system/parameter.php`);
    await adminPage.fill('input[name="CUSTOMER_CONFIRM_MAIL"]', 'true');
    await submitAndExpectDialog2(
      adminPage,
      () => adminPage.click('a:has-text("この内容で登録する")'),
      'パラメーターの設定が完了しました'
    );
    // 定数はキャッシュのファイルから読まれ、OPcache のために反映が数秒遅れることがある。
    // プラグインの設定画面の警告が消えるまで待つ。
    await expect(async () => {
      await adminPage.goto(`${shopBaseUrl}${PLUGIN_CONFIG_PATH_2}`);
      await expect(adminPage.locator('input[name="front_client_id"]')).toBeVisible();
      await expect(adminPage.locator('#ecauth-customer-confirm-mail-notice')).toHaveCount(0, { timeout: 1000 });
    }).toPass({ intervals: [1000], timeout: 20000 });
  },

  async signUpWithPasskey(page, shopBaseUrl, mailbox, email) {
    // 会員登録画面は、利用規約の画面から進まないと開けない
    await page.goto(`${shopBaseUrl}/entry/kiyaku.php`);
    await page.click('a:has(img[alt="同意して会員登録へ"])');
    await fillCustomer2(page, email);
    await page.fill('#form1 [name="email02"]', email);
    await page.check('#ecauth-entry-passkey-signup');
    const [confirmResponse] = await Promise.all([
      page.waitForResponse((res) => res.request().isNavigationRequest() && res.request().method() === 'POST'),
      page.click('#confirm'),
    ]);

    // 本体の確認画面は入力値を hidden に入れる。サーバーで作ったパスワードが出ていないこと。
    // 画面の値だけでは、JavaScript が後から消した場合を見逃すので、応答の HTML も確かめる
    await expect(page.locator('#send')).toBeVisible();
    const confirmHtml = await confirmResponse.text();
    for (const name of ['password', 'password02']) {
      const tags = confirmHtml.match(new RegExp(`<input[^>]*\\sname="${name}"[^>]*>`, 'g')) ?? [];
      // 値が入っていても、失敗のログにパスワードを出さないよう、真偽値で比べる
      expect(tags.length, `確認画面の ${name} の数`).toBe(1);
      expect(/\svalue=""/.test(tags[0] ?? ''), `確認画面の HTML に ${name} の値が出ています`).toBe(true);
      await expect(page.locator(`#form1 [name="${name}"]`)).toHaveValue('');
    }
    await page.click('#send');
    await page.waitForURL(/\/entry\/complete\.php/, { timeout: 30000 });

    // 本体は、登録フォームを送った時点で完了画面用の会員 ID をセッションに入れる。
    // 確認メールのリンクを開く前に完了画面を開いても、パスキーを作れないこと
    await page.goto(`${shopBaseUrl}/regist/complete.php`);
    // 本体はこの場合も完了画面を表示する。エラー画面を「パスキーの欄が無い」と取り違えないために見る
    await expect(page.locator('#complete_area')).toContainText('本登録が完了いたしました');
    await expect(page.locator('#ecauth-regist-passkey')).toHaveCount(0);

    const message = await mailbox.waitForMessage(email, { subjectIncludes: '会員登録のご確認' });
    // 本体はメールの本文と件名も画面と同じフィルタに通す。画面用の HTML が混ざっていないこと
    expect(`${message.subject}\n${message.text}`).not.toMatch(/<\/?[a-z]/i);
    const activateUrl = message.text.match(/https:\/\/\S+\/regist\/\S*\?mode=regist&id=\w+/)?.[0];
    expect(activateUrl, '確認メールに本会員登録の URL がありません').toBeTruthy();
    expect(activateUrl).toContain(`${shopBaseUrl}/`);
    await page.goto(activateUrl!);

    // 4 系と同じ理由で、直前に手放されたアドレスのときは断られることがある（subject_in_use）
    await expect(async () => {
      const optionsPromise = page.waitForResponse(
        (res) => new URL(res.url()).pathname === '/ecauth/customer/entry-options.php',
        { timeout: 10000 }
      );
      await page.click('#ecauth-regist-passkey-button', { timeout: 5000 });
      const options = await optionsPromise;
      expect(options.status(), `entry-options の応答: ${options.ok() ? 'ok' : await options.text()}`).toBe(200);
    }).toPass({ intervals: [3000], timeout: 20000 });
    await expect(page.locator('#ecauth-regist-passkey-done')).toBeVisible({ timeout: 30000 });
  },

  async changeEmail(page, shopBaseUrl, email) {
    await page.goto(`${shopBaseUrl}/mypage/change.php`);
    await page.fill('#form1 [name="email"]', email);
    await page.fill('#form1 [name="email02"]', email);
    await page.click('#form1 input[alt="確認ページへ"]');
    await Promise.all([
      page.waitForURL(/\/mypage\/change_complete\.php/, { timeout: 30000 }),
      page.click('#complete'),
    ]);
  },

  async withdraw(page, shopBaseUrl) {
    await page.goto(`${shopBaseUrl}/mypage/refusal.php`);
    await page.click('#refusal');
    await Promise.all([
      page.waitForURL(/\/mypage\/refusal_complete\.php/, { timeout: 30000 }),
      page.click('#refuse_do'),
    ]);
  },

  async expectPasskeyRemoved(page, shopBaseUrl) {
    // 退会は画面の処理の後に送られるので、届くまで少し待つことがある（4 系と同じ）
    await expect(async () => {
      await page.goto(`${shopBaseUrl}/mypage/login.php`);
      const verifyPromise = page.waitForResponse(
        (res) => new URL(res.url()).pathname === '/ecauth/customer/login-verify.php',
        { timeout: 10000 }
      );
      await page.click(LOGIN_BUTTON_2);
      const verify = await verifyPromise;
      expect(verify.ok(), 'EcAuth が退会した会員のパスキーを受け付けました').toBe(false);
      expect(await verify.json()).toEqual({ error: 'unknown_credential' });
    }).toPass({ intervals: [3000], timeout: 30000 });
  },
};
