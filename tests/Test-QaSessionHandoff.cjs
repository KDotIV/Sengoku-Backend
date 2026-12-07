'use strict';
// Synthetic loopback traffic only. No QA requests, credentials or private collection required.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const http = require('node:http');
const net = require('node:net');
const path = require('node:path');
const vm = require('node:vm');
const { spawn } = require('node:child_process');
const { startReceiver, WORK_ROOT } = require('../scripts/Receive-QaSession.cjs');

const QA_SESSION = 'https://sengoku-alexandria-qa.azurewebsites.net/api/user/Session';
const testRoot = path.join(WORK_ROOT, 'test-handoff-' + crypto.randomUUID());
const active = [];
let checks = 0;
function check(value, description) { assert.ok(value, description); checks++; }
async function rejected(action, description) { await assert.rejects(action, description); checks++; }
function directory(name) { const target = path.join(testRoot, name); fs.mkdirSync(target, { recursive: true }); return target; }
function delay(ms) { return new Promise(resolve => setTimeout(resolve, ms)); }
async function receiver(name, options = {}) {
  const item = await startReceiver({ directory: directory(name), timeoutMs: 15000, persist: async () => {}, ...options });
  active.push(item); return item;
}
function request(item, options = {}) {
  return new Promise((resolve, reject) => {
    const body = options.body === undefined ? JSON.stringify({ token: 'a'.repeat(64) }) : options.body;
    const req = http.request(options.url || item.endpoint, { method: options.method || 'POST', headers: {
      'X-Qa-Session-Nonce': item.nonce, 'Content-Type': 'application/json',
      ...(options.chunks ? {} : { 'Content-Length': Buffer.byteLength(body) }), ...options.headers
    } }, res => { res.resume(); res.on('end', () => resolve(res.statusCode)); });
    req.on('error', reject);
    req.setTimeout(3000, () => req.destroy(new Error('Synthetic request timed out.')));
    if (options.chunks) { for (const chunk of options.chunks) req.write(chunk); req.end(); }
    else req.end(body);
  });
}
function raw(item, headers, body = '') {
  return new Promise((resolve, reject) => {
    const url = new URL(item.endpoint);
    const socket = net.connect({ host: '127.0.0.1', port: Number(url.port) });
    let output = '';
    socket.setTimeout(3000, () => socket.destroy(new Error('Synthetic socket timed out.')));
    socket.on('error', reject); socket.on('data', chunk => { output += chunk; });
    socket.on('end', () => resolve(output));
    socket.on('connect', () => socket.write(`POST ${url.pathname} HTTP/1.1\r\n${headers.join('\r\n')}\r\n\r\n${body}`));
  });
}
async function abortUpload(item) {
  const url = new URL(item.endpoint);
  await new Promise((resolve, reject) => {
    const socket = net.connect({ host: '127.0.0.1', port: Number(url.port) });
    socket.on('error', reject);
    socket.on('close', resolve);
    socket.on('connect', () => {
      socket.write(`POST ${url.pathname} HTTP/1.1\r\nHost: ${url.host}\r\nX-Qa-Session-Nonce: ${item.nonce}\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{`);
      setTimeout(() => socket.destroy(), 20);
    });
  });
  // Allow the server's aborted/error sequence to complete before checking recovery.
  await delay(50);
}
async function stopped(item, reason = 'cancelled') {
  item.stop(reason);
  return Promise.race([item.done, delay(3000).then(() => { throw new Error('Receiver did not stop.'); })]);
}
function powershell(script, args, input = '') {
  return new Promise((resolve, reject) => {
    const child = spawn('pwsh.exe', ['-NoProfile', '-NonInteractive', '-File', script, ...args], {
      windowsHide: true, stdio: ['pipe', 'pipe', 'pipe']
    });
    let stdout = '', stderr = '';
    const timer = setTimeout(() => child.kill(), 20000);
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.stdin.on('error', () => {}); child.on('error', reject);
    child.on('close', code => { clearTimeout(timer); resolve({ code, stdout, stderr }); });
    child.stdin.end(input);
  });
}
async function main() {
  fs.mkdirSync(testRoot, { recursive: true });
  let saves = 0;
  const events = [];
  const guarded = await receiver('guards', { persist: async () => { saves++; }, emit: item => events.push(item) });
  check(new URL(guarded.endpoint).hostname === '127.0.0.1', 'Receiver must bind exact IPv4 loopback.');
  const cases = [
    [{ method: 'GET' }, 405], [{ method: 'OPTIONS' }, 405],
    [{ headers: { Origin: 'https://example.invalid' } }, 403], [{ headers: { Origin: 'null' } }, 403], [{ headers: { Origin: '' } }, 403],
    [{ headers: { 'Access-Control-Request-Method': 'POST' } }, 403],
    [{ headers: { Host: 'localhost' } }, 400], [{ headers: { Host: 'example.invalid' } }, 400],
    [{ headers: { 'X-Qa-Session-Nonce': '0'.repeat(64) } }, 403],
    [{ headers: { 'X-Qa-Session-Nonce': '' } }, 403],
    [{ headers: { 'X-Qa-Session-Nonce': [guarded.nonce, guarded.nonce] } }, 403],
    [{ headers: { 'X-Qa-Session-Nonce': 'g' + guarded.nonce.slice(1) } }, 403],
    [{ url: guarded.endpoint + '?extra=1' }, 403], [{ url: guarded.endpoint.replace('/receive/', '/other/') }, 403],
    [{ body: 'x'.repeat(2049), headers: { 'Content-Length': '2049' } }, 413],
    [{ chunks: ['x'.repeat(1024), 'x'.repeat(1025)] }, 413],
    [{ body: '{}' }, 400], [{ body: 'null' }, 400], [{ body: '[]' }, 400], [{ body: '{' }, 400],
    [{ body: JSON.stringify({ token: 'a'.repeat(64), extra: true }) }, 400],
    [{ body: JSON.stringify({ token: 'a'.repeat(63) }) }, 400],
    [{ body: JSON.stringify({ token: 'a'.repeat(64) + '\n' }) }, 400],
    [{ headers: { 'Content-Encoding': 'gzip' } }, 415], [{ headers: { 'Content-Type': 'application/xml' } }, 415]
  ];
  for (const [index, [options, status]] of cases.entries()) {
    let actual;
    try { actual = await request(guarded, options); }
    catch (error) { throw new Error(`Receiver guard ${index + 1} failed: ${error.message}`); }
    check(actual === status, `Receiver guard ${index + 1} must reject with ${status}.`);
  }
  const authority = new URL(guarded.endpoint).host;
  const duplicateHost = await raw(guarded, [`Host: ${authority}`, `Host: ${authority}`, 'Content-Length: 0', 'Connection: close']);
  check(/^HTTP\/1\.1 400 /.test(duplicateHost), 'Duplicate Host headers must be rejected.');
  check(saves === 0 && !fs.existsSync(guarded.target), 'Denied traffic must not persist a token.');
  await rejected(() => startReceiver({ directory: path.dirname(guarded.target) }), 'Concurrent receiver must be rejected.');

  const document = JSON.parse(fs.readFileSync(guarded.collectionPath, 'utf8'));
  const item = document.item[0];
  check(document.item.length === 1 && item.request.method === 'GET' && item.request.url === QA_SESSION, 'Generated import must use fixed QA session GET.');
  const behavior = { ...document.protocolProfileBehavior, ...item.protocolProfileBehavior };
  check(behavior.strictSSL === true && behavior.followRedirects === false && behavior.maxRedirects === 0, 'Generated import must validate TLS and prohibit redirects.');
  const script = item.event.find(event => event.listen === 'test').script.exec.join('\n');
  new vm.Script(script);
  check(!/console\.|pm\.(environment|globals|collectionVariables|variables)/.test(script), 'Generated script must not store variables or log cookies.');
  function runScript({ code = 200, identity = { userId: 9, isAdmin: true }, token = 'a'.repeat(64), method = 'GET', url = QA_SESSION, invalidJson = false } = {}) {
    let sent = 0, cookieReads = 0, transfer;
    const forbidden = new Proxy({}, { get() { throw new Error('Unexpected variable access.'); } });
    const pm = {
      request: { method, url: { toString: () => url } },
      response: { code, json: () => { if (invalidJson) throw new Error('Synthetic malformed JSON.'); return identity; } },
      cookies: { get: name => { cookieReads++; assert.equal(name, '__Host-sengoku-session'); return token; } },
      test: (_, action) => action(), expect: value => ({ to: { equal: expected => assert.equal(value, expected) } }),
      environment: forbidden, globals: forbidden, variables: forbidden, collectionVariables: forbidden,
      sendRequest: (value, callback) => { sent++; transfer = value; callback(null, { code: 204 }); }
    };
    let error;
    try { vm.runInNewContext(script, { pm, console: forbidden }); } catch (caught) { error = caught; }
    return { sent, cookieReads, transfer, error };
  }
  for (const overrides of [{ code: 401 }, { code: 403 }, { invalidJson: true }, { method: 'POST' }, { url: 'https://example.invalid/api/user/Session' },
    ...[null, {}, { isAdmin: 'true', userId: 9 }, { isAdmin: false, userId: 9 }, { isAdmin: true, userId: 0 },
      { isAdmin: true, userId: -1 }, { isAdmin: true, userId: 1.5 }, { isAdmin: true, userId: '9' },
      { isAdmin: true, userId: 2147483648 }].map(identity => ({ identity }))]) {
    const result = runScript(overrides);
    check(result.sent === 0 && result.cookieReads === 0, 'Unverified identity/destination must never read or forward the cookie.');
  }
  for (const token of [undefined, '', 'a'.repeat(63), 'a'.repeat(65), 'a'.repeat(64) + '\n', 'z'.repeat(64)]) {
    const result = runScript({ token: token === undefined ? null : token });
    check(result.sent === 0, 'Malformed cookie must not be forwarded.');
  }
  const valid = runScript();
  check(valid.sent === 1 && valid.transfer.url === guarded.endpoint && valid.transfer.method === 'POST' &&
    valid.transfer.header['X-Qa-Session-Nonce'] === guarded.nonce && JSON.parse(valid.transfer.body.raw).token === 'a'.repeat(64),
    'Verified admin cookie must transfer once to the exact nonce endpoint.');
  await stopped(guarded);
  check(!fs.existsSync(guarded.collectionPath), 'Stopped import must be removed.');

  let release;
  const blocked = new Promise(resolve => { release = resolve; });
  let entered;
  const started = new Promise(resolve => { entered = resolve; });
  const once = await receiver('one-use', { persist: async () => { saves++; entered(); await blocked; } });
  const first = request(once);
  await started;
  check(await request(once) === 410, 'Concurrent second transfer must fail while storage is pending.');
  release();
  check(await first === 204 && await once.done === 'saved', 'Accepted transfer must complete exactly once and stop.');
  check(saves === 1 && !fs.existsSync(once.collectionPath), 'Only one persistence call and no reusable import remain.');
  await rejected(() => request(once), 'Completed receiver must refuse replay.');

  const overwriteDirectory = directory('no-overwrite');
  const existing = path.join(overwriteDirectory, 'qa-admin-session.clixml');
  fs.writeFileSync(existing, 'synthetic-existing-ciphertext');
  await rejected(() => startReceiver({ directory: overwriteDirectory }), 'Existing credential must never be overwritten.');
  check(fs.readFileSync(existing, 'utf8') === 'synthetic-existing-ciphertext', 'Existing credential must remain byte-identical.');
  await rejected(() => startReceiver({ directory: path.dirname(WORK_ROOT) }), 'Receiver must reject paths outside its workspace root.');
  await rejected(() => startReceiver({ directory: directory('long-expiry'), timeoutMs: 900001 }), 'Receiver lifetime must remain bounded.');

  const expiring = await receiver('expiry', { timeoutMs: 80 });
  check(await expiring.done === 'expired', 'Idle import must expire.');
  check(!fs.existsSync(expiring.collectionPath) && !fs.existsSync(expiring.target), 'Expired receiver must remove its import without saving credentials.');
  await rejected(() => request(expiring), 'Expired import must not accept a transfer.');
  const slow = await receiver('slow-upload', { uploadTimeoutMs: 80, idleTimeoutMs: 80 });
  const slowReply = await raw(slow, [`Host: ${new URL(slow.endpoint).host}`, `X-Qa-Session-Nonce: ${slow.nonce}`,
    'Content-Type: application/json', 'Content-Length: 100', 'Connection: close'], '{');
  check(slowReply === '' || /^HTTP\/1\.1 (408|400) /.test(slowReply), 'Incomplete upload must be terminated within a bounded timeout.');
  check(!fs.existsSync(slow.target), 'Incomplete upload cannot create a credential.');
  await stopped(slow);

  let abortedSaves = 0;
  const interrupted = await receiver('aborted-upload', { persist: async () => { abortedSaves++; } });
  const unexpectedErrors = [];
  const captureUnexpectedError = error => unexpectedErrors.push(error);
  process.on('uncaughtException', captureUnexpectedError);
  try {
    await abortUpload(interrupted);
    const malformed = await raw(interrupted, [`Host: ${new URL(interrupted.endpoint).host}`,
      `X-Qa-Session-Nonce: ${interrupted.nonce}`, 'Content-Type: application/json', 'Transfer-Encoding: chunked', 'Connection: close'], 'invalid-chunk-size\r\n');
    check(/^HTTP\/1\.1 400 /.test(malformed), 'Malformed chunk framing must be rejected.');
    await delay(50);
  } finally { process.off('uncaughtException', captureUnexpectedError); }
  check(unexpectedErrors.length === 0, 'Client-aborted/malformed upload must not produce an unhandled request error.');
  check(abortedSaves === 0 && !fs.existsSync(interrupted.target), 'Aborted/malformed upload must not persist a credential.');
  check(await request(interrupted) === 204 && await interrupted.done === 'saved' && abortedSaves === 1,
    'Receiver must remain usable after interrupted traffic and accept exactly one valid transfer.');
  check(!fs.existsSync(interrupted.collectionPath) && !fs.existsSync(path.join(path.dirname(interrupted.target), 'receiver.lock')),
    'Recovered receiver must release its import and lock without leaking files.');

  const failed = await receiver('storage-failure', { persist: async () => { throw new Error('SYNTHETIC-PRIVATE-DETAIL'); }, emit: item => events.push(item) });
  check(await request(failed) >= 400 && await failed.done === 'failed', 'Storage failure must reject and close the receiver.');
  check(!JSON.stringify(events).includes('a'.repeat(64)) && !JSON.stringify(events).includes('SYNTHETIC-PRIVATE-DETAIL'), 'Status events must not expose cookies or storage exceptions.');

  if (process.platform === 'win32') {
    const secret = crypto.randomBytes(32).toString('hex');
    const protectedReceiver = await startReceiver({ directory: directory('dpapi'), timeoutMs: 15000 });
    active.push(protectedReceiver);
    check(await request(protectedReceiver, { body: JSON.stringify({ token: secret }) }) === 204 && await protectedReceiver.done === 'saved', 'Real Windows DPAPI transfer must succeed.');
    check(!fs.readFileSync(protectedReceiver.target, 'utf8').includes(secret), 'Saved handoff must not contain plaintext credentials.');
    const verifyPath = path.join(testRoot, 'Verify-Synthetic.ps1');
    fs.writeFileSync(verifyPath, [
      'param([string] $CredentialPath)', "$ErrorActionPreference='Stop'", '$expected=[Console]::In.ReadToEnd()',
      '$value=Import-Clixml -LiteralPath $CredentialPath',
      "if($value -is [pscredential]){$credential=$value}else{$credential=$value.Credential}",
      "if($credential.UserName -cne 'qa-admin-session' -or $credential.GetNetworkCredential().Password -cne $expected){exit 1}",
      '$acl=Get-Acl -LiteralPath $CredentialPath', '$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value',
      'if(!$acl.AreAccessRulesProtected){exit 2}',
      'foreach($rule in $acl.Access){if($rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -ne $sid -or $rule.AccessControlType -ne "Allow"){exit 3}}',
      'if($acl.Access.Count -lt 1){exit 4}', '[Console]::Out.Write("verified")'
    ].join('\n'));
    const verification = await powershell(verifyPath, ['-CredentialPath', protectedReceiver.target], secret);
    check(verification.code === 0 && verification.stdout === 'verified' && !verification.stderr.includes(secret), 'Real DPAPI decryption and current-user-only ACL must pass.');
    const before = fs.readFileSync(protectedReceiver.target);
    const overwrite = await powershell(path.join(__dirname, '../scripts/Protect-QaSession.ps1'), ['-Destination', protectedReceiver.target], secret);
    check(overwrite.code !== 0 && fs.readFileSync(protectedReceiver.target).equals(before), 'DPAPI helper must reject an existing credential without modifying it.');
    check(!overwrite.stdout.includes(secret) && !overwrite.stderr.includes(secret), 'DPAPI failures must not disclose input.');
  } else console.log('SKIP Windows DPAPI encryption/ACL integration: Windows is required.');
  console.log(`PASS ${checks} QA session handoff checks (synthetic loopback, generated script, expiry, one-use and privacy).`);
}
main().catch(error => { console.error(error.message); process.exitCode = 1; }).finally(async () => {
  await Promise.allSettled(active.map(item => stopped(item)));
  const resolved = path.resolve(testRoot);
  if (!fs.existsSync(resolved)) return;
  if (path.dirname(resolved) !== path.resolve(WORK_ROOT) || !path.basename(resolved).startsWith('test-handoff-') || fs.lstatSync(resolved).isSymbolicLink())
    throw new Error('Unsafe synthetic cleanup target.');
  fs.rmSync(resolved, { recursive: true, force: true });
});
