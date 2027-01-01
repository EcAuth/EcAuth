import { test, expect, APIRequestContext, BrowserContext, request } from '@playwright/test';
import { signupAndGetAccountToken } from '../helpers/accounts';
import { createMailbox, Mailbox } from '../helpers/mailbox';

/**
 * マイページからのサイト（Organization）追加・削除を、実バックエンドに対して通す（EcAuth#482）。
 *
 * 申込では本番・テストの片方しか登録しないケースがあり、後からもう一方を足す手段が
 * 無かった。Organization = 組織、Client = サイト（EcAuthDocs#121）なので、「追加」には
 * Organization の新規作成と、既存 Organization への Client 追加の 2 経路がある。
 * ユニットテストは InMemory プロバイダで動くため、以下は実 DB でしか確かめられない:
 *   - フィルター付きユニークインデックスによる「1 本番 1 テスト」の担保
 *   - 論理削除しても組織コードが解放されないこと（unique 制約は削除済み行にも効く）
 *   - Client の allowed_rp_ids（JSON 文字列カラム）に対する LIKE プリフィルタでホスト占有が判定されること
 *   - 削除済みサイトの client_id が /platform/v1/client-resolve から引けなくなること
 *
 * 申込と同じく疑似サイトのホストには .test（RFC 6761 の予約 TLD）を使い、run ごとに
 * 一意化して残存データとの衝突を避ける。
 */
