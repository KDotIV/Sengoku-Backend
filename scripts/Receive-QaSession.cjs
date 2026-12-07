'use strict';
// A local, one-use Postman handoff. This process never calls QA or logs a cookie.
const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { spawn } = require('node:child_process');

const WORK_ROOT = path.resolve(__dirname, '../.local-e2e/qa-session');
const QA_SESSION = 'https://sengoku-alexandria-qa.azurewebsites.net/api/user/Session';
const MAX_LIFETIME = 15 * 60 * 1000;
const MAX_UPLOAD = 10000;
const MAX_IDLE = 5000;
const BODY_LIMIT = 2048;
const TOKEN = /^[a-fA-F0-9]{64}$/;

function samePath(left, right) {
  return process.platform === 'win32' ? left.toLowerCase() === right.toLowerCase() : left === right;
}

function checkedDirectory(directory, create = false) {
  const resolved = path.resolve(directory);
  const relative = path.relative(WORK_ROOT, resolved);
  if (relative === '..' || relative.startsWith('..' + path.sep) || path.isAbsolute(relative))
    throw new Error('Session files must stay beneath .local-e2e/qa-session.');
  // Inspect every ancestor, including the checkout and .local-e2e, before creating files.
  let current = path.parse(resolved).root;
  for (const part of resolved.slice(current.length).split(path.sep).filter(Boolean)) {
    current = path.join(current, part);
    let stat;
    try { stat = fs.lstatSync(current); }
    catch (error) {
      if (error.code !== 'ENOENT' || !create) throw new Error('Session directory is unavailable.');
      fs.mkdirSync(current, { mode: 0o700 });
      stat = fs.lstatSync(current);
    }
    if (!stat.isDirectory() || stat.isSymbolicLink() || !samePath(fs.realpathSync.native(current), current))
      throw new Error('Session paths cannot contain links or reparse points.');
  }
  return resolved;
}

function exists(file) {
  try { fs.lstatSync(file); return true; }
  catch (error) { if (error.code === 'ENOENT') return false; throw new Error('Session path is unavailable.'); }
}

function duration(value, maximum, name) {
  if (!Number.isInteger(value) || value < 1 || value > maximum) throw new Error('Invalid ' + name + ' limit.');
  return value;
}

function protectSession(token, target, { signal }) {
  return new Promise((resolve, reject) => {
    const child = spawn('pwsh.exe', ['-NoProfile', '-NonInteractive', '-File',
      path.join(__dirname, 'Protect-QaSession.ps1'), '-Destination', target], {
      windowsHide: true, stdio: ['pipe', 'pipe', 'pipe']
    });
    let output = '';
    let failed = false;
    const abort = () => { failed = true; child.kill(); };
    const timer = setTimeout(abort, 20000);
    signal.addEventListener('abort', abort, { once: true });
    if (signal.aborted) abort();
    child.stdout.on('data', data => {
      if (output.length + data.length > 2048) abort();
      else output += data.toString('utf8');
    });
    child.stderr.resume(); // Child diagnostics are deliberately never forwarded.
    child.stdin.on('error', () => {});
    const cleanup = () => { clearTimeout(timer); signal.removeEventListener('abort', abort); };
    child.on('error', () => { cleanup(); reject(new Error('Session protection helper could not start.')); });
    child.on('close', code => {
      cleanup();
      if (code === 0 && !failed && output === 'stored') resolve();
      else reject(new Error('Session protection failed; private details suppressed.'));
    });
    child.stdin.end(token, 'utf8');
  });
}

function collection(endpoint, nonce) {
  if (typeof nonce !== 'string' || nonce.length !== 64 || !/^[a-f0-9]{64}$/.test(nonce))
    throw new Error('Invalid receiver nonce.');
  const local = new URL(endpoint);
  if (local.protocol !== 'http:' || local.hostname !== '127.0.0.1' || !local.port ||
      local.username || local.password || local.search || local.hash || local.pathname !== '/receive/' + nonce)
    throw new Error('Invalid receiver endpoint.');
  const script = [
    `if (pm.request.method !== 'GET' || pm.request.url.toString() !== ${JSON.stringify(QA_SESSION)}) { throw new Error('Only the fixed QA Session GET may transfer a session.'); }`,
    'let identity;',
    "try { identity = pm.response.json(); } catch (_) { throw new Error('QA session response was not valid JSON.'); }",
    'const verified = pm.response.code === 200 && identity && identity.isAdmin === true && Number.isInteger(identity.userId) && identity.userId > 0 && identity.userId <= 2147483647;',
    "pm.test('QA session is an authenticated administrator', function () { pm.expect(Boolean(verified)).to.equal(true); });",
    "if (!verified) { throw new Error('Sign in through the existing QA Login request, then send this request again.'); }",
    "let token = pm.cookies.get('__Host-sengoku-session');",
    "if (typeof token !== 'string' || token.length !== 64 || !/^[a-fA-F0-9]{64}$/.test(token)) { throw new Error('The QA session cookie is unavailable or invalid.'); }",
    `pm.sendRequest({ url: ${JSON.stringify(local.href)}, method: 'POST', header: { 'Content-Type': 'application/json', 'X-Qa-Session-Nonce': ${JSON.stringify(nonce)} }, body: { mode: 'raw', raw: JSON.stringify({ token: token }) } }, function (error, response) {`,
    '  token = undefined;',
    "  pm.test('Session saved privately on this machine', function () { pm.expect(!error).to.equal(true); pm.expect(response && response.code).to.equal(204); });",
    '});'
  ];
  const behavior = { strictSSL: true, followRedirects: false, maxRedirects: 0 };
  return {
    info: { _postman_id: crypto.randomUUID(), name: 'QA session to local CLI (one use)',
      schema: 'https://schema.getpostman.com/json/collection/v2.1.0/collection.json',
      description: 'Sign in with the existing QA Login request, then send this GET once in Postman on this machine. The verified Admin cookie goes only to the temporary loopback receiver for Windows DPAPI storage. No shared variables change. Import the fresh generated file for each receiver; this copy stops working when that receiver closes.' },
    auth: { type: 'noauth' }, protocolProfileBehavior: behavior,
    item: [{ name: 'Verify QA Admin and save local session', protocolProfileBehavior: { ...behavior }, request: {
      method: 'GET', header: [], url: QA_SESSION
    }, event: [{ listen: 'test', script: { type: 'text/javascript', exec: script } }] }]
  };
}

