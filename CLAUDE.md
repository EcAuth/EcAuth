# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

詳細なアーキテクチャ、開発ガイドライン、E2E テスト方法は @docs/CLAUDE.md を参照してください。

## 概要

OpenID Connect の ID フェデレーションに特化した Identity Provider システムです。

## 開発コマンド

```bash
# ビルド
dotnet build EcAuth.sln

# テスト実行
dotnet test IdentityProvider.Test/IdentityProvider.Test.csproj

# E2Eテスト（E2ETestsディレクトリで）
cd E2ETests && pnpm install && pnpm exec playwright test
```

## 注意事項

- 日本語で回答してください
- docs/ は EcAuthDocs リポジトリを clone したものです
- 起動時に docs/ の内容を最新の main ブランチに更新してください

### NuGet パッケージの更新とロックファイル

依存は間接依存まで `packages.lock.json` に固定し、CI と Docker は `dotnet restore --locked-mode` で復元する。
取得元は `nuget.config` の `packageSourceMapping` で限定し、`EcAuth.*` は GitHub Packages だけから取る。

- `csproj` のパッケージを変えたら、`dotnet restore EcAuth.sln --force-evaluate` を実行し、変わった
  `packages.lock.json` を一緒にコミットする
- `NU1004` で CI が失敗したら、ロックファイルの更新漏れ。Dependabot の PR では、IdentityProvider を参照する
  IdentityProvider.Test 側が更新されないことがある（dependabot/dependabot-core#12318）。PR のブランチで上のコマンドを
  実行して push する
- `NU1403` は、同じ版なのに中身が違うことを示す。ロックファイルを作り直して済ませず、原因を確かめる
- `dotnet ef migrations bundle` を手元で実行すると、ロックファイルに `net10.0/linux-x64` の節が足される。コミットしない
- GitHub の Dependabot alerts は NuGet のロックファイルを読まない。間接依存の脆弱性は、復元時の警告（`NU1901`〜`NU1904`）で確かめる

### 環境変数の配線ルール

環境変数の値は 1Password で一元管理されているが、1Password から各ランタイムへの **配線（マッピング）** は以下の4箇所に分散している。新しい環境変数を追加・変更する場合は、**必ず全箇所を確認**すること。

| 配線先 | ファイル | 用途 |
|--------|----------|------|
| ローカル開発 | `.env.dev.tpl`, `.env.staging.tpl` | `op run --env-file=...` でサブプロセスに注入（平文 `.env` は生成しない） |
| CI（Staging） | `.github/workflows/staging.yml` | `1password/load-secrets-action` で CI 環境変数に展開 |
| CI（Production） | `.github/workflows/production.yml` | 同上 |
| Azure ランタイム | `ecauth-infrastructure/environments/staging/main.tf` | Terraform `onepassword_item` → `app_settings` |

**特に注意が必要なケース:**
- DbInitializer / シーダーが参照する環境変数は **Azure ランタイム（Terraform `app_settings`）** に設定が必要。CI ワークフローに定義があっても、Terraform に漏れているとアプリ起動時にシーダーがスキップされる
- B2BPasskeySeeder は DEV 環境では `DEFAULT_*` を、Staging/Production では `STAGING_*` / `PROD_*` プレフィックスの変数を参照する分岐がある。シーダーのコード（`B2BPasskeySeeder.cs`）で実際に参照される全変数名を確認すること

**配線先は「消費箇所」で判断する（4箇所すべてに一律で入れない）:**

> ⚠️ レビュー bot（CodeRabbit / github-actions）は「新規環境変数を 4 箇所すべてに追加せよ」と機械的に指摘しがちだが、**配線先はその変数がどこで消費されるかで決まる**。以下の区別に従うこと（この区別は設計判断であり、未追跡の欠落ではない）。

- **CI ステップ（マイグレーション / デプロイ / 起動時シード）が参照する値** → CI ワークフロー（`staging.yml` / `production.yml`）にも配線する。
  - 例: `ACCOUNTS_*` / `STG_ACCOUNTS_*` / `SENDGRID_API_KEY`（`production.yml` に存在。コメント「実際のランタイム注入は Terraform app_settings。ここは CI 配線」を参照）。
- **アプリのリクエスト処理時のみ消費される非秘密の設定値** → CI ワークフローには**入れない**。`.env.dev.tpl`（ローカル）+ **Azure ランタイム（Terraform `app_settings`）** のみに配線する。CI はランタイム `app_settings` を運ばないため。
  - 例: `Signup:ConfirmBaseUrl:{tenant}` / `MagicLink:BaseUrl:{tenant}`（`BuildConfirmUrl` / `BuildMagicLinkUrl` がリクエスト時に参照。`.yml` には無いのが正しい）。
- **機能が動作する環境にのみ配線する**。例: `accounts` / `stg-accounts`（Account 申込・マジックリンク）機能は**本番 App Service のみ**で動く（staging は F プランで accounts org をシードしない）。よって配線先は `environments/production/main.tf` であって `environments/staging/main.tf` ではなく、staging の `.env.staging.tpl` / `staging.yml` にも入れない。

### Application Insights 上のステップ別プロファイリング

`/token` `/userinfo` `register/verify` `authenticate/verify` の各エンドポイントは、`IdentityProvider.Telemetry.TimingScope` を使った `using` ブロックで処理ステップ毎の所要時間を `Activity.Current` のタグとして記録している。Azure Monitor が `Activity` タグを自動的に `customDimensions` にマッピングするため、本番テレメトリ上で内訳をクエリできる。

タグキーは `step.{step_name}.elapsed_ms`。値はミリ秒単位の文字列（`InvariantCulture` の `F3` フォーマット、例: `"12.345"`）。Azure Monitor の OpenTelemetry エクスポーターは数値型の Activity タグを customDimensions に出力しないため、SDK 側で文字列化してから `SetTag` する。クエリ側は `todouble(customDimensions["..."])` で数値として扱う。

#### 計測対象（2026-04 時点）

| エンドポイント | ステップ |
|---|---|
| `/token` | `client_lookup` / `client_secret_verify` / `auth_code_lookup` / `auth_code_mark_used` / `user_lookup` / `token_generate`（内訳: `usage_record` — MAU 記録、EcAuthDocs#45） |
| `/userinfo` | `auth_header_parse` / `token_transport_check` / `access_token_validate` / `user_lookup` |
| `/api/external-userinfo` | `auth_header_parse` / `access_token_validate` / `external_userinfo_fetch` |
| `register/verify` | `client_authenticate` / `service_call`（内訳: `challenge_lookup` / `fido2_make_credential` / `credential_persist` / `challenge_consume`） |
| `authenticate/verify` | `client_authenticate` / `service_call`（内訳: `challenge_lookup` / `session_client_verify` / `credential_lookup` / `credential_organization_verify` / `fido2_make_assertion` / `signcount_persist` / `challenge_consume`） |
| `/api/signup/request` | `validate` / `persist` / `send_email` |
| `/api/signup/confirm` | `token_lookup` / `confirm`（内訳: `client_secret_protect`） |
| `/api/signup/status` | `status_lookup` |
| `/api/account/magic-link/request` | `rate_limit` / `account_lookup` / `persist` / `send_email` |
| `/api/account/magic-link/verify` | `token_lookup` / `token_consume` |

#### Application Insights クエリ例

`/token` の各ステップの p50 / p95 を分解:

```kusto
requests
| where url has "/v1/token" and timestamp > ago(7d)
| extend
    step_client_lookup = todouble(customDimensions["step.client_lookup.elapsed_ms"]),
    step_auth_code_lookup = todouble(customDimensions["step.auth_code_lookup.elapsed_ms"]),
    step_auth_code_mark_used = todouble(customDimensions["step.auth_code_mark_used.elapsed_ms"]),
    step_user_lookup = todouble(customDimensions["step.user_lookup.elapsed_ms"]),
    step_token_generate = todouble(customDimensions["step.token_generate.elapsed_ms"])
| summarize
    p50_total = percentile(duration, 50),
    p95_total = percentile(duration, 95),
    p50_client = percentile(step_client_lookup, 50),
    p50_auth_code = percentile(step_auth_code_lookup, 50),
    p50_user = percentile(step_user_lookup, 50),
    p50_token = percentile(step_token_generate, 50)
```

`authenticate/verify` の Fido2 検証本体（`fido2_make_assertion`）が主因かを確認:

```kusto
requests
| where url has "authenticate/verify" and timestamp > ago(7d)
| extend
    step_fido2 = todouble(customDimensions["step.fido2_make_assertion.elapsed_ms"]),
    step_lookup = todouble(customDimensions["step.credential_lookup.elapsed_ms"])
| summarize
    p50_total = percentile(duration, 50),
    p50_fido2 = percentile(step_fido2, 50),
    p50_lookup = percentile(step_lookup, 50)
| extend
    fido2_share = round(p50_fido2 / p50_total * 100, 1)
```

#### 計測ポイントの追加方法

```csharp
using IdentityProvider.Telemetry;

using (TimingScope.Begin("my_step"))
{
    await SomeAsyncWork();
}
```

