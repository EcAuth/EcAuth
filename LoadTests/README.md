# パスキーの負荷試験

`passkey-load.mjs` は、EC-CUBE プラグインと同じ順序（`authenticate/options` → `authenticate/verify` → `/v1/token`）で API を呼び、1 秒あたり何件のログインに耐えられるかを測る。Node.js だけで動き、パッケージのインストールは要らない。

ブラウザの代わりにソフトウェアで署名する。利用者は開始時に登録し、終了時に削除する（B2C のみ）。

## 使い方

接続先と Client は環境変数で渡す。`LOAD_CLIENT_SECRET` は引数に書かず、`op run` などで注入する。

| 環境変数 | 内容 |
|---|---|
| `LOAD_BASE_URL` | テナントの URL（`https://{tenant_name}.ec-auth.io`） |
| `LOAD_CLIENT_ID` / `LOAD_CLIENT_SECRET` | 試験専用の Client |
| `LOAD_RP_ID` | Client の `allowed_rp_ids` に登録済みの値 |
| `LOAD_REDIRECT_URI` | Client に登録済みの値（完全一致） |

```bash
node LoadTests/passkey-load.mjs --kind b2c --stages 1:180,2:180,5:180 \
  --confirm-host {tenant_name}.ec-auth.io --output result.json
```

| 引数 | 既定値 | 内容 |
|---|---|---|
| `--kind` | `b2c` | `b2c` / `b2b` |
| `--scenario` | `login` | `login` / `register` |
| `--stages` | `1:30` | `件/秒:秒数` をカンマ区切り |
| `--users` | `50` | ログインで使い回す利用者の数 |
| `--connect` | なし | 接続先だけを `host:port` に差し替える（ローカル用） |
| `--confirm-host` | なし | ローカル以外で必須。試験先のホスト名をもう一度書く |
| `--max-p95` | `500` | 上限（ミリ秒）。API ごとに判定する |
| `--max-error-rate` | `0.01` | エラー率の上限 |
| `--max-in-flight` | `200` | 同時に処理中のログインの上限 |

直近 15 秒の値を 5 秒ごとに調べ、上限を超えたらその段階で止まる。`Ctrl+C` でも、処理中のリクエストを待ってから試験データを消して終わる。

## 注意

- **試験専用の Client を使う。** ログインは MAU に数えられ、B2B の利用者は残る。
- サーバーの CPU・メモリ・DTU はこのスクリプトでは見ない。Azure Monitor で別に監視する。
- 署名は ES256、署名カウンターは常に 0。実際のパスキーの大半と同じ条件にしている。
- レート制限（`B2CRateLimit`）は Client と接続元 IP の組で数える。拒否が有効な環境では 1 か所から上限以上の負荷をかけられない。
- B2B の `authenticate/options` はその Client の全パスキーを返すので、`--users` を増やすほど重くなる。
