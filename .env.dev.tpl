# 1Password テンプレートファイル（ローカル Docker 開発環境用）
# 使用方法: op run --env-file=.env.dev.tpl -- <command>
#   例: op run --env-file=.env.dev.tpl -- docker compose -p ec-auth up -d --build
#
# op run はシークレットをサブプロセスの環境変数としてのみ注入し、平文 .env を生成しない。
# GITHUB_USERNAME は 1Password Environments 経由で shell に設定済みのため含めない
# （env-file に無い変数は shell 値がそのまま通過する）。
#
# EcAuth DB: Docker 内（固定値）
# MockIdP: Cloudflare Workers dev 環境（1Password から取得）

# =============================================================================
# GitHub Packages (NuGet restore 用ビルド引数)
# =============================================================================
# IdentityProvider の Docker ビルドが EcAuth.IdpUtilities を GitHub Packages から取得する。
# shell の GITHUB_TOKEN（gh 用の普段使いの PAT）は packages のスコープを持たないので、
# read:packages だけの classic PAT で上書きする（env-file > shell の precedence）。
# GitHub Packages は fine-grained PAT に非対応のため classic PAT。
GITHUB_TOKEN=op://EcAuth/1password-read-packages-pat/credential

# =============================================================================
# Database Configuration (Docker 内)
# =============================================================================
DB_HOST=db
MIGRATION_DB_HOST=localhost
DB_NAME=EcAuthDb
DB_USER=SA
DB_PASSWORD='<YourStrong@Passw0rd>'
STATE_PASSWORD='<strong_password_string_of_at_least_32_characters>'

# =============================================================================
# Default Organization/Client Settings
# =============================================================================
DEFAULT_ORGANIZATION_CODE=example
DEFAULT_ORGANIZATION_NAME=example
DEFAULT_ORGANIZATION_TENANT_NAME=example
DEFAULT_ORGANIZATION_REDIRECT_URI=https://localhost:8081/v1/auth/callback
DEFAULT_CLIENT_ID=client_id
DEFAULT_CLIENT_SECRET=client_secret
DEFAULT_APP_NAME=app_name

# =============================================================================
# MockIdP (dev organization) Settings
# =============================================================================
MOCK_IDP_BASE_URL=op://EcAuth/mockidp-dev/base_url

# dev organization の MockIdP クライアント設定
MOCK_IDP_DEFAULT_CLIENT_ID=op://EcAuth/mockidp-dev/default_client_id
MOCK_IDP_DEFAULT_CLIENT_SECRET=op://EcAuth/mockidp-dev/default_client_secret
MOCK_IDP_DEFAULT_CLIENT_NAME=MockClient
MOCK_IDP_DEFAULT_USER_EMAIL=op://EcAuth/mockidp-dev/default_user_email
MOCK_IDP_DEFAULT_USER_PASSWORD=op://EcAuth/mockidp-dev/default_user_password

# Federate クライアント設定（EcAuth -> MockIdP 連携用）
MOCK_IDP_FEDERATE_CLIENT_ID=op://EcAuth/mockidp-dev/federate_client_id
MOCK_IDP_FEDERATE_CLIENT_SECRET=op://EcAuth/mockidp-dev/federate_client_secret
MOCK_IDP_FEDERATE_CLIENT_NAME=FederateClient
MOCK_IDP_FEDERATE_USER_EMAIL=federate@example.jp

# =============================================================================
# Federate OAuth2 Settings (EcAuth -> MockIdP)
# =============================================================================
FEDERATE_OAUTH2_APP_NAME=federate-oauth2
FEDERATE_OAUTH2_CLIENT_ID=op://EcAuth/mockidp-dev/federate_client_id
FEDERATE_OAUTH2_CLIENT_SECRET=op://EcAuth/mockidp-dev/federate_client_secret
FEDERATE_OAUTH2_AUTHORIZATION_ENDPOINT=op://EcAuth/mockidp-dev/authorization_endpoint
FEDERATE_OAUTH2_TOKEN_ENDPOINT=op://EcAuth/mockidp-dev/token_endpoint
FEDERATE_OAUTH2_USERINFO_ENDPOINT=op://EcAuth/mockidp-dev/userinfo_endpoint

# =============================================================================
# Google OAuth2 Settings (オプション)
# =============================================================================
GOOGLE_OAUTH2_APP_NAME=google-oauth2
GOOGLE_OAUTH2_CLIENT_ID=<Google OAuth2 client_id>
GOOGLE_OAUTH2_CLIENT_SECRET=<Google OAuth2 client_secret>
GOOGLE_OAUTH2_DISCOVERY_URL=https://accounts.google.com/.well-known/openid-configuration