- `Activity.Current` が null（ローカル開発で Application Insights 未設定など）の場合は no-op
- ネスト可、各スコープが独立して `step.{name}.elapsed_ms` タグを付与

#### 起動時（`app.Run()` 前）のログは App Insights ではなく `AppServiceConsoleLogs` を見る

**重要**: `DbInitializer` / 各 `Seeder`（`OrganizationClientSeeder` の B2C→B2B 補正など）の起動ログは
**App Insights の `traces` / `AppTraces` には出ない**。App Insights（OpenTelemetry）のログ送信パイプラインは
host start（`app.Run()` 内の `TelemetryHostedService.StartAsync`）で初めて起動するため、それより前に走る
起動コードのログは exporter に届かない（`Microsoft.Hosting.Lifetime` の「Application started」が host start の境界）。

これらの起動ログは **コンテナ stdout（既定の Console ロガー）→ Log Analytics の `AppServiceConsoleLogs`** に出る。
本番 Web App の診断設定（`ecauth-prod-0e9f509a-diag`）が `AppServiceConsoleLogs` / `AppServiceAppLogs` /
`AppServiceHTTPLogs` を ワークスペース `ecauth-prod-0e9f509a-insights-law`（ワークスペースベース App Insights の
バック）へ送る配線を**既に持っている**。したがって起動診断はインフラ変更なしで観測できる。

```kusto
// 起動シーダー / DbInitializer の実行・補正ログ（Log Analytics ワークスペースに対して実行）
AppServiceConsoleLogs
| where TimeGenerated > ago(1d)
| where ResultDescription has "DbInitializer"
     or ResultDescription has "SubjectType を"   // B2C→B2B 補正ログ（補正が発火したときのみ出力）
     or ResultDescription has "Seeder"
| project TimeGenerated, ResultDescription
| order by TimeGenerated asc
```

- 切り分けの原則: 起動・マイグレーション・シーダー等 `app.Run()` 前の診断は **`AppServiceConsoleLogs`**、
  リクエスト処理時（host start 後）の診断は **`traces` / `AppTraces`**。「App Insights に出ない」と感じたら、
  まず参照テーブルの取り違えを疑う（起動前ログを App Insights に押し込む `ForceFlush` 等の小細工は不要・無効）。

### B2B パスキー authenticate/verify の検証レイヤ（WebAuthn §7.2）

`B2BPasskeyService.VerifyAuthenticationAsync` は assertion 検証の前に 5 段の検証を行う。
**どれも冗長ではない**（EcAuth#516 でこの多くが欠けていたことが判明した）。順序と目的:

| # | 検証 | 失敗理由ログ | 何を守るか |
|---|------|--------------|-----------|
| 1 | セッションとリクエスト元 Client の突合（`client.Id == challenge.ClientId`） | `session_client_mismatch` | 別 Client が発行したセッションを自分の `client_id` で持ち込み、認可コードを自分宛に発行させる経路 |
| 2 | §7.2 Step 5: `challenge.AllowedCredentialIds` との照合 | `credential_not_allowed` | このセッションで発行していないクレデンシャルでの認証 |
| 3 | §7.2 Step 6: `challenge.Subject` との照合 | `credential_subject_mismatch` | b2b_subject 指定経路で、確定済みユーザー以外のクレデンシャルでの認証。登録側の `ExpectedSubject` 突合と対称 |
| 4 | Organization スコープ（`credential.B2BSubject` が Client の Organization の `B2BUser` に属するか） | `credential_organization_mismatch` | **同一 rp_id を共有する別 Organization 間の越境**。同一ドメインで本番サイトとサンドボックスサイトの両方を申し込むと `allowed_rp_ids` が同値になりうるため、rpIdHash 検証では防げない |
| 5 | `isUserHandleOwner` コールバック（Fido2.NetLib 経由） | — | Step 6 の後者（ユーザー未確定経路）の要件 |

判断の根拠:

- **Organization 検証（#4）は #2 / #3 では代替できない。** `CreateAuthenticationOptionsAsync` の
  b2b_subject 指定経路は、リクエスト由来の `b2b_subject` をそのまま使う（この API は無認証で呼べる）。
  Organization で絞らなければ他 Organization のユーザーの b2b_subject を指定できてしまい、
  その場合 #2 / #3 は「発行した一覧」「確定した subject」と整合するので通過する。
  → **options 側でも Organization で絞る**ことと、verify 側の #4 の両方が必要。
  この不変条件は `AuthorizeByRegistrationTokenAsync` が登録トークンに対して既に課しているものと同じ。
- **`rpIdHash` 検証では足りない。** Fido2.NetLib の origin / rpIdHash 検証は
  `ServerDomain = challenge.RpId` に基づくため、rp_id が違うクレデンシャルは落ちる。
  逆に**同一 rp_id なら Organization / Client をまたいでも通る**。
- **#2 を自前で実装しているのは Fido2.NetLib と二重防御にするため。** `OriginalOptions.AllowCredentials`
  も発行時の値へ復元してライブラリ側の照合にも掛けているが、失敗理由を構造化ログに出し、
  ユニットテスト（`IFido2` はモック）で守れる形にするために自前チェックを残す。
- **`webauthn_challenge.allowed_credential_ids` の 3 状態**（NULL / `"[]"` / 要素あり）は意図的。
  NULL は「発行時に記録していない」（登録チャレンジ、カラム追加前の既存行）、`"[]"` は
  「allowCredentials を空で発行した」（discoverable credential フロー）。どちらも §7.2 Step 5 の
  「空でない場合」を満たさないため照合しないが、事後に理由を切り分けられるよう区別して保存する。
- **Client 境界（同一 Organization 内の Client 間）は #2 が担う。** ただし b2b_subject 未指定経路の
  allowCredentials は現在 Organization 単位で発行しているため、この経路では実質 Organization
  境界と同じになる。`CreateAuthenticationOptionsAsync` のコメントにある移行
  （rk フラグ保存 → `ResidentKey.Required` 化 → 既存ユーザー再登録 → 空 allowCredentials へ切替）を
  終えた時点で、#2 が自動的に Client 境界の強制になる。

### E2E テストの実装上の要点

`E2ETests/` で B2B パスキーや申込フローを扱うときに、毎回ソースから再導出する羽目になる事実をまとめる。

#### プラグインが呼ぶのは `https://{tenant_name}.ec-auth.io`（店舗のホストではない）

EC-CUBE プラグインは、まず `/platform/v1/client-resolve` に `client_id` を投げ、返ってきた
`base_url`（= `https://{tenant_name}.{PlatformApi:BaseDomain}`、`Controllers/Platform/ClientResolveController.cs:60-61`）を
設定値 `ecauth_base_url` として保存し、**以降の API 呼び出しをすべてそこへ送る**
（4 系 `Controller/Admin/ConfigController.php` の `clientResolveService->resolve()`、
2 系 `SC_Helper_EcAuthLogin2.php` の `CLIENT_RESOLVE_PATH`）。

つまり実運用では **1 リクエストに 2 種類のホストが登場する**:

| 役割 | ホスト | 理由 |
|---|---|---|
| ブラウザ（`navigator.credentials.create` / `get`） | 店舗のホスト（= `rp_id`） | WebAuthn が origin と `rp_id` の一致を要求する |
| サーバー（`*/options`・`*/verify` の HTTP 呼び出し） | `{tenant_name}.ec-auth.io` | プラグインが保存した `ecauth_base_url` |

E2E でこれを一体にして「ブラウザから直接 API を叩く」と、`Host` が店舗のホストになって
`TenantMiddleware` が既定テナントに解決してしまい、`WebAuthnChallenge` のグローバルクエリフィルタ
（`Models/EcAuthDbContext.cs`）が顧客 Organization の行に一致せず **`Session not found or expired` (400)** になる。
これは **テストの誤りであってプロダクトの不具合ではない**。`tests/helpers/b2b-passkey.ts` の `B2BContext` が
`api`（テナントの `Host` を付けた `APIRequestContext`）と `page`（`rp_id` と一致する origin）を分けているのはこのため。

#### `redirect_uri` / `rp_id` をテスト側で組み立てない

`authenticate/verify` の `redirect_uri` は登録値と**完全一致**で検証される（`Controllers/B2BPasskeyController.cs`）。
B2C の `/v1/authorization` も同じく登録済み `RedirectUris` と完全一致で検証し、不一致は State に封緘する前に
400 で返す（`Controllers/AuthorizationController.cs`、EcAuthDocs#100）。
テストで期待値を組み立てると「申込が登録した初期値」と「プラグインが送る値」のズレ（EcAuth#481 の本体）が
検出できない。`GET /v1/account/clients` で取得した登録済みの値をそのまま使うこと。

#### 疑似店舗ホストに `.test` を使う