function readBody(request, uploadMs, idleMs) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let size = 0;
    let finished = false;
    const finish = (status, value) => {
      if (finished) return;
      finished = true;
      clearTimeout(timer);
      request.setTimeout(0);
      request.off('data', data); request.off('end', end); request.off('aborted', aborted);
      request.off('error', aborted); request.off('timeout', idle);
      if (status) reject(Object.assign(new Error('Local request rejected.'), { status }));
      else resolve(value);
    };
    const data = chunk => {
      size += chunk.length;
      if (size > BODY_LIMIT) { finish(413); return; }
      chunks.push(chunk);
    };
    const end = () => finish(null, Buffer.concat(chunks).toString('utf8'));
    const aborted = () => finish(400);
    const idle = () => finish(408);
    const timer = setTimeout(() => finish(408), uploadMs);
    request.setTimeout(idleMs, idle);
    request.on('data', data); request.once('end', end); request.once('aborted', aborted); request.once('error', aborted);
  });
}

async function startReceiver({ directory = WORK_ROOT, timeoutMs = MAX_LIFETIME,
  uploadTimeoutMs = MAX_UPLOAD, idleTimeoutMs = MAX_IDLE, emit = () => {}, persist = protectSession } = {}) {
  duration(timeoutMs, MAX_LIFETIME, 'receiver'); duration(uploadTimeoutMs, MAX_UPLOAD, 'upload'); duration(idleTimeoutMs, MAX_IDLE, 'idle');
  if (typeof emit !== 'function' || typeof persist !== 'function') throw new Error('Invalid receiver callbacks.');
  if (persist === protectSession && process.platform !== 'win32') throw new Error('Windows DPAPI is required.');
  directory = checkedDirectory(directory, true);
  const target = path.join(directory, 'qa-admin-session.clixml');
  if (exists(target)) throw new Error('A saved session already exists; it will not be overwritten.');
  const lockPath = path.join(directory, 'receiver.lock');
  let lock;
  try { lock = fs.openSync(lockPath, 'wx', 0o600); }
  catch (_) { throw new Error('A receiver lock already exists; stop the other receiver or review a stale lock before retrying.'); }
  const lockStat = fs.fstatSync(lock);
  const nonce = crypto.randomBytes(32).toString('hex');
  const collectionPath = path.join(directory, 'QA-Session-Bridge-' + nonce.slice(0, 12) + '.postman_collection.json');
  const abort = new AbortController();
  let collectionStat;
  let state = 'accepting';
  let authority;
  let timer;
  let finish;
  const done = new Promise(resolve => { finish = resolve; });
  const notify = value => { try { emit(value); } catch (_) { /* Status callbacks cannot affect persistence. */ } };
  const removeOwned = (file, stat) => {
    if (!stat) return;
    checkedDirectory(directory);
    const current = fs.lstatSync(file);
    if (!current.isFile() || current.isSymbolicLink() || current.dev !== stat.dev || current.ino !== stat.ino)
      throw new Error('Receiver file ownership changed.');
    fs.unlinkSync(file);
  };
  const server = http.createServer({ maxHeaderSize: 4096, connectionsCheckingInterval: Math.min(1000, idleTimeoutMs) }, async (request, response) => {
    const reply = (status, complete) => {
      if (response.destroyed || response.writableEnded) return;
      response.writeHead(status, { Connection: 'close', 'Cache-Control': 'no-store', 'Content-Length': '0' });
      response.end(complete);
      request.resume();
    };
    const count = name => request.rawHeaders.filter((value, index) => index % 2 === 0 && value.toLowerCase() === name).length;
    if (count('host') !== 1 || request.headers.host !== authority) { reply(400); return; }
    if ('origin' in request.headers || 'access-control-request-method' in request.headers) { reply(403); return; }
    if (request.method !== 'POST') { reply(405); return; }
    const supplied = request.headers['x-qa-session-nonce'];
    if (request.url !== '/receive/' + nonce || count('x-qa-session-nonce') !== 1 || typeof supplied !== 'string' || supplied.length !== 64 ||
        !/^[a-f0-9]{64}$/.test(supplied) || !crypto.timingSafeEqual(Buffer.from(supplied), Buffer.from(nonce))) { reply(403); return; }
    if (state !== 'accepting') { reply(410); return; }
    if (request.headers['content-encoding'] && request.headers['content-encoding'] !== 'identity') { reply(415); return; }
    const length = request.headers['content-length'];
    if (length !== undefined && (!/^\d+$/.test(length) || Number(length) > BODY_LIMIT)) { reply(413); return; }
    let token;
    try {
      const body = await readBody(request, uploadTimeoutMs, idleTimeoutMs);
      const type = (request.headers['content-type'] || '').split(';')[0].trim().toLowerCase();
      if (type === 'application/json') {
        const parsed = JSON.parse(body);
        if (!parsed || Array.isArray(parsed) || Object.keys(parsed).length !== 1 || typeof parsed.token !== 'string') { reply(400); return; }
        token = parsed.token;
      } else if (type === '' || type === 'text/plain') token = body;
      else { reply(415); return; }
      if (typeof token !== 'string' || token.length !== 64 || !TOKEN.test(token)) { reply(400); return; }
      if (state !== 'accepting') { reply(410); return; }
      state = 'saving';
      checkedDirectory(directory);
      if (exists(target)) throw new Error('A saved session already exists.');
      await persist(token, target, { signal: abort.signal });
      if (state !== 'saving') return;
      notify({ status: 'saved', credentialPath: target });
      if (response.destroyed || response.writableEnded) { stop('saved'); return; }
      response.once('close', () => stop('saved'));
      reply(204, () => stop('saved'));
    } catch (error) {
      if (state === 'saving') {
        notify({ status: 'failed', reason: 'Private session storage failed; details suppressed.' });
        response.once('close', () => stop('failed'));
        reply(500, () => stop('failed'));
        if (response.destroyed) stop('failed');
      } else if (state === 'accepting') reply([400, 408, 413].includes(error.status) ? error.status : 400);
    } finally { token = undefined; }
  });
  server.requestTimeout = uploadTimeoutMs;
  server.headersTimeout = Math.min(idleTimeoutMs, uploadTimeoutMs);
  server.keepAliveTimeout = 1;
  server.maxConnections = 8;
  server.maxRequestsPerSocket = 1;
  server.setTimeout(idleTimeoutMs, socket => socket.destroy());
  server.on('clientError', (_, socket) => socket.end('HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n'));
  function stop(reason = 'cancelled') {
    if (state === 'stopped') return done;
    state = 'stopped';
    clearTimeout(timer);
    abort.abort();
    server.close(() => {
      let outcome = reason;
      try { removeOwned(collectionPath, collectionStat); }
      catch (_) { outcome = 'failed'; }
      try { fs.closeSync(lock); removeOwned(lockPath, lockStat); }
      catch (_) { outcome = 'failed'; }
      finish(outcome);
    });
    server.closeAllConnections();
    return done;
  }
  try {
    fs.writeFileSync(lock, JSON.stringify({ pid: process.pid, createdAt: new Date().toISOString() }) + '\n');
    await new Promise((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve); });
    authority = '127.0.0.1:' + server.address().port;
    const endpoint = 'http://' + authority + '/receive/' + nonce;
    checkedDirectory(directory);
    const file = fs.openSync(collectionPath, 'wx', 0o600);
    try {
      collectionStat = fs.fstatSync(file);
      fs.writeFileSync(file, JSON.stringify(collection(endpoint, nonce), null, 2) + '\n');
    } finally { fs.closeSync(file); }
    timer = setTimeout(() => { notify({ status: 'expired' }); stop('expired'); }, timeoutMs);
    notify({ status: 'waiting', collectionPath, credentialPath: target, expiresAt: new Date(Date.now() + timeoutMs).toISOString() });
    return { endpoint, nonce, target, collectionPath, done, stop };
  } catch (_) {
    await stop('failed');
    throw new Error('Could not initialize the local session receiver.');
  }
}

if (require.main === module) {
  (async () => {
    if (process.argv.length !== 2) throw new Error('This command accepts no arguments.');
    const receiver = await startReceiver({ emit: value => console.log(JSON.stringify(value)) });
    process.once('SIGINT', () => receiver.stop('cancelled'));
    process.once('SIGTERM', () => receiver.stop('cancelled'));
    const outcome = await receiver.done;
    if (outcome === 'failed') process.exitCode = 1;
  })().catch(error => { console.error(error.message); process.exitCode = 1; });
}

module.exports = { startReceiver, collection, WORK_ROOT };
