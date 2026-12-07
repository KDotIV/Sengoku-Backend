// Exercises a privately supplied collection without credentials, network access or third-party dependencies.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const root = path.resolve(__dirname, '..');
const collectionPath = path.resolve(process.argv[2] || path.join(root, 'postman/Core.postman_collection.json'));
if (!fs.existsSync(collectionPath)) {
  console.error('The Postman collection is private. Supply its local path: node tests/Test-PostmanCollection.cjs <collection.json>');
  process.exit(1);
}
const collection = JSON.parse(fs.readFileSync(collectionPath));
const folder = collection.item.find(item => item.name === '35 Junes VIP sources (admin)');
const source = { key: 'synthetic-weekly', name: 'Synthetic "weekly"', kind: 'twitch', externalId: 'syntheticlocal', timeZone: 'UTC', enabled: false, windows: [], version: 1 };
const skipped = Symbol('skipped');
let checks = 0;
function check(name, action) { action(); checks++; console.log('PASS ' + name); }
function harness(overrides = {}, requestName = 'Save VIP source (admin)') {
  const env = new Map(JSON.parse(fs.readFileSync(path.join(root, 'postman/Local.postman_environment.json'))).values.map(item => [item.key, item.value]));
  Object.entries({ allowVipSourceWrites: 'true', vipSourceDocument: JSON.stringify(source), vipSourceNeedsReload: 'false', ...overrides }).forEach(([key, value]) => env.set(key, value));
  const local = new Map();
  const headers = new Map([['Cookie', 'must-not-copy'], ['Authorization', 'must-not-copy'], ['X-Junes-Admin-Key', 'must-not-send']]);
  const item = structuredClone(folder.item.find(item => item.name === requestName));
  const state = { csrfCalls: 0, skipped: false, response: source, status: 200, csrfFails: false };
  const get = key => local.has(key) ? local.get(key) : env.get(key);
  const expect = value => ({ to: { eql: expected => assert.deepEqual(value, expected), be: {
    an: type => assert.equal(Array.isArray(value) ? 'array' : typeof value, type),
    at: { most: maximum => assert.ok(value <= maximum) }, within: (min, max) => assert.ok(value >= min && value <= max)
  } } });
  const pm = {
    environment: { get: key => env.get(key), set: (key, value) => env.set(key, value), unset: key => env.delete(key) },
    variables: { get, set: (key, value) => local.set(key, value), replaceIn: text => text.replace(/\{\{([^}]+)\}\}/g, (_, key) => get(key) ?? '{{' + key + '}}') },
    execution: { skipRequest: () => { state.skipped = true; throw skipped; } },
    info: { requestName }, request: {
      method: item.request.method, url: { toString: () => item.request.url.raw },
      headers: { remove: key => headers.delete(key), upsert: pair => headers.set(pair.key, pair.value) },
      body: item.request.body ? { ...item.request.body, update(value) { this.raw = value; } } : null
    },
    sendRequest: (request, callback) => { state.csrfCalls++; assert.equal(request.url, env.get('baseUrl') + '/api/user/Csrf'); callback(null, { code: state.csrfFails ? 503 : 200, json: () => ({ requestToken: 'transient-csrf' }) }); },
    response: { get code() { return state.status; }, json: () => state.response },
    test: (_, action) => action(), expect
  };
  function run(events, listen) { for (const event of events || []) if (event.listen === listen) vm.runInNewContext(event.script.exec.join('\n'), { pm, console: { info() {}, warn() {} } }); }
  return { env, headers, state, pm, item,
    pre() { try { run(collection.event, 'prerequest'); run(item.event, 'prerequest'); } catch (error) { if (error !== skipped) throw error; } },
    post() { run(collection.event, 'test'); run(item.event, 'test'); }
  };
}
check('All collection scripts parse and environments have unique variable names', () => {
  function visit(item) { for (const event of item.event || []) new vm.Script(event.script.exec.join('\n')); for (const child of item.item || []) visit(child); }
  visit(collection);
  for (const name of ['Local', 'QA']) {
    const values = JSON.parse(fs.readFileSync(path.join(root, `postman/${name}.postman_environment.json`))).values;
    assert.equal(new Set(values.map(item => item.key)).size, values.length);
    assert.equal(values.find(item => item.key === 'allowVipSourceWrites').value, 'false');
    assert.ok(!values.some(item => /GatewayKey|X-Junes-Admin-Key/.test(item.key)));
  }
});
for (const overrides of [{ allowWrites: 'false' }, { allowVipSourceWrites: 'false' }]) check('VIP writes require both opt-ins: ' + JSON.stringify(overrides), () => {
  const h = harness(overrides); h.pre(); assert.ok(h.state.skipped); assert.equal(h.state.csrfCalls, 0);
});
check('All unsafe Provider methods acquire CSRF, including legacy and read-only POST routes', () => {
  for (const [method, route] of [['POST','/api/players/GetPlayerStandings'], ['POST','/api/organizer/CreateTravelCoOp'], ['POST','/api/events/Intake'], ['PATCH','/api/example'], ['DELETE','/api/example']]) {
    const h = harness({ allowDeletes: 'true' }); h.pm.request.method = method; h.item.request.url.raw = '{{baseUrl}}' + route; h.pm.request.body.raw = '{}'; h.pre();
    assert.ok(!h.state.skipped); assert.equal(h.state.csrfCalls, 1); assert.equal(h.headers.get('X-CSRF-TOKEN'), 'transient-csrf');
  }
});
for (const name of ['List VIP sources (admin)', 'Load selected VIP source for editing']) check('Read has no CSRF side request: ' + name, () => {
  const h = harness({}, name); h.pre(); assert.equal(h.state.csrfCalls, 0); assert.ok(!h.state.skipped);
});
check('Create always sends version zero, escapes strings and captures the accepted document', () => {
  const h = harness({ vipSourceName: source.name }, 'Create VIP source (admin)'); h.pre();
  assert.ok(!h.state.skipped); const body = JSON.parse(h.pm.request.body.raw);
  assert.equal(body.version, 0); assert.equal(body.name, source.name); assert.equal(body.enabled, false);
  assert.equal(h.env.get('vipSourceNeedsReload'), 'true'); h.state.response = { ...body, version: 1 }; h.post();
  assert.equal(JSON.parse(h.env.get('vipSourceDocument')).version, 1); assert.equal(h.env.get('vipSourceNeedsReload'), 'false');
});
check('Save uses the loaded complete document and never exports credentials or CSRF', () => {
  const h = harness(); h.pre(); assert.ok(!h.state.skipped); assert.deepEqual(JSON.parse(h.pm.request.body.raw), source);
  assert.equal(h.headers.get('X-CSRF-TOKEN'), 'transient-csrf');
  for (const name of ['Cookie', 'Authorization', 'X-Junes-Admin-Key']) assert.ok(!h.headers.has(name));
  assert.ok(![...h.env.values()].includes('transient-csrf')); h.state.response = { ...source, version: 2 }; h.post();
  assert.equal(JSON.parse(h.env.get('vipSourceDocument')).version, 2);
});
for (const [name, overrides] of [
  ['different selected key', { vipSourceKey: 'another-key' }],
  ['invalid selected key', { vipSourceKey: '../other' }],
  ['zero edit version', { vipSourceDocument: JSON.stringify({ ...source, version: 0 }) }],
  ['missing enabled', { vipSourceDocument: JSON.stringify({ ...source, enabled: undefined }) }],
  ['ambiguous previous save', { vipSourceNeedsReload: 'true' }]
]) check('Unsafe edit blocked before any call: ' + name, () => { const h = harness(overrides); h.pre(); assert.ok(h.state.skipped); assert.equal(h.state.csrfCalls, 0); });
check('CSRF failure skips the write and leaves reconciliation required', () => {
  const h = harness(); h.state.csrfFails = true; h.pre(); assert.ok(h.state.skipped); assert.equal(h.env.get('vipSourceNeedsReload'), 'true');
});
check('A write with no acknowledgement locks later edits until explicit reload', () => {
  const h = harness(); h.pre(); assert.equal(h.env.get('vipSourceNeedsReload'), 'true');
  const next = harness(Object.fromEntries(h.env)); next.pre(); assert.ok(next.state.skipped);
});
check('A successful selected load replaces the document; absent or failed loads retain no stale draft', () => {
  const good = harness({}, 'Load selected VIP source for editing'); good.pre(); assert.equal(good.env.has('vipSourceDocument'), false);
  good.state.response = [source]; good.post(); assert.equal(good.env.get('vipSourceNeedsReload'), 'false');
  for (const response of [[], [{ ...source, key: 'different' }]]) {
    const h = harness({}, 'Load selected VIP source for editing'); h.pre(); h.state.response = response;
    assert.throws(() => h.post()); assert.equal(h.env.has('vipSourceDocument'), false); assert.equal(h.env.get('vipSourceNeedsReload'), 'true');
  }
  const failed = harness({}, 'Load selected VIP source for editing'); failed.pre(); failed.state.status = 503;
  assert.throws(() => failed.post()); assert.equal(failed.env.has('vipSourceDocument'), false);
});
check('Listing never overwrites an unsaved draft', () => {
  const h = harness({}, 'List VIP sources (admin)'); h.pre(); h.state.response = [source]; h.post(); assert.equal(h.env.get('vipSourceDocument'), JSON.stringify(source));
});
console.log(`Passed ${checks} Postman collection checks.`);