`.test` は RFC 6761 の予約 TLD で公開解決されず、実在ドメインと衝突しない。本番 DB に残っても
テストデータであることが明確になる。`Middlewares/TenantMiddleware.cs` の `ExtractTenantNameFromHost` が先頭セグメントを
テナント名として扱うのは **3 セグメント以上**のときだけなので、`e2e-{RUN}.test` の 2 セグメントに
保てば既定テナントに解決される。Playwright 側は `playwright.config.ts` の
`--host-resolver-rules` に `MAP *.test 127.0.0.1` を入れて解決させる。

#### IdP を叩くホスト名は `AllowedHosts` にも載せる

`Host` ヘッダは `appsettings*.json` の `AllowedHosts` で許可リスト制（EcAuthDocs#102。`*` だと任意の
`Host` で discovery の `issuer` / `jwks_uri` が攻撃者ドメインに書き換わる）。本番は `*.ec-auth.io`、
Development は `localhost` / `127.0.0.1` / `ec-auth.io` / `*.ec-auth.io` / `*.test`。App Service の既定ホスト
（`{app}.azurewebsites.net`）は `WEBSITE_HOSTNAME` から `Security/HostFilteringSetup.cs` が補完する
（health check と staging の verify がこのホストで来るため。Terraform / CI には配線しない）。
E2E で新しいホスト名の IdP を開くときは `--host-resolver-rules` と併せて
`appsettings.Development.json` の `AllowedHosts` にも足すこと。漏れると 400 で落ちる。

#### 申込が作る Organization と組織コードの導出

申込は入力された URL ごとに独立した Organization を作る（最大 2 件）。組織コードは
そのままテナント名になり、プラグインが接続する `https://{tenant}.ec-auth.io` に現れる。

| サイト | 組織コード | `IsSandbox` |
|---|---|---|
| 本番 | ホスト名から導出（`shop.example.jp` → `shop-example-jp`） | `false` |
| テスト | 導出結果 + **`-sandbox`**（`stg.example.jp` → `stg-example-jp-sandbox`） | `true` |

導出は lowercase → 先頭 `www.` 除去 → 英数以外の連続を `-` に畳む（`SignupService.DeriveOrganizationCode`）。

**サンドボックスに必ず `-sandbox` が付く理由**は、本番と同じドメイン（あるいは `www.` の
有無だけが違うドメイン）でもテスト Org を作れるようにするため。付けないと導出後コードが
本番と衝突し、テスト環境を別ドメインで持たない顧客は検証にも本番 Org を使うしかなくなる。
副次的に、接続先 URL を見ただけで本番かサンドボックスかが判別できる。

同一ドメインで両方作った場合、2 つの Client は `allowed_rp_ids` も `redirect_uri` も同じ値に
なりうるが問題は起きない。プラグインは自分の `client_id` から `/platform/v1/client-resolve` で
テナントを引くため、資格情報を差し替えるだけで本番 / サンドボックスを行き来できる。

組織コードは DNS ラベル 1 つ分なので 63 文字を超えられない（`MaxOrganizationCodeLength`）。
超える申込は `invalid_site_url` で弾く。

**ドメインの占有は組織コードではなく Client のホスト（`allowed_rp_ids`）単位で判定する**
（EcAuthDocs#121 項目 1、`OrganizationProvisioningService.EnsureHostsAvailableAsync`）。
Organization = 組織、Client = サイトであり、`POST /v1/account/organizations/{id}/clients` で
既存 Organization に 2 つ目以降の Client（WordPress 等）を足せる。2 つ目以降のホストはどの
組織コードにも写らないため、組織コード単位の判定では別の申込者が同じホストで新しい
Organization を作れてしまう。判定は正規化済み RP ID の完全一致で、呼び出し元が管理する
Organization 群（本番とそのサンドボックス）内の重複は許可する。`allowed_rp_ids` は JSON
文字列カラムなので、SQL 側は `LIKE '%"host"%'` でプリフィルタし、メモリ上で完全一致を確定する。
`POST /v1/account/clients/{id}/allowed-rp-ids` にも同じ判定を掛ける（迂回路にしない）。
`account.max_sites` の単位も本番 Organization 配下の **Client 数**。Client を減らす経路は無い
（EcAuthDocs#144）。

#### `wwwroot/b2b-passkey-test.html` の配信条件

静的ファイル配信は **`app.Environment.IsProduction()` のときだけ**テナント限定になる
（`Program.cs` の `UseWhen` — ホストが 3 セグメント以上かつ先頭が `DEFAULT_ORGANIZATION_TENANT_NAME`）。
本番では `production.ec-auth.io` からしか見えず、顧客テナントのサブドメインでは 404 になる。
Development / Staging では `app.UseStaticFiles()` が無条件に効く。

#### ローカルでの再実行

```bash
op run --env-file=.env.dev.tpl -- docker compose -p ec-auth up -d --build identityprovider
cd E2ETests && pnpm exec playwright test tests/specs/signup_client_b2b_login.spec.ts --reporter=list
```

### EC-CUBE プラグイン結合 E2E

`eccube_plugin_signup_login.spec.ts` は EC-CUBE 4 系 / 2 系を実際に起動し、
**申込 → プラグイン設定 → パスキー登録 → 管理画面ログイン**を通す。お客様用の設定欄を持つ
版のプラグインでは、会員のパスキー登録・ログイン・削除と、パスワードを決めない会員登録・
メールアドレスの変更・退会も通す。API だけで検証する
`signup_client_b2b_login.spec.ts` では守れない「プラグインが実際に送る値」まで突き合わせる。

```bash
./E2ETests/scripts/eccube-e2e.sh up      # ホスト名を採番して compose を起動（op run 経由）
./E2ETests/scripts/eccube-e2e.sh test tests/specs/eccube_plugin_signup_login.spec.ts --reporter=list
./E2ETests/scripts/eccube-e2e.sh down    # ボリュームごと破棄
```

CI は `.github/workflows/eccube_plugin_e2e.yml`（`main.yml` から呼ばれる）。プラグインの ref と
package-api 経由インストールを `workflow_dispatch` の入力で切り替えられる。

EC-CUBE 側の DB は PostgreSQL が既定で、CI は MySQL でも回す（`db: [pgsql, mysql]` のマトリクス）。
プラグインには DB ごとに分かれるコード（会員の同期で行をロックするときの待ち時間の設定、列・索引・表の作成）が
あり、会員の登録・変更・退会まで通すこの E2E でないと MySQL 側を通らない。手元で MySQL にするには
`E2E_ECCUBE_DB` を付けて起動する（`compose.e2e-eccube.mysql.yaml` を重ねる）。選んだ DB は
`.e2e-eccube.env` に残るので、`test` / `logs` / `down` には付けなくてよい。

```bash
E2E_ECCUBE_DB=mysql ./E2ETests/scripts/eccube-e2e.sh up
```

#### package-api（検証キー）経由でローカル実行する

オーナーズストアのリリース申請で発行される検証キー（`X-ECCUBE-KEY`）を渡すと、4 系プラグインを
実際の package-api から入れて検証できる。`op run` は env-file に無い変数をシェルからそのまま通すので、
インラインで渡せばよい。

```bash
ECCUBE_AUTHENTICATION_KEY=$(op read 'op://EcAuth/eccube4-ecauth-plugin/eccube_authentication_key') \
  ./E2ETests/scripts/eccube-e2e.sh up
# バージョンを固定する場合は ECAUTH_PLUGIN_VERSION=1.0.1 も併せて渡す（非秘密）
```

> ⚠️ **`ECCUBE_AUTHENTICATION_KEY` を `.env.dev.tpl` に入れてはいけない**（レビュー bot が
> 「配線が漏れている」と指摘しがちだが、意図的に入れていない）。4 系プラグインの
> `docker-entrypoint.sh` は**キーが非空ならインストール元を package-api に切り替える**。
> `.env.dev.tpl` に入れると、この E2E と無関係な通常のローカル起動まで既定のインストール元が
> ワーキングツリーから package-api に変わり、開発中のプラグインを検証できなくなる。
> ec-cube4-ecauth 側でも同じ理由で `.env.tpl` とは別の `.env.verify.tpl` に分離してある。

#### 構成上の決めごと（変更するとき用）

| 事項 | 決め |
|---|---|
| リバースプロキシ | Caddy 1 台で 443 に集約（`docker/e2e/Caddyfile`）。ポート付き URL だと rp_id / redirect_uri が本番と変わるため |
| ホスト側のポート | 443 は使わず `127.0.0.1:14443` で公開する（`E2E_HTTPS_PORT` で変更可）。CI の runner で 443 が使用中のことがあるため。URL はポート無しのまま、接続先だけを Playwright の `--host-resolver-rules` と curl の `--connect-to` で差し替える |
| 証明書 | Caddy の `local_certs`。ルート CA を EC-CUBE の信頼ストアへ注入する（`docker/e2e/eccube-entrypoint.sh`）。2 系は `CURLOPT_SSL_VERIFYPEER => true` なので検証を切らずに通す |
| ホスト名 | `up` の時点で採番。Caddy のサイトアドレスと docker network alias の両方に同じ名前が要るため、テスト実行時には決められない |
| discovery の宛先 | `api.ec-auth.io`（両プラグインの既定値）を network alias で Caddy に引き込む。`ECAUTH_CLIENT_RESOLVE_URL` では上書きしない — 顧客が通る既定のままの経路を検証したいため |
| `PlatformApi:BaseDomain` | この E2E だけ `ec-auth.io` に上書きする（`compose.e2e-eccube.yaml`）。Development の既定 `localhost:8081` だと `{tenant}.localhost` が 2 セグメントになり、`TenantMiddleware` がテナントを取り出せない |
| EC-CUBE 4 系のメール | EcAuth と同じ mailpit に送る（`MAILER_DSN`）。会員登録の確認メールのリンクを読むため。本体の既定は送信しない |
| EC-CUBE 本体のバージョン | プラグインリポジトリの `Dockerfile` の `FROM` が決める。compose 側にノブは置かない |