# =============================================================================
# Amazon OAuth2 Settings (オプション)
# =============================================================================
AMAZON_OAUTH2_APP_NAME=amazon-oauth2
AMAZON_OAUTH2_CLIENT_ID=<Amazon OAuth2 client_id>
AMAZON_OAUTH2_CLIENT_SECRET=<Amazon OAuth2 client_secret>
AMAZON_OAUTH2_AUTHORIZATION_ENDPOINT=https://www.amazon.com/ap/oa
AMAZON_OAUTH2_TOKEN_ENDPOINT=https://api.amazon.co.jp/auth/o2/token
AMAZON_OAUTH2_USERINFO_ENDPOINT=https://api.amazon.com/user/profile

# =============================================================================
# Staging Organization/Client Settings (ローカル開発用ダミー値)
# =============================================================================
STAGING_ORGANIZATION_CODE=staging
STAGING_ORGANIZATION_NAME=staging
STAGING_ORGANIZATION_TENANT_NAME=staging
STAGING_CLIENT_ID=staging_client_id
STAGING_CLIENT_SECRET=staging_client_secret
STAGING_APP_NAME=EC-CUBE4 Staging
STAGING_REDIRECT_URI=https://localhost:4430/callback

# Staging MockIdP Settings
STAGING_MOCK_IDP_APP_NAME=staging-mock-idp
STAGING_MOCK_IDP_CLIENT_ID=staging_mock_idp_client_id
STAGING_MOCK_IDP_CLIENT_SECRET=staging_mock_idp_client_secret
# ローカル開発用のプレースホルダ。MockIdP は Cloudflare Workers 上で動くため、
# ローカルでは `wrangler dev`（既定 http://127.0.0.1:8787）を指す。
# ?org= はマルチテナント解決に必須。
STAGING_MOCK_IDP_AUTHORIZATION_ENDPOINT=http://127.0.0.1:8787/authorization?org=staging
STAGING_MOCK_IDP_TOKEN_ENDPOINT=http://127.0.0.1:8787/token?org=staging
STAGING_MOCK_IDP_USERINFO_ENDPOINT=http://127.0.0.1:8787/userinfo?org=staging

# =============================================================================
# Account Management Settings (ローカル開発用ダミー値)
# =============================================================================
# AccountsOrganizationSeeder が accounts / stg-accounts Org と管理コンソール Client を
# 投入するために参照する。本番では Terraform app_settings (Phase E) から注入される。
# Organization の code / tenant_name はサブドメイン解決と一致させるため Seeder 側で固定。
ACCOUNTS_CLIENT_ID=ecauth-admin-console
# マイページ SPA（ec-auth.io）は PKCE でトークン交換するため、管理コンソールは public client
# とする（CLIENT_PUBLIC=true で Seeder が client_secret 無しの client を投入し、
# TokenController が PKCE を必須にする）。
# 有効化の前提は下記のとおりいずれも解決済み:
#   1. [解決済] マジックリンク × PKCE の衝突 → verify がトークンを直接返す方式に変更し、
#      リカバリ経路は認可コードを介さなくなった（account_magic_link_flow も client_secret 不要）
#   2. [解決済] account_signup_flow E2E の PKCE 対応 → 本番同等の Razor ページ
#      （/passkey/register・/passkey/authenticate）経由に載せ替え、登録は登録トークン、
#      トークン交換は code_verifier で行うため client_secret を使わない
ACCOUNTS_CLIENT_PUBLIC=true
# public client では Seeder が client_secret を投入しない。CLIENT_PUBLIC=false へ戻したときに
# confidential client として復元するために値は残しておく。
ACCOUNTS_CLIENT_SECRET=accounts_client_secret
# passkey 登録/認証の E2E は accounts テナントの origin（accounts.ec-auth.io）でページを開くため、
# rp_id に accounts.ec-auth.io を許可する。localhost も併記して手動検証を許容する。
ACCOUNTS_ALLOWED_RP_IDS=accounts.ec-auth.io,localhost
# マイページのコールバックはフロント（ec-auth.io、本番）に着地する。本番 Terraform では
# https://ec-auth.io/auth/callback を注入する。ローカルは Hugo dev の配信先に合わせて調整する。
ACCOUNTS_REDIRECT_URI=https://localhost:8081/auth/callback

