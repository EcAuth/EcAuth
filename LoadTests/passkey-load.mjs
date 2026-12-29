#!/usr/bin/env node
// パスキーの負荷試験。使い方と注意は README.md を参照。
//
// ブラウザは使わず、ソフトウェアで署名した attestation / assertion を送る。外部パッケージには依存しない。
// 到着率を固定する方式（open loop）なので、サーバーが遅くなっても送る間隔は変わらず、詰まりがそのまま見える。
import crypto from 'node:crypto';
import fs from 'node:fs';
import https from 'node:https';
import { parseArgs } from 'node:util';

const { values: args } = parseArgs({
  options: {
    kind: { type: 'string', default: 'b2c' }, // b2c | b2b
    scenario: { type: 'string', default: 'login' }, // login | register
    stages: { type: 'string', default: '1:30' }, // 件/秒:秒数 をカンマ区切り
    users: { type: 'string', default: '50' }, // login で使い回す利用者の数
    connect: { type: 'string' }, // 接続先だけを host:port に差し替える（ローカル検証用）
    'confirm-host': { type: 'string' }, // ローカル以外では、試験先のホスト名をもう一度書く
    'max-p95': { type: 'string', default: '500' },
    'max-error-rate': { type: 'string', default: '0.01' },
    'max-in-flight': { type: 'string', default: '200' },
    output: { type: 'string' },
  },
});

const env = (name) => process.env[name] || fail(`環境変数 ${name} が必要です`);
const fail = (message) => {
  console.error(message);
  process.exit(2);
};
const positive = (value, name) => (Number(value) > 0 ? Number(value) : fail(`${name} は正の数で指定してください: ${value}`));

const baseUrl = new URL(env('LOAD_BASE_URL')); // https://{tenant}.ec-auth.io
const clientId = env('LOAD_CLIENT_ID');
const clientSecret = env('LOAD_CLIENT_SECRET');
const rpId = env('LOAD_RP_ID');
const redirectUri = env('LOAD_REDIRECT_URI');

if (!['b2c', 'b2b'].includes(args.kind)) fail('--kind は b2c か b2b です');
if (!['login', 'register'].includes(args.scenario)) fail('--scenario は login か register です');
const stages = args.stages.split(',').map((s) => {
  const [rate, seconds] = s.split(':');
  return { rate: positive(rate, '--stages の件/秒'), seconds: positive(seconds, '--stages の秒数') };
});
const maxP95 = positive(args['max-p95'], '--max-p95');
const maxErrorRate = positive(args['max-error-rate'], '--max-error-rate');
const maxInFlight = positive(args['max-in-flight'], '--max-in-flight');
const userCount = positive(args.users, '--users');

const [connectHost, connectPort] = args.connect?.split(':') ?? [];
const isLoopback = ['127.0.0.1', 'localhost'].includes(connectHost ?? baseUrl.hostname);
if (baseUrl.protocol !== 'https:') fail('LOAD_BASE_URL は https で指定してください');
if (!isLoopback && args['confirm-host'] !== baseUrl.hostname) {
  fail(`ローカル以外に負荷をかけるときは --confirm-host ${baseUrl.hostname} を付けてください`);
}

const runId = `load-${Date.now().toString(36)}`;
const sha256 = (data) => crypto.createHash('sha256').update(data).digest();
const b64url = (data) => Buffer.from(data).toString('base64url');
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

// --- HTTP -------------------------------------------------------------------

const agent = new https.Agent({ keepAlive: true, maxSockets: maxInFlight, rejectUnauthorized: !isLoopback });

class HttpError extends Error {}