#### 再実行時の注意

申込はホストの占有を弾く（`organization_already_exists`。判定は Client の `allowed_rp_ids`
単位、上記「申込が作る Organization と組織コードの導出」参照）ため、**同じホストで二度申し込めない**。`up` は毎回新しい RUN_ID を振り、`down` は
ボリュームごと破棄する。`E2E_RUN_ID` を環境変数で固定すると同じホストで再実行してしまうので、
意図的に再現したいとき以外は設定しない。

### 確認メールの受信口（mailpit と E2E メールボックスの使い分け）

申込フローの E2E は確認メールの本文からトークンを取り出す必要がある（トークンは本文にしか
存在せず、DB には SHA-256 ハッシュしか残らない）。受信口は環境で変わる。

spec は受信口を直接触らず、`tests/helpers/mailbox.ts` の `Mailbox` 越しに読む。
実装の選択は `E2E_MAILBOX_KIND`（既定 `mailpit`）。

| 環境 | `E2E_MAILBOX_KIND` | 実装 |
|---|---|---|
| ローカル / CI | `mailpit`（既定） | `tests/helpers/mailpit.ts`（`MAILPIT_BASE_URL`、既定 `http://localhost:8025`） |
| production | `e2e-mailbox` | `tests/helpers/e2e-mailbox.ts`（`E2E_MAILBOX_BASE_URL` / `E2E_MAILBOX_API_TOKEN`） |

後始末が「ID の配列」ではなく `cleanup(宛先)` なのは、Worker 側が宛先単位でしか削除
できないため（1 メッセージ 1 行で保存し ID を返さない）。mailpit 実装は全 spec で
共有される単一インスタンスを壊さないよう、**自分が読んだ ID だけ**を覚えて消す。