STG_ACCOUNTS_CLIENT_ID=ecauth-admin-console-stg
# ACCOUNTS_CLIENT_PUBLIC と同じ設計判断（上記コメント参照）。Seeder のコードパスは共通。
STG_ACCOUNTS_CLIENT_PUBLIC=true
STG_ACCOUNTS_CLIENT_SECRET=stg_accounts_client_secret
STG_ACCOUNTS_ALLOWED_RP_IDS=stg-accounts.ec-auth.io,localhost
STG_ACCOUNTS_REDIRECT_URI=https://localhost:8081/auth/callback

# 申込・マジックリンクのメール送信 (Phase D で使用)。ローカルはダミー値。
SENDGRID_API_KEY=dummy_sendgrid_api_key

# 申込確認 URL の基底 (Phase D-1)。SignupService.BuildConfirmUrl() がテナント別に
# Signup:ConfirmBaseUrl:{tenant_name} を「フォールバックなし」で必須参照するため、
# accounts / stg-accounts org が seed されるローカルでも設定が必要 (未設定だと例外)。
# ローカルには専用フロントが無いため IdP 自身の origin を指す。env-var 名にハイフンは
# 使えないため stg-accounts は stg_accounts に正規化する (本番 Terraform と同じ規約)。
# 将来のローカル signup E2E が accounts/stg-accounts テナントを叩く際に参照される。
Signup__ConfirmBaseUrl__accounts=https://localhost:8081
Signup__ConfirmBaseUrl__stg_accounts=https://localhost:8081

# マジックリンク URL の基底 (Phase D-2)。MagicLinkService.BuildMagicLinkUrl() がテナント別に
# MagicLink:BaseUrl:{tenant_name} を「フォールバックなし」で必須参照する (未設定だと例外)。
# ConfirmBaseUrl と同じくフロント配信元 (Cloudflare Pages) のベース URL を指す。メール内リンクは
# {base}/signin/magic-link?token=... 形式で、フロントが POST /api/account/magic-link/verify を発行する。
# env-var 名にハイフンは使えないため stg-accounts は stg_accounts に正規化する。
# ローカルには専用フロントが無いため IdP 自身の origin を指す。
MagicLink__BaseUrl__accounts=https://localhost:8081
MagicLink__BaseUrl__stg_accounts=https://localhost:8081

# 課金 (EcAuthDocs#119)。ローカルは Stripe に接続しない Fake provider で課金 API を有効にする
# (Billing__Provider=Fake は Production では起動時に拒否される)。本物の Stripe を試すときは
# Billing__Provider=Stripe にし、Stripe__SecretKey__accounts / Stripe__WebhookSecret__accounts 等を
# op run で注入する (テナント別・Key Vault 参照が本番の配線。ここには置かない)。
# Checkout / Portal の戻り先はテナント別・https 必須 (Billing:ReturnBaseUrl:{tenant})。
Billing__Enabled=true
Billing__Provider=Fake
Billing__ReturnBaseUrl__accounts=https://localhost:8081
Billing__ReturnBaseUrl__stg_accounts=https://localhost:8081

# =============================================================================
# EC-CUBE 2系プラグイン Settings (ローカル開発用ダミー値)
# =============================================================================
ECCUBE2_CLIENT_ID=eccube2_client_id
ECCUBE2_CLIENT_SECRET=eccube2_client_secret
ECCUBE2_REDIRECT_URI=https://localhost:4430/eccube2/callback

# =============================================================================
# B2B Passkey Test Data (Development)
# =============================================================================
DEV_B2B_USER_SUBJECT=3f7c0ab4-b004-4102-b6ed-a730369dd237
DEV_B2B_USER_EXTERNAL_ID=test-admin
DEV_B2B_REDIRECT_URI=https://localhost:8081/admin/ecauth/callback
DEV_B2B_ALLOWED_RP_IDS=localhost

# =============================================================================
# E2E Test Settings (ローカル Docker + MockIdP (Workers dev))
# =============================================================================
# EcAuth 自身のエンドポイント（HTTPS 8081）。外部 IdP userinfo は MockIdP (Workers dev) を参照。
E2E_AUTHORIZATION_ENDPOINT=https://localhost:8081/v1/authorization
E2E_TOKEN_ENDPOINT=https://localhost:8081/v1/token
E2E_USERINFO_ENDPOINT=op://EcAuth/mockidp-dev/userinfo_endpoint
E2E_REDIRECT_URI=https://localhost:8081/v1/auth/callback
