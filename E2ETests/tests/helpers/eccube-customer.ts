import { expect, Page } from '@playwright/test';
import type { Mailbox } from './mailbox';

/**
 * EC-CUBE の店舗側（お客様）のパスキー操作。
 *
 * 管理画面用の eccube-admin.ts と対になる。店舗側のパスキーに対応した系だけが実装を持つ。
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
    page.once('dialog', (dialog) => dialog.accept());
    await page.click('.ecauth-passkey-delete button[type="submit"]');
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