function send(method, path, { json, form } = {}) {
  const body = json ? JSON.stringify(json) : form ? new URLSearchParams(form).toString() : undefined;
  return new Promise((resolve, reject) => {
    const request = https.request(
      {
        agent,
        method,
        path,
        host: connectHost ?? baseUrl.hostname,
        port: connectPort ?? (baseUrl.port || 443),
        servername: baseUrl.hostname,
        timeout: 30_000,
        headers: {
          Host: baseUrl.host,
          'User-Agent': 'passkey-load-test',
          ...(body && {
            'Content-Type': json ? 'application/json' : 'application/x-www-form-urlencoded',
            'Content-Length': Buffer.byteLength(body),
          }),
        },
      },
      (response) => {
        const chunks = [];
        response.on('data', (chunk) => chunks.push(chunk));
        response.on('error', reject);
        response.on('end', () => {
          const text = Buffer.concat(chunks).toString();
          if (response.statusCode !== 200) {
            // 応答の本文は秘密を含まない error コードだけを残す
            const code = /"error"\s*:\s*"([\w-]+)"/.exec(text)?.[1] ?? '';
            reject(new HttpError(`${path} ${response.statusCode} ${code}`.trim()));
            return;
          }
          try {
            resolve(JSON.parse(text));
          } catch {
            reject(new HttpError(`${path} 200 JSON ではない応答`));
          }
        });
      }
    );
    request.on('timeout', () => request.destroy(new Error('timeout')));
    request.on('error', (e) => reject(e instanceof HttpError ? e : new HttpError(`${path} ${e.code ?? e.message}`)));
    request.end(body);
  });
}

// --- ソフトウェアの認証器 ----------------------------------------------------

// 必要な型だけの CBOR エンコーダー
function cbor(value) {
  const head = (major, n) =>
    n < 24 ? Buffer.from([(major << 5) | n])
    : n < 256 ? Buffer.from([(major << 5) | 24, n])
    : Buffer.from([(major << 5) | 25, n >> 8, n & 255]);
  if (typeof value === 'number') return value >= 0 ? head(0, value) : head(1, -1 - value);
  if (typeof value === 'string') return Buffer.concat([head(3, Buffer.byteLength(value)), Buffer.from(value)]);
  if (Buffer.isBuffer(value)) return Buffer.concat([head(2, value.length), value]);
  return Buffer.concat([head(5, value.size), ...[...value].flatMap(([k, v]) => [cbor(k), cbor(v)])]);
}

const clientData = (type, challenge) =>
  Buffer.from(JSON.stringify({ type, challenge, origin: `https://${rpId}`, crossOrigin: false }));

// 署名カウンターは常に 0（同期パスキーと同じ）。同じ利用者のログインが並んでも巻き戻りと判定されない。
function authenticatorData(flags, attested = Buffer.alloc(0)) {
  return Buffer.concat([sha256(rpId), Buffer.from([flags, 0, 0, 0, 0]), attested]);
}