デプロイ済み環境は SendGrid 送信なので mailpit が使えない。代わりに
`ecauth-infrastructure` が用意した受信口を使う（構成の詳細と設計上の制約は
[ecauth-infrastructure の CLAUDE.md](https://github.com/EcAuth/ecauth-infrastructure/blob/main/CLAUDE.md)
「E2E 用メールボックス」を参照）。

| 項目 | 値 |
|------|-----|
| ベース URL | `https://e2e-mail.ec-auth.io` |
| 宛先 | `e2e-{RUN_ID}@e2e.ec-auth.io` |
| 読み出しトークン | `op://EcAuth-production/ecauth-e2e-mailbox/api_token`（`Authorization: Bearer`） |
| API | `GET` / `DELETE /messages?to=<address>` |
| レスポンス | `{"messages":[{to, from, subject, text, html, received_at}, ...]}` |

呼び出し側の注意:

- 保存先は **D1**（以前は Workers KV）。KV は結果整合で、書き込みが読み出しに反映される
  まで数十秒かかるため既定タイムアウトを 180 秒にしていた。D1 は強整合なので待つ対象は
  SendGrid の配送だけになり、既定は **60 秒 / ポーリング 2 秒**（mailpit は 20 秒）。
  移行（EcAuth/ecauth-infrastructure#167）直後の production verify の実測で、
  申込 → 確認メール → Account トークン取得が **38.5 秒 → 12.3 秒**になった。
- メッセージは 1 時間で失効するため、後始末の `DELETE` は必須ではない。
- 本文のフィールド名が mailpit（`Text` / `HTML` / `Subject` / `ID`）と異なるが、
  `Mailbox` が `{subject, text, html}` に正規化するので spec 側は意識しなくてよい。

### 課金（Stripe）の実装と配線（EcAuthDocs#119）

支払い主体は Account、集計単位は Client、料金は `Services/Billing/PricingTable.cs` の段階従量
（B2B 〜5 無料 / 6〜 ¥100、B2C 〜50 無料 / 51〜1,000 ¥20 / 1,001〜5,000 ¥15 / 5,001〜 ¥10、**単価は税抜**）。
Stripe は Subscription / Meter ではなく **月次 Invoice 方式**（毎月 1 日に前月分を起票、2 日後に自動確定）。
見込み額（`GET /v1/account/billing`）と請求額は必ず `IBillingService.BuildEstimate` →
`IPricingPlanResolver` / `IPricingCalculator` を通す。帯の計算・割引の丸め・請求対象外の判定を他所に複製しない
（`IUsageReportService` の集計と同じ複製禁止ルール）。

**消費税は EcAuth では計算しない**。見込み額も請求額（InvoiceItem）も税抜で、消費税は月次 Invoice に Stripe の
**TaxRate**（10%、`inclusive=false`）を付けて Stripe に計算させる。国税庁の適格請求書の端数処理（1 請求書・1 税率につき
1 回。インボイス Q&A 問 57）を満たすため、Stripe の請求書設定の端数処理は**請求書レベル**にしておく（既定の明細ごとの
丸めは不可）。丸め方向は Stripe の仕様で四捨五入。登録番号 T2140001114345（スキルニル株式会社）はアカウントの tax ID
（`jp_trn`）として請求書 PDF に出す。顧客側の Customer には `jp_trn` を付けない（Stripe Tax では課税判定に使われる tax ID のため。国内取引での挙動は未検証）。
**Stripe Tax は使わない**（手数料がかかるため）。海外の顧客に売るときに Stripe Tax（`automatic_tax`）へ切り替える。
EcAuth 側は税抜の金額を渡すだけなので、切り替えは Invoice の作り方の差で済む。見込み額（`GET /v1/account/billing`）の
`subtotal_jpy` / `discount_jpy` / `total_jpy` はすべて税抜で、マイページは「別途消費税」と添えて見せる。

**請求対象外の判定順**（`exempt_reason`）: `account_exempt`（`account_billing_plan.billing_exempt`）→
`organization_not_billable`（サンドボックス / 内部 / 対象月前に削除）→ `client_exempt`（`client.billing_exempt`）→
`first_month`（`client.created_at` が対象月の中 = 初月無料）。対象外でも料金表どおりの `list_price_jpy` は見せ、
`amount_jpy` だけ 0 にする。割引（率または定額、定額は税抜、併用不可）は Account の請求対象合計（税抜）に 1 回だけ掛け、
Invoice では負の 1 行になる。Account / Client 別の設定は運用 CLI（ConsoleApp `billing-plan`）で行い、管理 UI は無い。
**不正な設定は黙って既定値に落とさず例外にする**（見込み額も請求も止まる）。範囲外の割引を「割引なし」、単価を書き間違えた帯を
「無料」として扱うと、過大 / 過少請求になるため。独自料金表の JSON は `up_to` / `unit_price_jpy` とも必須（最後の帯も
`"up_to": null` を明示）で、未知のプロパティも拒否する。割引率 0〜100・定額 0 以上・併用不可、有効期間の
`valid_from < valid_until` は、アプリ側（`PricingPlan.ValidateDiscount` / `PricingPlanResolver.ToPlan`）と DB の CHECK 制約の
両方で縛る（逆転した期間は「どの月にも効かない」行になり、合意した条件が黙って消えるため）。

**Stripe との境界は `IStripeGateway` だけ**。実装は 2 つ:

| `Billing__Provider` | 実装 | 用途 |
|---|---|---|
| `Stripe`（既定） | `StripeGateway`（Stripe.net、テナント別 `StripeClient`） | 本番。accounts = live、stg-accounts = test |
| `Fake` | `FakeStripeGateway`（メモリ、Checkout 作成で即カード登録扱い、Webhook は署名検証なし） | ローカル / CI E2E。**Production 環境では起動時に拒否** |

HTTP をモックする前例が無いため、ユニットテストも `IStripeGateway`（Fake または Moq）で切る。
本物の Stripe を叩くテストは書かない（Stripe CLI の `stripe listen --forward-to https://localhost:8081/v1/billing/stripe/webhook`
で手動確認する。`Stripe-Signature` の検証には `Stripe__WebhookSecret__accounts` に CLI が表示する `whsec_*` を渡す）。

**設定キーと配線先**（[環境変数の配線ルール](#環境変数の配線ルール)に従う。すべてリクエスト時消費なので
デプロイ CI（`staging.yml` / `production.yml`）には入れない。`playwright.yml` はアプリを起動する E2E 実行環境なので
`compose.yaml` と同じ扱いで、Fake provider の有効化はそこに書く）:

| キー | 種別 | 既定 | 配線先 |
|---|---|---|---|
| `Billing__Enabled` / `Billing__EnforcementEnabled` / `Billing__InvoicingEnabled` | 機能フラグ | すべて false | 有効化するときだけ production `app_settings`。ローカル / CI は `Enabled=true` |
| `Billing__Provider` | 非秘密 | `Stripe` | ローカル / CI のみ `Fake`（compose.yaml / `.env.dev.tpl` / playwright.yml）。本番は書かない。`Stripe` / `Fake` 以外は起動時に例外（書き間違いを黙って Stripe 扱いにしない） |
| `Billing__FinalizeAfterDays` | チューニング定数 | 2 | 配線しない（コード既定値） |
| `Billing__InvoicingStartMonth` | 非秘密 | なし（`InvoicingEnabled=true` で未設定・不正なら起票せずエラー） | production `app_settings`（初回は `2026-11`）。ローカル / CI には入れない |
| `Billing__ReturnBaseUrl__{accounts,stg_accounts}` | 非秘密・テナント別・https 必須 | なし（未設定は例外） | `.env.dev.tpl` + production `main.tf`（`MagicLink__BaseUrl__*` と同じ） |
| `Stripe__SecretKey__{accounts,stg_accounts}` / `Stripe__WebhookSecret__{accounts,stg_accounts}` | **秘密**・テナント別 | なし | production `main.tf` の Key Vault 参照のみ（1Password `ecauth-prod-stripe` が一次情報）。staging には配線しない（accounts 系機能は本番のみ） |
| `Stripe__TaxRateId__{accounts,stg_accounts}` | 非秘密・テナント別（`txr_*`） | なし（起票時に未設定なら例外） | production `main.tf`。ecauth-infrastructure の `stripe_tax_rate`（live / test）の ID をそのまま配線する（手でコピーしない） |

テナント名の正規化は他のテナント別キーと同じ（`stg-accounts` → `stg_accounts`、`[^A-Za-z0-9_]` → `_`）。
Webhook はテナントごとに 1 エンドポイント（Host で live / test を分け、署名シークレットもテナント別）。
Account の解決は `Organization.TenantName` も条件にして、live の Customer が test 側の受け口に来ても更新しない。

**Webhook の冪等化**は `stripe_webhook_event` の主キー（Stripe のイベント ID）と `processed_at`。受信時に行を入れ、
処理が終わったら `processed_at` を立てる。再送は `processed_at != null` の行だけ無視し、処理中に失敗した
（500 を返した）イベントは行が未完了のまま残るので Stripe の再送で再処理される（行は監査のため消さない）。
初回 INSERT の競合（主キー違反、`DatabaseResilience.IsUniqueConstraintViolation`）では自分の行を捨てて存在確認からやり直し、
相手の行が未完了ならこちらも処理してから応答する。**処理が終わる前に 200 を返さない**（相手が失敗したとき、Stripe は
先に届いた 200 で「配信済み」とみなして再送を止め、行が未完了のまま残るため）。InMemory は一意制約を強制せず、
主キー違反の判定は SQL Server の例外だけを見るので、再送の経路は E2E `account_billing.spec.ts`（本番と同じ SQL Server）でも通す。
保証するのは「完了済みのイベントを再処理しない」ことまでで、**未完了の間に同じイベントが並行して届くと本処理は二重に走りうる**。
イベント単位のロックは置かない（処理中に落ちたときの解除が要るうえ、別イベント同士の順序逆転は防げない）。
代わりに Webhook の本処理は **Stripe の現在の状態を読み直して DB に写す冪等な処理に限る**（イベント本文の差分を当てない）。
読み直すだけでは、別イベント同士（カード追加と削除など）が並行したときに古い読み取りが新しい結果を上書きしうるので、
**書き込みは「Stripe を読み始めた時刻」で条件付きにする**（`account.payment_method_checked_ticks` より新しい読み取りの
ときだけ `ExecuteUpdate` で書く。変更が無くても時刻は書く）。最後に書かれるのは最も遅く読み始めた同期の結果になる。
PR-2 の `invoice.*` も同じ規約に従う。条件付き `ExecuteUpdate` は InMemory で動かないので、`BillingServiceTests` は
SQLite（`RetryingSqliteContext`、並行リクエストの再現は `CreateSiblingContext`）で回す。

**Customer の削除**（ダッシュボード / API）は `customer.deleted`、または同期時に Stripe が削除済み / `resource_missing` を
返したときに検出し、`stripe_customer_id` と `payment_method_registered_at` を外す。Webhook を取りこぼしても回復できるよう、
Checkout と Portal は保存済みの Customer を使う前に必ず 1 回同期する（削除済みなら Checkout は作り直し、Portal は `no_customer`）。作り直しで削除済みの Customer が
返らないよう、Customer 作成の冪等キーは `customer:{tenant}:{subject}:{account.updated_at の ticks}`（Stripe の冪等キーは
24 時間有効）。キーが食い違う並行 Checkout で Customer が 2 つできても、紐付けは「まだ無いときだけ」書く条件付き更新なので
先に書いた方が残り、負けた側もその Customer で Checkout を作る（使われない空の Customer が Stripe に残るだけ）。
`payment_method.detached` は `data.object.customer` が null になるため、`StripeGateway.ToEnvelope` が
`data.previous_attributes.customer` から元の Customer を取る。

**見込み額の Organization 解決**は `account_organization` から削除済みも含めて引く（`IAccountService.GetManagedOrganizationsAsync`
はトークンの `managed_orgs` 用に現在削除済みを除くので使わない）。請求対象かどうかは `UsageReportService.IsBillable` の
「対象月に有効だったか」に一本化し、月の途中で解約したサイトの当月 MAU を落とさない。

**Portal の 409**: Customer 未作成は `no_customer`、Customer はあるがカードが無い（Checkout をキャンセルすると Customer だけ残る）は
`no_payment_method`。後者は判定前に Stripe と 1 回同期する（登録直後で Webhook 未着の場合を 409 にしない）。

**月次請求（PR-2）**は `MonthlyInvoicingService` + `MonthlyInvoicingHostedService`。

- **起動**: cron ではなく 1 時間ごとに起きて `RunIfDueAsync` を呼ぶ。当月 1 日の JST 03:00 を過ぎ、前月が
  `InvoicingStartMonth` 以降で、`billing_invoice_run` の前月の行が未完了なら起票する。自動で追うのは前月だけ
  （古い月の取りこぼしは ConsoleApp で起票する）。確定とカードへの請求は `automatically_finalizes_at`
  （起票 + `FinalizeAfterDays`）に Stripe が行い、EcAuth は起票しかしない。
- **請求先と金額**: `account_organization.role = owner` の Account に、見込み額と同じ `GetEstimateAsync` の結果を請求する
  （見込み額も owner の Organization だけを数える）。見込み額の集計は Account のクエリフィルター（テナント）を前提に
  しているため、ジョブは Account の受付テナントへ `ITenantService` を切り替えてから呼ぶ。**`IgnoreQueryFilters()` は
  サブクエリに付けてもクエリ全体に効く**ので、テナントで絞るクエリに埋め込まない（別テナントの Account を拾った）。
- **起票しない Account も記録する**: Account 全体の除外 → `skipped_exempt`、0 円 → `skipped_zero`、請求額はあるが
  支払い方法が未登録 → `skipped_no_payment_method`（請求書は作らず金額だけ残す。上限強制・告知の前にいきなり
  請求書を送らないため）。判定は DB の `payment_method_registered_at` だけを見る（Stripe は呼ばない）。
- **二重起票の防止**: Stripe を呼ぶ前に `billing_invoice` を `pending` で INSERT し（`UNIQUE(year_month, account_subject)`）、
  金額と内訳（`billing_invoice_line`）をその時点で固定する。Invoice の ID と各 InvoiceItem の ID は作るたびに行へ書き、
  落ちたら次の実行が続きから再開する。冪等キーは `ecauth-billing-invoice-{id}` / `ecauth-billing-invoice-line-{id}`
  （同じキーで違うパラメータを送ると Stripe はエラーにするので、再開は固定した値で送る）。**冪等キーは 24 時間で失効する**
  ので、再開（既に `pending` の行がある）では冪等キーに頼らず Stripe と突き合わせる: ID を保存できなかった Invoice は
  Customer の Invoice 一覧から metadata `ecauth_billing_invoice_id` で、明細は Invoice の InvoiceItem 一覧から
  `ecauth_billing_invoice_line_id` で見つけて ID を埋める（一覧 API は強整合。検索 API は結果整合なので使わない）。
  Invoice が既に下書きでない（予約まで済んで確定・請求された後に落ちた、ダッシュボードで削除された）ならその状態を記録して終える。
- **Invoice の作り方**: `charge_automatically` / `pending_invoice_items_behavior=exclude` / `default_tax_rates=[Stripe:TaxRateId:{tenant}]`。
  明細は税抜で、0 円の行は送らない。割引は負の行。Customer の `preferred_locales` が空なら `ja` にする（請求書 PDF の言語）。
  **作成時は `auto_advance=false`** にし、全明細を積んだ後に `auto_advance=true` + `automatically_finalizes_at` を予約する
  （作成時に予約すると、明細の追加が予定時刻まで失敗し続けたとき欠けた請求書が確定して請求され、確定後は明細を足せない）。
  再開が予定時刻を過ぎていたら 1 時間後に先送りする。
- **実行の完了**: `billing_invoice_run.completed_at` は、この実行の失敗が 0 件で、かつその月に `pending` の行が残っていない
  ときだけ立てる（別インスタンスが確保したまま落ちた行を、以後の確認が再開できるように）。
- **取り消し**: `CancelAsync` が確定前の下書きは削除（`deleted`）、確定後で未払いは void。行は消さないので、同じ月を
  同じ Account に起票し直す経路は無い（必要なら Stripe のダッシュボードで作る）。
- **Webhook**: `invoice.finalized` / `paid` / `payment_failed` / `voided` / `marked_uncollectible`（`BillingService.InvoiceEvents`）で
  Invoice を読み直し、`status` と Stripe が計算した `tax_jpy` / `stripe_total_jpy` / `amount_paid_jpy` を写す。
  `stripe_checked_ticks` による条件付き書き込みは支払い方法の同期と同じ規約。`pending` の行（起票中）は書かない。
- **必要な Stripe の権限**: アプリ用の制限付きキーに Invoices / Invoice items の書き込み（Customers の書き込みは PR-1 から）。

**マイページ側のレース**: Checkout から戻った直後は Webhook より先に描画されるため、フロントは
`?billing=setup_complete` で戻ったら `GET /v1/account/billing?refresh=1` を呼ぶ（Stripe に既定の支払い方法を
問い合わせて `account.payment_method_registered_at` を同期する）。上限強制（PR-3）はこの列だけを見る
（ホットパスから Stripe API を呼ばない）。

### ecauth-website の PR プレビュー（EcAuthDocs#159）

ecauth-website の PR は stg 専用の Cloudflare Pages プロジェクト `ecauth-website-stg` にデプロイされ、
`https://<hash|branch>.ecauth-website-stg.pages.dev` から stg-accounts の実 API を叩く。オリジンが PR ごとに
変わるため、stg-accounts だけパターンで許可する（accounts = live には効かせない）。

| 経路 | 仕組み |
|---|---|
| CORS（`SignupApiCors`） | `PreviewOriginCorsPolicyProvider` がテナントのパターンに一致する Origin を足す。テナントを見るため `app.UseCors()` は `TenantMiddleware` の後 |
| 確認 URL / マジックリンク / 課金の戻り先 | Origin がパターンに一致すればそのオリジン、しなければ従来の固定値（`IPreviewOriginResolver.ResolveRequestOrigin`） |
| パスキーページの戻り先（`/passkey/*`） | フロントがクエリ `frontend_origin` に自身のオリジンを載せ、パターンに一致したときだけ使う |
| 管理コンソール Client の `redirect_uri` | **パターン許可しない**（完全一致のまま）。PR のワークフローが `PUT` / `DELETE /v1/preview/redirect-uris?uri=` でブランチエイリアスの `/auth/callback` を登録・削除する |

- パターンは `https://*.<suffix>` だけ受け付け、`*` は DNS ラベル 1 つに一致する。suffix は 3 ラベル以上を必須にし
  （`*.pages.dev` で他人の Pages プロジェクトまで許してしまう誤設定を拒否）、不正なパターンは警告して無視する。
- 登録 API の認証は Basic。資格情報は設定値で、**DB の Client としては作らない**。管理コンソール Client は
  「テナントの Organization にある `SubjectType.Account` の Client」で引かれており（`MagicLinkService.ResolveAccountClientAsync`）、
  同じ Organization に Client を足すとどちらが返るか不定になるため。受け付ける URI はパターンに一致する
  `{origin}/auth/callback` だけなので、Seeder が入れる固定の `redirect_uri` はこの API からは消せない。

| キー | 種別 | 配線先 |
|---|---|---|
| `PreviewOrigins__stg_accounts__0`（= `https://*.ecauth-website-stg.pages.dev`） | 非秘密・テナント別 | production `main.tf` のみ（リクエスト時消費。CI / `.env.dev.tpl` には入れない） |
| `PreviewRedirectApi__ClientId__stg_accounts` / `PreviewRedirectApi__ClientSecret__stg_accounts` | **秘密**・テナント別 | production `main.tf` の Key Vault 参照のみ。ecauth-website のワークフローは 1Password から読む |

どれも未設定なら従来どおり（CORS・URL は固定値のみ、登録 API は 404）。Pages プロジェクトを削除するときは
パターンも同時に外す（Pages のプロジェクト名はグローバルに一意で、削除後に第三者が同名を取得できるため）。

### 本番デプロイ後の申込スモーク

`production.yml` の `verify` ジョブは、シード済み Client を使う
`b2b_passkey_authentication.spec.ts` に加えて `signup_client_b2b_login.spec.ts` を
**実本番に対して**回す。CI（`main.yml`）が守るのはコードの整合性だけで、
「デプロイ済み環境の設定が実際の認証フローと噛み合っているか」は別物のため。

| 項目 | 決め |
|---|---|
| 申込先テナント | `stg-accounts`。本物の顧客が入る `accounts` は汚さない |
| `client_secret` | **必要**。`STG_ACCOUNTS_CLIENT_PUBLIC` が設定されていないので stg-accounts の管理コンソール Client は confidential。無いと「client_secretが正しくありません。」で落ちる |
| テナント解決 | Host ヘッダの差し替えではなく実ホスト名（`E2E_TENANT_BASE_DOMAIN=ec-auth.io`）。Cloudflare 配下では SNI と Host の不一致を避ける必要があり、オリジンへの直アクセスも許可 IP で塞がれている（`environments/production/main.tf` の `cloudflare_ip_restrictions`） |
| 疑似サイトのオリジン | `context.route` で stub。`.test` は公開解決されないため実体を持たせない |
| EC-CUBE 実物版 | 入れない。イメージビルドで 10 分前後かかり、本番 DB に残る Organization も run あたり 2 倍になる。プラグインの実コードは CI 側で担保する |

**staging には入れられない。** `AccountsOrganizationSeeder` は `ACCOUNTS_*` /
`STG_ACCOUNTS_*` が未設定の環境では Organization を投入せず（Account 機能は本番のみ）、
`environments/staging/main.tf` の `app_settings` にこれらは存在しない。
つまり staging には申込 API 自体が無い。

#### 残留データ

このスモークは本番 DB に Organization / Client / B2BUser / パスキーを **1 run あたり 1 組**
残す。クリーンアップコマンドは [EcAuth#487](https://github.com/EcAuth/EcAuth/issues/487) で未着手。
それまでは run ごとの識別子（`e2e-{timestamp}-{rand}-test`）を手掛かりに手で消す。
識別子は Playwright 出力の先頭 `[signup-smoke]` 行と、`verify` ジョブの Step Summary に出る。

#### インフラ変更後の再検証

`ecauth-infrastructure` の apply はアプリを再デプロイしないため、`app_settings` や DNS を
変えても EcAuth 側では誰も検証しない。この空白を埋めるため、`terraform.yml` の
`verify-staging` / `verify-production` ジョブが apply 成功後に
`gh workflow run <staging|production>.yml -f action=verify-only -f dry_run=false` を撃つ。
`verify-only` は migrate / build / deploy を skip して `verify` だけを回す入口。
`production.yml` の `dry_run` は既定 `true` なので、明示的に `false` を渡さないと verify も skip される。

### SQL 接続断への耐性（`EnableRetryOnFailure` とユーザー開始トランザクション）

`Program.cs` の `UseSqlServer` は `EnableRetryOnFailure`（3 回 / 最大 5 秒）と
`CommandTimeout(30)` を設定している（EcAuth#536）。設定値と根拠は `Data/DatabaseResilience.cs`。

- **`BeginTransactionAsync` を新設するときは `_context.ExecuteInRetryableUnitAsync(...)` で包む。**
  再試行戦略が有効な DbContext では、包まれていないユーザー開始トランザクション内で最初の
  操作を実行した時点で `InvalidOperationException`（user-initiated transactions 非対応）になる。
  InMemory プロバイダーではこの例外が再現されないため、ユニットテストが通っていても本番で落ちる。
  `IdentityProvider.Test/Data/DatabaseResilienceTests.cs` に同種のテスト（SQLite + 再試行戦略）を
  足して CI で守ること。
- **デリゲートは丸ごと再実行される。** `ExecuteInRetryableUnitAsync` は各試行の先頭で
  `ChangeTracker.Clear()` するので、外で読んだエンティティを中で更新するなら `Attach` し直す
  （`SignupService.ConfirmAsync` の `signupRequest`）。参照だけなら不要。
- **タイムアウト（`SqlException -2` / `Win32Exception 258`）は再試行されない。** EF Core の
  `SqlServerTransientExceptionDetector` が意図的に除外している（操作が完了していても投げられうるため）。
  再試行が効くのは接続断系（10054 / 10053 / 233 / 40613 等）で、死んだ接続でのブロック時間は
  `CommandTimeout` の短縮が担う。
- **`CommandTimeout` を延ばしたい処理は `SetCommandTimeout` で個別に延ばす**（起動時の `MigrateAsync` が
  該当）。staging / production のマイグレーションは `dotnet ef migrations script` の SQL を
  `azure/sql-action` で流すため、`Program.cs` の値には依存しない。
- **`catch (DbUpdateException)` は `DatabaseResilience.IsUniqueConstraintViolation` で絞る。** 一過性の
  接続断も `SaveChangesAsync` では `DbUpdateException` に包まれて届くため、無条件に握って 409 に変換すると
  デリゲートが正常終了扱いになり再試行されない。
- **`CommitAsync` が例外を投げた後に `RollbackAsync` を呼ばない**（`catch { Rollback; throw; }` を書かない）。
  DB 上はコミット済みなので「This SqlTransaction has completed」で元の例外が覆い隠され、再試行されない。
  未コミットのロールバックは `await using` の Dispose に任せる。
- **コミット中の接続断は「成功したが応答が失われた」状態で再試行される**（EF docs の idempotency issue）。
  やり直しは二重 INSERT にならず（ユニーク制約 / 代替キーで `DbUpdateException`）、404 / 409 /
  上限超過になる。応答と共に失われる値がある経路（申込確認の登録トークンは DB にハッシュしか残らない）や
  やり直しがエラーになる経路は、`ExecuteInRetryableUnitAsync` の `isRetry` で「前回の試行がコミット済みか」を
  実状態から判定し、成功として返す（`ConfirmAsync` は `subject` を試行間で固定して Account の有無、
  `CreateOrganization` は管理下の同一組織コード、`DeleteOrganization` は owner 行の `deleted_at`）。
  `IdentityProvider.Test/Data/DatabaseResilienceTests.cs` の `FailAfterCommitOnceInterceptor` で再現できる。
  ユニーク制約の無い IDENTITY テーブルにリクエスト経路から単発 INSERT する処理を足すときは、
  二重 INSERT が黙って通らないか確認する（2026-09 時点で該当なし）。

### マイグレーション設計ルール

- `migrationBuilder.Sql()` でカラムを参照する UPDATE/INSERT 文を書く場合、`EXEC()` 動的 SQL でラップすること
  - CI/CD の `dotnet ef migrations script --idempotent` で生成されるスクリプトは全マイグレーションが 1 バッチにまとめられる
  - SQL Server はバッチ全体をコンパイル時に検証するため、同一マイグレーション内で追加したカラムを参照する DML はコンパイルエラーになる
  - `EXEC()` でラップすることで名前解決を実行時まで遅延させる
- 破壊的変更（カラム削除・リネーム）を伴うマイグレーションのデータ移行 SQL には `IF EXISTS` でカラム存在チェックを追加すること
  - これにより、関連するカラムを削除する後続のマイグレーションが既に適用されている環境でも、冪等スクリプトがエラーなく実行できるようになります。
- カラム存在チェックには `INFORMATION_SCHEMA.COLUMNS` ではなく `sys.columns` + `OBJECT_ID(N'dbo.table_name')` を使用し、DML でもスキーマ修飾（`dbo.`）を明示すること
- 制約の一意性は実 SQL Server でしか検証できない。**InMemory プロバイダーは一意インデックスを強制しない**ため、ユニット
  テストが通っても実 DB で落ちることがある（EcAuth#521 で実際に見逃していた）

### マイグレーションのデプロイ順序

`production.yml` / `staging.yml` のジョブ順は `migrate` → `deploy` → `verify`。この順序は**追加のみの
マイグレーションでは正しく、値の変換や削除では危険**。マイグレーションを書いた時点で種別を判定し、
PR 説明に明記すること。

#### 前提: staging はマージした時点で自動的に migrate される

`staging.yml` は `main` への push で起動し、push には `inputs` が無いため
`inputs.action || 'migrate-and-deploy'`（33 行目）でフォールバックし、
`(inputs.dry_run || false) != true`（139 行目）が真になって**実際に DB を更新する**。

つまり **staging では「マージ前に手動で deploy-only を挟む」ことができない**。`production.yml` は
`workflow_dispatch` のみでフォールバックも無いため手動制御できるが、staging は違う。

| | `dry_run` 既定 | トリガー | 手動で順序を制御できるか |
|---|---|---|---|
| `staging.yml` | `false` | `main` への push で自動 + `workflow_dispatch` | **できない**（マージ時点で migrate される） |
| `production.yml` | `true` | `workflow_dispatch` のみ | できる（`dry_run=false` の明示が要る） |

したがって順序の担保は**ワークフローの叩き方ではなくリリースの切り方で行う**。

#### 判定表

| 種別 | 安全な手順 | 理由 |
|------|-----------|------|
| **追加のみ**（テーブル / カラム / 索引の追加、制約の緩和） | 1 リリースのまま `migrate-and-deploy` | 旧コードは新構造を知らないので無害。新コードは新構造を必要とするので先に作る必要がある |
| **値の変換**（ハッシュ化・形式変更・既存カラムの書き換え） | **リリースを 3 段に分割**（compat → **transform** → cleanup）。各リリースは `migrate-and-deploy` | 旧コードが変換後 DB に旧形式を書き込む窓を塞ぐ。変換は旧形式対応の除去より**前**に置く |
| **削除・リネーム**（カラム / テーブル削除、リネーム） | **リリースを 3 段に分割**（expand → transition → **contract**）。各リリースは `migrate-and-deploy` | 旧コードが存在しない列を参照して落ちる。フォールバック実装も旧構造を参照するため除去リリースが要る |
| **制約強化**（UNIQUE 追加） | **リリースを 2 段に分割**（compat → **enforce**）。重複解消と制約追加は enforce の同一マイグレーションに入れる（後述） | 旧コードが違反データを書き得る。既存データの重複は順序では解決しない |

> ⚠️ **既存データを新構造へ移送する backfill を伴うなら「追加のみ」ではない。** 構造を作るだけ
> （既存データを動かさない、または新コードがそれを正として読まない）なら 1 リリースで安全だが、
> **新コードが新構造を正として読む**なら話が変わる。`staging.yml` は migrate → deploy 順なので、
> backfill 完了から新コードのロールアウト完了までに旧インスタンスが旧構造へ作った行は新構造に
> 載らない。この場合は二重書きと追いつき backfill が要る = 下の**削除・リネームの 3 段の入り口
> （expand）** として扱う。EcAuth#521（`b2b_user_identity` の新設）がこれに当たる。

#### リリースの分割

互換コードの merge とマイグレーションの merge を分ける。**同じ PR に入れない。**
どちらも 3 段になるが、**データを壊しうるマイグレーション（旧構造の削除 / 値の変換）を置く段が
種別で違う**ので取り違えないこと。前段のマイグレーション（新構造の追加・backfill）は
どちらの種別でも先行する。

##### 削除・リネームの場合（旧構造の削除が最後）

| リリース | コード | マイグレーション | migrate 実行時に動いているコード |
|---------|-------|----------------|------------------------------|
| 1（expand） | 新構造へ**二重書き** + 読みは新旧両対応 | 新構造の追加 + backfill | 旧コード。追加のみなので無害 |
| 2（transition） | 旧構造への参照を**完全に除去**（EF マッピングを含む） | **追いつき backfill**（冪等） | リリース 1 の互換コード。二重書きしている |
| 3（contract） | 変更なし | 旧構造の削除 | リリース 2 のコード。旧構造を一切参照しない |

**リリース 1 の backfill だけでは足りない。** `staging.yml` は migrate → deploy 順なので、
リリース 1 の backfill が終わった時点ではまだ旧コードが動いている。**backfill 完了から二重書き
コードのロールアウト完了までに旧インスタンスが作った行は、旧構造にしか存在しない**。この行は
リリース 2 で旧構造の参照を外すと解決できなくなり、リリース 3 で復旧元まで消える。

そのためリリース 2 のマイグレーションに**冪等な追いつき backfill**を置く。リリース 2 の migrate が
走る時点で動いているのはリリース 1 の二重書きコードなので、これで取りこぼしが閉じる。
`NOT EXISTS` ガードを付けてリリース 1 の backfill と同じ SQL を再実行すればよい。

読み取り時の遅延移行（フォールバックで解決したついでに新構造へ書く）を実装していても、
**それはその後ログインしたユーザーしか救済しない**ので追いつき backfill の代わりにはならない。
EcAuth#521 は `B2BPasskeyService` にこの遅延移行を持つが、それとは別に追いつきが要る。

**リリース 2 を省略できない。** リリース 1 のコードは旧構造を読むフォールバックを持つため、
そのまま旧構造を落とすと落ちる。EF Core はマップ済みプロパティを**あらゆるクエリの SELECT に
含める**ので、`B2BUser.ExternalId` のようなプロパティが残ったまま列を落とすと、フォールバック
経路だけでなくそのエンティティの全読み取りが失敗する（＝ B2B 機能の全面停止）。

EcAuthDocs#110 が実際にこの形。EcAuth#521 がリリース 1、`GetUnclaimedByExternalIdAsync` と
`B2BUser.ExternalId` の除去がリリース 2、`b2b_user.external_id` の削除がリリース 3。

##### 値の変換の場合（値を変換するマイグレーションが中間）

同一カラムの形式を変える場合（平文 → ハッシュ等）は、**変換を旧形式対応の除去より前に置く**。

| リリース | コード | マイグレーション | migrate 実行時に動いているコード |
|---------|-------|----------------|------------------------------|
| 1（compat） | 新旧両形式を読め、**新形式で書く** | 無し | 旧コード。migrate は no-op |
| 2（transform） | 変更なし | 既存値の変換 | リリース 1 の互換コード。両形式を読める |
| 3（cleanup） | 旧形式の読み取りを除去 | 無し | リリース 2 と同じコード。変換は完了済み |

**順序を削除・リネームと同じにしてはいけない。** 旧形式の読み取りを変換より先に外すと、
未変換の既存行が残っている間ずっと解決に失敗する（認証が通らない）。

**変換は旧形式の行だけを対象にすること。** リリース 1 が既に新形式で書いているため、リリース 2 の
時点で同一カラムには**新旧が混在している**。ここで全行を無条件に変換すると、リリース 1 が書いた
行を二重に変換して**復元不能に壊す**（ハッシュのハッシュ等）。変換 SQL は旧形式だけを識別する
述語（長さ・形式マーカー・`TRY_CONVERT` 等）を持つか、**冪等**（新形式に適用しても値が変わらない）
でなければならない。EcAuth#521 では二重ハッシュを実際に踏んで修正している。

**同一カラムの in-place 変換では二重書きができない。** 1 つのカラムに 2 形式は持てないため、
リリース 1 のロールアウト中に新インスタンスが新形式で書いた行を旧インスタンスが読めない窓が
原理的に残る。この窓が許容できない場合は、**新カラムを追加して削除・リネームのパターンに
落とし込む**（新カラムへ二重書き → backfill → 参照切替 → 旧カラム削除）。

> ⚠️ **リリース N の deploy とロールアウト確認が完了するまでリリース N+1 をマージしない。**
> `staging.yml` には run 間の `concurrency` が無く、`deploy` の `needs` は `[build, migrate]`
> （自分の run 内のみ）なので、2 つの PR を続けてマージすると**リリース N の deploy 完了前に
> リリース N+1 の migrate が始まりうる**。分割しただけでは安全にならない。

**追加と削除を同じリリースに混在させないこと。** 混在するとどちらの順序を選んでも安全にならない。

- deploy 先行 → 新コードが必要とする追加分がまだ存在せず `Invalid object name` で落ちる
- `migrate-and-deploy` → 削除分が旧インスタンスを壊す

**未適用マイグレーションを溜めないこと。** `migrate` は未適用分を**全部**適用するため、溜めると種別が
混ざり分割が無意味になる。staging は main へのマージごとに自動適用されるので通常は溜まらないが、
production は手動 dispatch なので溜まりうる。

> ⚠️ **「常に deploy 先行」にしてはいけない。** 追加のみを deploy 先行にすると逆向きに壊れる。
> EcAuth#521（`b2b_user_identity` の新設）を `deploy-only` 先行でやっていたら、新コードが
> `Invalid object name 'b2b_user_identity'` で落ち、B2B パスキー登録と申込が全滅していた。

#### production 限定の追加ガード（任意）

分割したうえで、production ではさらに 2 回に分けて dispatch できる。データを触る前に
ロールアウトを目視確認したい場合に使う。**staging では上記のとおり成立しない。**

> ⚠️ **適用してよいのは「デプロイするコードが現行スキーマのままでも動くリリース」だけ。**
> `deploy-only` は `migrate` ジョブを skip して現在の HEAD をそのまま publish する
> （`production.yml` 31 行目）。**expand リリースには使えない**。expand のコードは新構造へ
> 二重書きするため、それを作る migration より先に公開すると `Invalid object name` で
> 即座に失敗する。**transition にも使えない**。transition は追いつき backfill を持つため、
> `deploy-only` にすると backfill より先に旧構造の参照を除去したコードが動き、expand の窓で
> できた未移送の行を取得できなくなる。対象は **contract / cleanup、および値の変換の
> compat・transform リリース**（いずれもデプロイするコードが現行スキーマのままで動く）。

```text
1) workflow_dispatch: action=deploy-only,  dry_run=false
2) ロールアウト完了を確認
3) workflow_dispatch: action=migrate-only, dry_run=false
```

**ロールアウト完了確認を省略しないこと。** `deploy` ジョブの health check は `/healthz` が 200 を
返すまで待つが、これは新コードが応答することを示すだけで、旧インスタンスが残っていないことの
証明にはならない。

#### UNIQUE を追加するときは順序だけでは足りない

既存データに重複があると `CREATE UNIQUE INDEX` 自体が失敗し、マイグレーションがそこで止まる。
デプロイ順序とは独立に、事前に実 SQL Server で重複を検査して解消しておくこと。

```sql
SELECT col_a, col_b, COUNT(*) AS dup
FROM dbo.some_table
GROUP BY col_a, col_b
HAVING COUNT(*) > 1;
```

EcAuth#521 では、`b2b_user` の `(organization_id, external_id)` を UNIQUE へ戻す `Down` が
まさにこれで失敗することを実測している（`duplicate key value is (2, DUP-HASH)`）。この Down は
非一意で再作成する形に変更した。

**重複解消だけを先に流してはいけない。** 旧コードが重複を書き続けている限り、解消しても
制約追加までの間に再び作られてマイグレーションが落ちる。逆に互換コードのロールアウト前に
制約を張ると、旧インスタンスの通常リクエストが一意制約違反で失敗する。順序は 2 段。

| リリース | コード | マイグレーション | migrate 実行時に動いているコード |
|---------|-------|----------------|------------------------------|
| 1（compat） | 重複を**作らない**（衝突を検出して弾く / 既存行を再利用する） | 無し | 旧コード。migrate は no-op |
| 2（enforce） | 変更なし | **重複解消 + UNIQUE 追加**（同一マイグレーション） | リリース 1 のコード。新たな重複を作らない |

重複解消と制約追加を別マイグレーションに分けない。分けると、その間に流れるリクエストが
リリース 1 のコード経由であっても、解消済みの重複を作り直す余地を残すことになる。
なお解消 SQL は DML なので `EXEC()` でラップする（「マイグレーション設計ルール」参照）。

#### その他

**expand では二重書きが必須。** リリース 1 のロールアウト中は新旧インスタンスが混在するため、
新インスタンスが新形式でしか書かないと、その書き込みを旧インスタンスが読めずロールアウト中だけ
失敗する。EcAuth#521 の `B2BUserService.CreateAsync` が `b2b_user.external_id` と
`b2b_user_identity` の両方へ書いているのはこのため。二重書きの除去はリリース 2 で行う。

**二重書きは同一トランザクションで行う。** 新旧 2 か所への書き込みが別々にコミットされると、
後段が失敗したときに片方だけが残る。**片側だけ残った状態は、旧構造を読む旧インスタンスが同居する
ロールアウト中に実害になる**（新コードは新しい値で解決するが、旧インスタンスは旧値のまま）。
EcAuth#521 の `B2BPasskeyService.SyncExternalIdIfChangedAsync` は `EnsureIdentityAsync`（identity）と
`UpdateAsync`（旧カラム）がそれぞれ `SaveChangesAsync` していたため、`BeginTransactionAsync` で
包んで両方をまとめてコミットするようにした。なお**この原子性は InMemory プロバイダーでは検証
できない**（トランザクションが no-op になる）。一意制約と同じく実 SQL Server でしか確認できない。

**二重書きが生きている間は解決の一意性に注意する。** 旧構造は名前空間が粗いことが多く、
フォールバックを無条件に引くと別人に解決されうる。EcAuth#521 のレビュー指摘 4 件のうち 2 件が
これに該当した（Organization 単位のフォールバックが別発行元のユーザーを返す / 旧カラム側の衝突で
409 を返す際に挿入済みの identity 行が残る）。フォールバック先は「まだ新構造で取得されていない
レコード」に限定し、新構造への書き込みは衝突判定を通してから行うこと。

**シーダーが新しい表へ書くときは `RequiredMigration` をその表を作るマイグレーションへ更新する。**
`DbInitializer` は `RequiredMigration` が適用済みならシーダーを走らせるため、旧マイグレーション名の
ままだと表が無い環境で INSERT に到達し、起動初期化が落ちる。

詳細と実例は [マイグレーションのデプロイ順序 runbook](https://github.com/EcAuth/EcAuthDocs/blob/main/src/content/docs/migration-deploy-runbook.md)（EcAuthDocs）を参照。