test.describe.serial('マイページからのサイト追加・削除', () => {
  const tenantBaseDomain = process.env.E2E_TENANT_BASE_DOMAIN;
  const remote = Boolean(tenantBaseDomain);

  const baseUrl = process.env.E2E_BASE_URL || 'https://localhost:8081';
  const accountsHost =
    process.env.E2E_ACCOUNTS_HOST || (remote ? `stg-accounts.${tenantBaseDomain}` : 'accounts.ec-auth.io');
  const accountsPageBaseUrl =
    process.env.E2E_ACCOUNTS_PAGE_URL || (remote ? `https://${accountsHost}` : `https://${accountsHost}:8081`);
  const accountsClientId = process.env.ACCOUNTS_CLIENT_ID || 'ecauth-admin-console';
  const accountsClientSecret = process.env.ACCOUNTS_CLIENT_SECRET || undefined;
  const accountsRedirectUri =
    process.env.ACCOUNTS_REDIRECT_URI ||
    (remote ? `https://${accountsHost}/auth/callback` : 'https://localhost:8081/auth/callback');

  const runSuffix = `${Date.now()}-${Math.floor(Math.random() * 1000)}`;
  const siteHost = `e2e-site-${runSuffix}.test`;
  const addedSiteHost = `e2e-added-${runSuffix}.test`;
  const addedClientHost = `e2e-wp-${runSuffix}.test`;
  const productionSiteUrl = `https://${siteHost}/`;
  const email = `e2e-site-${runSuffix}@e2e.ec-auth.io`;

  const accountsApiBaseUrl = remote ? `https://${accountsHost}` : baseUrl;

  let api: APIRequestContext;
  let mailbox: Mailbox;
  let context: BrowserContext;
  let accessToken: string;

  // 申込 Org の組織コードは host から導出されるためリトライしても同じになり、
  // 2 回目は必ず organization_already_exists になる（本当の失敗理由が隠れる）。
  test.describe.configure({ retries: 0 });

  const authHeaders = () => ({ Authorization: `Bearer ${accessToken}` });

  test.beforeAll(async ({ browser }) => {
    console.log(`[site-management] site=${siteHost} added=${addedSiteHost} client=${addedClientHost} email=${email}`);

    api = await request.newContext({
      ignoreHTTPSErrors: true,
      ...(remote ? {} : { extraHTTPHeaders: { Host: accountsHost } }),
    });
    mailbox = await createMailbox();

    context = await browser.newContext({ ignoreHTTPSErrors: true });
    await context.credentials.install();

    await context.route(/\/mypage\//, (route) =>
      route.fulfill({ status: 200, contentType: 'text/html', body: '<html><body>mypage stub</body></html>' })
    );

    const result = await signupAndGetAccountToken(api, mailbox, context, {
      baseUrl: accountsApiBaseUrl,
      accountsHost,
      accountsPageBaseUrl,
      accountsClientId,
      accountsClientSecret,
      accountsRedirectUri,
      email,
      organizationName: `E2E Site Management ${runSuffix}`,
      productionSiteUrl,
      ecCubeVersion: '4',
    });
    accessToken = result.accessToken;
  });

  test.afterAll(async () => {
    await Promise.allSettled([mailbox?.cleanup(email), api?.dispose(), context?.close()]);
    await mailbox?.dispose();
  });

  let productionOrgId: number;
  let addedOrgId: number;
  let sandboxOrgId: number;
  let addedClientId: string;
  let addedSecondClientId: string;

  test('申込直後は本番サイト 1 件が一覧に出る', async () => {
    const response = await api.get(`${accountsApiBaseUrl}/v1/account/organizations`, {
      headers: authHeaders(),
    });
    expect(response.status()).toBe(200);

    const body = await response.json();
    expect(body.organizations).toHaveLength(1);
    expect(body.production_site_count).toBe(1);
    // 既定の上限。account.max_sites は DB 直更新で個別に変えられる。
    expect(body.max_sites).toBe(10);

    const [organization] = body.organizations;
    expect(organization.is_sandbox).toBe(false);
    expect(organization.parent_organization_id).toBeNull();
    // 管理画面用とフロント用が 1 件ずつ（EcAuth#603）。1 サイトなので production_site_count は 1 のまま。
    expect(organization.clients.map((c: { subject_type: string }) => c.subject_type).sort()).toEqual(['b2b', 'b2c']);
    productionOrgId = organization.id;
  });

  test('本番サイトを追加できる', async () => {
    const response = await api.post(`${accountsApiBaseUrl}/v1/account/organizations`, {
      headers: authHeaders(),
      data: { site_url: `https://${addedSiteHost}/`, ec_cube_version: '4' },
    });
    expect(response.status()).toBe(201);

    const body = await response.json();
    expect(body.is_sandbox).toBe(false);
    expect(body.code).toBe(addedSiteHost.replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, ''));
    // 初期 redirect_uri は申込と同じ導出（EC-CUBE 4 系は /ecauth/callback）。
    expect(body.client.redirect_uris).toEqual([`https://${addedSiteHost}/ecauth/callback`]);
    expect(body.client.allowed_rp_ids).toContain(addedSiteHost);
    // フロント用は同じ設定で、client_id が別（見た目でも区別できる）。
    expect(body.customer_client.subject_type).toBe('b2c');
    expect(body.customer_client.client_id).toContain('-front-');
    expect(body.customer_client.redirect_uris).toEqual(body.client.redirect_uris);

    addedOrgId = body.id;
    addedClientId = body.client.client_id;
  });

  test('追加したサイトの client_id が client-resolve で解決できる', async () => {
    // プラグインはこのエンドポイントが返す base_url を保存して以降の API 呼び出しに使う。
    const response = await api.get(
      `${baseUrl}/platform/v1/client-resolve?client_id=${encodeURIComponent(addedClientId)}`
    );
    expect(response.status()).toBe(200);

    const body = await response.json();
    expect(body.tenant_name).toBe(addedSiteHost.replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, ''));
  });

  test('既存の Organization に Client を追加できる（Organization は増えない）', async () => {
    // Organization = 組織、Client = サイト（EcAuthDocs#121 項目 3）。EC-CUBE と WordPress を
    // 同じ組織にぶら下げる導線。テナントサブドメイン・RSA 鍵は追加先 Org のものを共有する。
    const response = await api.post(
      `${accountsApiBaseUrl}/v1/account/organizations/${addedOrgId}/clients`,
      {
        headers: authHeaders(),
        data: { site_url: `https://${addedClientHost}/blog/`, ec_cube_version: 'other', app_name: 'WordPress' },
      }
    );
    expect(response.status()).toBe(201);

    const body = await response.json();
    expect(body.organization_id).toBe(addedOrgId);
    expect(body.app_name).toBe('WordPress');
    // 初期 redirect_uri / allowed_rp_ids は最初の Client と同じ導出（ベースパス継承）。
    expect(body.redirect_uris).toEqual([`https://${addedClientHost}/blog/ecauth/callback`]);
    expect(body.allowed_rp_ids).toEqual([addedClientHost]);
    expect(body).not.toHaveProperty('client_secret');
    addedSecondClientId = body.client_id;

    const list = await api.get(`${accountsApiBaseUrl}/v1/account/organizations`, { headers: authHeaders() });
    const listBody = await list.json();
    // 申込 Org + 追加 Org の 2 件のまま。追加 Org の Client はサイト追加時の 2 件 + WordPress。
    // 本番サイト数は管理画面用の Client 単位で 3（フロント用は数えない）。
    expect(listBody.organizations).toHaveLength(2);
    const addedOrg = listBody.organizations.find((o: { id: number }) => o.id === addedOrgId);
    expect(addedOrg.clients).toHaveLength(3);
    expect(addedOrg.clients.map((c: { client_id: string }) => c.client_id)).toContain(addedSecondClientId);
    expect(listBody.production_site_count).toBe(3);
  });

  test('既存の Client にフロント用の Client を追加でき、2 回目は 409 になる', async () => {
    // 申込で両方作られるようになる前の契約者のための経路（EcAuth#603）。
    // 上で追加した WordPress の Client は管理画面用だけなので、それを使う。
    const listClients = async () => {
      const list = await api.get(`${accountsApiBaseUrl}/v1/account/organizations`, { headers: authHeaders() });
      const listBody = await list.json();
      const org = listBody.organizations.find((o: { id: number }) => o.id === addedOrgId);
      return { source: org.clients.find((c: any) => c.client_id === addedSecondClientId), count: listBody.production_site_count };
    };
    const before = await listClients();
    expect(before.source.can_add_customer_client).toBe(true);
    expect(before.source.customer_client_id).toBeNull();

    const url = `${accountsApiBaseUrl}/v1/account/clients/${before.source.id}/customer-client`;
    const response = await api.post(url, { headers: authHeaders() });
    expect(response.status()).toBe(201);
    const body = await response.json();
    expect(body.subject_type).toBe('b2c');
    expect(body.redirect_uris).toEqual([`https://${addedClientHost}/blog/ecauth/callback`]);
    expect(body.allowed_rp_ids).toEqual([addedClientHost]);
    expect(body).not.toHaveProperty('client_secret');

    const again = await api.post(url, { headers: authHeaders() });
    expect(again.status()).toBe(409);
    expect((await again.json()).error).toBe('customer_client_already_exists');

    const after = await listClients();
    expect(after.source.can_add_customer_client).toBe(false);
    expect(after.source.customer_client_id).toBe(body.id);
    // 枠は使わない。
    expect(after.count).toBe(before.count);
  });

  test('追加した Client は追加先 Organization のテナントで client-resolve できる', async () => {
    const response = await api.get(
      `${baseUrl}/platform/v1/client-resolve?client_id=${encodeURIComponent(addedSecondClientId)}`
    );
    expect(response.status()).toBe(200);

    const body = await response.json();
    // テナント名は最初のサイトのホスト由来のまま（項目 2 は後回し）。client-resolve は client_id 単位。
    expect(body.tenant_name).toBe(addedSiteHost.replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, ''));
  });

  test('管理外の Organization には Client を追加できない', async () => {
    const response = await api.post(`${accountsApiBaseUrl}/v1/account/organizations/999999/clients`, {
      headers: authHeaders(),
      data: { site_url: `https://e2e-foreign-${runSuffix}.test/` },
    });
    expect(response.status()).toBe(404);
    expect((await response.json()).error).toBe('not_found');
  });

  test('本番サイトと同じドメインでもテストサイトを追加できる', async () => {
    // 組織コードは -sandbox 接尾辞で分かれるため、自分の本番 Org とは衝突しない。
    const response = await api.post(`${accountsApiBaseUrl}/v1/account/organizations`, {
      headers: authHeaders(),
      data: {
        site_url: `https://${addedSiteHost}/`,
        is_sandbox: true,
        parent_organization_id: addedOrgId,
      },
    });
    expect(response.status()).toBe(201);

    const body = await response.json();
    expect(body.is_sandbox).toBe(true);
    expect(body.code).toMatch(/-sandbox$/);
    expect(body.parent_organization_id).toBe(addedOrgId);
    sandboxOrgId = body.id;
  });

  test('1 本番あたりテストサイトは 1 件まで', async () => {
    const response = await api.post(`${accountsApiBaseUrl}/v1/account/organizations`, {
      headers: authHeaders(),
      data: {
        site_url: `https://e2e-second-${runSuffix}.test/`,
        is_sandbox: true,
        parent_organization_id: addedOrgId,
      },
    });
    expect(response.status()).toBe(422);
    expect((await response.json()).error).toBe('sandbox_already_exists');
  });

  test('管理外の Organization を親には指定できない', async () => {
    const response = await api.post(`${accountsApiBaseUrl}/v1/account/organizations`, {
      headers: authHeaders(),
      data: {
        site_url: `https://e2e-orphan-${runSuffix}.test/`,
        is_sandbox: true,
        // 申込・追加で払い出された Id とは無関係の値。存在しても管理外なら同じ扱い。
        parent_organization_id: 999999,
      },
    });
    expect(response.status()).toBe(422);
    expect((await response.json()).error).toBe('invalid_parent');
  });

  test('本番サイトを削除すると配下のテストサイトも消える', async () => {
    const response = await api.post(
      `${accountsApiBaseUrl}/v1/account/organizations/${addedOrgId}/delete`,
      { headers: authHeaders() }
    );
    expect(response.status()).toBe(200);

    const body = await response.json();
    expect(body.deleted_organization_ids).toEqual(expect.arrayContaining([addedOrgId, sandboxOrgId]));

    // 一覧からは消え、申込で作られた本番サイトだけが残る。
    const list = await api.get(`${accountsApiBaseUrl}/v1/account/organizations`, { headers: authHeaders() });
    const listBody = await list.json();
    expect(listBody.organizations.map((o: { id: number }) => o.id)).toEqual([productionOrgId]);
  });

  test('削除したサイトの client_id は client-resolve から引けなくなる', async () => {
    // プラグインが接続先 IdP を解決できなくなることが「削除したら止まる」の実効的な担保。
    const response = await api.get(
      `${baseUrl}/platform/v1/client-resolve?client_id=${encodeURIComponent(addedClientId)}`
    );
    expect(response.status()).toBe(404);
  });

  test('削除したドメインは再登録できない', async () => {
    // 論理削除では組織コードを解放しない（課金集計で別サイトの利用期間が混ざるため）。
    const response = await api.post(`${accountsApiBaseUrl}/v1/account/organizations`, {
      headers: authHeaders(),
      data: { site_url: `https://${addedSiteHost}/` },
    });
    expect(response.status()).toBe(422);
    expect((await response.json()).error).toBe('organization_deleted');
  });

  test('追加した Client のホストも再登録できない（占有は Client のホスト単位）', async () => {
    // 2 つ目の Client のホストはどの組織コードにも写らない。組織コード単位の占有判定では
    // このホストで新しい Organization を作れてしまうため、Client の allowed_rp_ids で判定する
    // （EcAuthDocs#121 項目 1）。削除済み Org の Client が持つホストも解放しない。
    const response = await api.post(`${accountsApiBaseUrl}/v1/account/organizations`, {
      headers: authHeaders(),
      data: { site_url: `https://${addedClientHost}/` },
    });
    expect(response.status()).toBe(422);
    expect((await response.json()).error).toBe('organization_deleted');
  });

  test('削除済み Organization には Client を追加できない', async () => {
    const response = await api.post(
      `${accountsApiBaseUrl}/v1/account/organizations/${addedOrgId}/clients`,
      { headers: authHeaders(), data: { site_url: `https://e2e-late-${runSuffix}.test/` } }
    );
    expect(response.status()).toBe(404);
  });

  test('テストサイトを削除すると同じ本番の枠が空く', async () => {
    // 「サイト追加 → 動作確認 → 旧サイト削除」で付け替えるための前提。
    // 枠の解放を検証するには **同じ親** で「作る → 埋まっている → 消す → また作れる」を
    // 通す必要がある。別の親に作るだけでは、枠が解放されない実装でも成功してしまう。
    const addSandbox = (host: string) =>
      api.post(`${accountsApiBaseUrl}/v1/account/organizations`, {
        headers: authHeaders(),
        data: {
          site_url: `https://${host}.test/`,
          is_sandbox: true,
          parent_organization_id: productionOrgId,
        },
      });

    // 1 件目は作れる。
    const first = await addSandbox(`e2e-slot1-${runSuffix}`);
    expect(first.status()).toBe(201);
    const firstId = (await first.json()).id as number;

    // 枠が埋まっている間は 2 件目を作れない。
    const blocked = await addSandbox(`e2e-slot2-${runSuffix}`);
    expect(blocked.status()).toBe(422);
    expect((await blocked.json()).error).toBe('sandbox_already_exists');

    // 1 件目を削除すると枠が空く。
    const deleted = await api.post(
      `${accountsApiBaseUrl}/v1/account/organizations/${firstId}/delete`,
      { headers: authHeaders() }
    );
    expect(deleted.status()).toBe(200);

    // 同じ親に作り直せる（フィルター付きユニークインデックスが deleted_at IS NULL を
    // 条件に含めているため、論理削除済みの行は枠を占有しない）。
    const again = await addSandbox(`e2e-slot3-${runSuffix}`);
    expect(again.status()).toBe(201);
    expect((await again.json()).parent_organization_id).toBe(productionOrgId);
  });
});