function createCredential(options) {
  const { publicKey, privateKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const jwk = publicKey.export({ format: 'jwk' });
  const id = crypto.randomBytes(32);
  const coseKey = cbor(new Map([
    [1, 2], [3, -7], [-1, 1],
    [-2, Buffer.from(jwk.x, 'base64url')],
    [-3, Buffer.from(jwk.y, 'base64url')],
  ]));
  const attested = Buffer.concat([Buffer.alloc(16), Buffer.from([0, id.length]), id, coseKey]);
  return {
    id,
    privateKey,
    userHandle: options.user.id,
    response: {
      id: b64url(id),
      rawId: b64url(id),
      type: 'public-key',
      clientExtensionResults: { credProps: { rk: true } },
      response: {
        clientDataJSON: b64url(clientData('webauthn.create', options.challenge)),
        attestationObject: b64url(cbor(new Map([
          ['fmt', 'none'], ['attStmt', new Map()], ['authData', authenticatorData(0x45, attested)],
        ]))),
        transports: ['internal'],
      },
    },
  };
}

function createAssertion(credential, options) {
  const data = authenticatorData(0x05);
  const client = clientData('webauthn.get', options.challenge);
  return {
    id: b64url(credential.id),
    rawId: b64url(credential.id),
    type: 'public-key',
    clientExtensionResults: {},
    response: {
      authenticatorData: b64url(data),
      clientDataJSON: b64url(client),
      signature: b64url(crypto.sign('sha256', Buffer.concat([data, sha256(client)]), credential.privateKey)),
      userHandle: credential.userHandle,
    },
  };
}

// --- シナリオ ---------------------------------------------------------------

const secret = { client_id: clientId, client_secret: clientSecret };
const registered = [];
let sequence = 0;

async function register(step) {
  const n = ++sequence;
  const member =
    args.kind === 'b2c'
      ? { customer_id: `${runId}-${n}`, email: `${runId}-${n}@example.test`, email_verified: true }
      : { b2b_subject: crypto.randomUUID(), external_id: `${runId}-${n}`, user_name: `${runId}-${n}` };
  const prefix = `/v1/${args.kind}/passkey/register`;
  const { session_id, options } = await step('register/options', () =>
    send('POST', `${prefix}/options`, { json: { ...secret, rp_id: rpId, display_name: 'Load Test', ...member } }));
  const credential = createCredential(options);
  // 応答を受け取れなくても保存されている場合があるので、送る前に掃除の対象へ入れる
  registered.push({ ...credential, member });
  await step('register/verify', () =>
    send('POST', `${prefix}/verify`, { json: { ...secret, session_id, device_name: 'Load Test', response: credential.response } }));
}

// EC-CUBE プラグインのログインと同じ順序
async function login(step) {
  const credential = registered[sequence++ % registered.length];
  const verifier = b64url(crypto.randomBytes(32));
  const prefix = `/v1/${args.kind}/passkey/authenticate`;
  const { session_id, options } = await step('authenticate/options', () =>
    send('POST', `${prefix}/options`, { json: { client_id: clientId, rp_id: rpId } }));
  const { redirect_url } = await step('authenticate/verify', () =>
    send('POST', `${prefix}/verify`, {
      json: {
        client_id: clientId, session_id, redirect_uri: redirectUri, state: runId,
        code_challenge: b64url(sha256(verifier)), code_challenge_method: 'S256',
        response: createAssertion(credential, options),
      },
    }));
  const code = new URL(redirect_url).searchParams.get('code');
  await step('token', () =>
    send('POST', '/v1/token', {
      form: { ...secret, grant_type: 'authorization_code', code, redirect_uri: redirectUri, scope: 'openid', code_verifier: verifier },
    }));
}

// --- 計測 -------------------------------------------------------------------

const percentile = (sorted, p) => sorted.length ? sorted[Math.min(sorted.length - 1, Math.ceil(sorted.length * p) - 1)] : null;

function summarize(samples) {
  const byStep = {};
  for (const sample of samples) (byStep[sample.name] ??= []).push(sample.ms);
  return Object.fromEntries(Object.entries(byStep).map(([name, list]) => {
    list.sort((a, b) => a - b);
    return [name, {
      count: list.length,
      p50: Math.round(percentile(list, 0.5)), p95: Math.round(percentile(list, 0.95)),
      p99: Math.round(percentile(list, 0.99)), max: Math.round(list.at(-1)),
    }];
  }));
}

let interrupted = false;
let inFlight = 0;

// 件数が少ないうちは 1 件の外れ値で止まらないよう、20 件たまるまで判定しない
function breach(flows, samples) {
  if (flows.length < 20) return null;
  const errorRate = flows.filter((f) => f.error).length / flows.length;
  if (errorRate > maxErrorRate) return `エラー率 ${(errorRate * 100).toFixed(1)}%`;
  const slow = Object.entries(summarize(samples)).find(([, s]) => s.count >= 20 && s.p95 > maxP95);
  return slow ? `${slow[0]} の p95 ${slow[1].p95}ms` : null;
}

async function runStage({ rate, seconds }, flow) {
  const samples = [];
  const flows = [];
  const errors = {};
  const pending = new Set();
  const step = async (name, action) => {
    const start = performance.now();
    try {
      return await action();
    } finally {
      const now = performance.now();
      samples.push({ name, ms: now - start, at: now });
    }
  };
  const started = performance.now();
  const total = Math.round(rate * seconds);
  let stopReason = null;
  let nextCheck = started + 5_000;
  let sent = 0;

  while (sent < total && !stopReason && !interrupted) {
    const due = started + (sent * 1000) / rate;
    const wait = due - performance.now();
    if (wait > 0) await sleep(Math.min(wait, 200));
    if (performance.now() >= nextCheck) {
      nextCheck += 5_000;
      const since = performance.now() - 15_000;
      stopReason = breach(flows.filter((f) => f.at >= since), samples.filter((s) => s.at >= since));
    }
    if (performance.now() < due) continue;
    if (inFlight >= maxInFlight) {
      stopReason = `処理中が ${maxInFlight} 件に到達`;
      break;
    }
    sent++;
    inFlight++;
    const start = performance.now();
    const task = flow(step)
      .then(() => null, (e) => e.message)
      .then((error) => {
        if (error) errors[error] = (errors[error] ?? 0) + 1;
        const at = performance.now();
        flows.push({ error, ms: at - start, at });
        inFlight--;
        pending.delete(task);
      });
    pending.add(task);
  }
  const sentSeconds = (performance.now() - started) / 1000;
  await Promise.all(pending);
  const elapsed = (performance.now() - started) / 1000;
  const ok = flows.filter((f) => !f.error);
  return {
    rate, startedAt: new Date(performance.timeOrigin + started).toISOString(), sent,
    sentPerSecond: +(sent / sentSeconds).toFixed(2),
    completedPerSecond: +(ok.length / elapsed).toFixed(2),
    errorRate: flows.length ? +((flows.length - ok.length) / flows.length).toFixed(4) : 0,
    errors,
    flow: summarize(ok.map((f) => ({ name: 'flow', ms: f.ms }))).flow ?? null,
    steps: summarize(samples),
    stopReason: interrupted ? '手動で停止' : stopReason ?? breach(flows, samples),
  };
}

async function forEachLimited(items, limit, action) {
  const queue = [...items];
  await Promise.all(Array.from({ length: limit }, async () => {
    while (queue.length) await action(queue.shift());
  }));
}

async function cleanup() {
  let failed = 0;
  const unique = [...registered];
  await forEachLimited(unique, 2, async (user) => {
    try {
      if (args.kind === 'b2c') {
        await send('POST', '/v1/b2c/users/delete', { json: { ...secret, customer_id: user.member.customer_id } });
      }
    } catch {
      failed++;
    }
  });
  if (args.kind === 'b2b') {
    console.log(`B2B の利用者 ${unique.length} 件は残ります（external_id: ${runId}-*）。試験用の組織ごと削除してください`);
  } else {
    console.log(`退会 ${unique.length - failed} 件 / 失敗 ${failed} 件（customer_id: ${runId}-*）`);
  }
  return failed;
}

for (const signal of ['SIGINT', 'SIGTERM']) {
  process.on(signal, () => {
    if (interrupted) process.exit(130);
    interrupted = true;
    console.log('\n停止します。処理中のリクエストを待ち、試験データを消します（もう一度押すと即終了）');
  });
}

const results = { runId, host: baseUrl.hostname, kind: args.kind, scenario: args.scenario, stages: [] };
let exitCode = 0;
try {
  console.log(`${runId}: ${baseUrl.hostname} ${args.kind} ${args.scenario} ${args.stages}`);
  if (args.scenario === 'login') {
    await forEachLimited(Array(userCount).fill(), 2, () => (interrupted ? null : register((_, action) => action())));
    sequence = 0;
    console.log(`${registered.length} 人を登録しました`);
  }
  for (const stage of stages) {
    if (interrupted) break;
    const result = await runStage(stage, args.scenario === 'login' ? login : register);
    results.stages.push(result);
    console.log(`\n■ ${result.rate} 件/秒 → 完了 ${result.completedPerSecond} 件/秒（送信 ${result.sent} 件、エラー ${(result.errorRate * 100).toFixed(2)}%）`);
    console.table({ ...result.steps, ...(result.flow && { '1 件の合計': result.flow }) });
    if (Object.keys(result.errors).length) console.log(result.errors);
    if (result.stopReason) {
      console.log(`停止: ${result.stopReason}`);
      break;
    }
  }
} catch (e) {
  console.error(`失敗: ${e.message}`);
  exitCode = 1;
} finally {
  if (await cleanup()) exitCode = 1;
  if (args.output) fs.writeFileSync(args.output, JSON.stringify(results, null, 2));
  agent.destroy();
}
process.exitCode = exitCode;
