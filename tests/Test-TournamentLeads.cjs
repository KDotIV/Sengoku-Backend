'use strict';
// Synthetic records only. URLs are source identifiers and are never fetched.
const assert = require('node:assert/strict');
const { test } = require('node:test');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { normalize, parseJson } = require('../scripts/Review-TournamentLeads.cjs');
const fixture = require('./fixtures/tournament-leads-v1.json');
const [lead] = fixture.candidates;
const [tonamel, taiyoro] = lead.references;
const soop = { source: 'soop', eventId: '12345678', bracketId: 'main',
  url: 'https://www.sooplive.com/station/demo/post/12345678' };
const challonge = { source: 'challonge', eventId: 'demo/CaseA', bracketId: 'main',
  url: 'https://demo.challonge.com/CaseA' };
const sources = ['tonamel', 'taiyoro', 'soop', 'challonge'];
const now = Date.parse('2027-01-10T00:00:00Z');

function input(...candidates) {
  const references = new Map();
  for (const row of candidates) {
    for (const ref of row.references) references.set(JSON.stringify(ref), ref);
  }
  return structuredClone({
    schemaVersion: 1,
    records: candidates.map(row => ({ ...row, reviewRef: 'review-1' })),
    permissions: [...references.values()].map(ref => ({ ...ref, permissionRef: 'permit-1',
      validFrom: '2027-01-01T00:00:00Z', validUntil: '2027-02-01T00:00:00Z' }))
  });
}

function review(...rows) { return normalize(input(...rows), sources, now).candidates; }
function single(ref) { return { ...lead, references: [ref] }; }

test('each source needs explicit opt-in and exact source identity', () => {
  for (const ref of [tonamel, taiyoro, soop, challonge]) {
    const row = single(ref);
    assert.throws(() => normalize(input(row), [], now), ref.source);
    assert.throws(() => normalize(input(row), [ref.source, ref.source], now));
    assert.deepEqual(normalize(input(row), [ref.source], now).candidates, [row]);
    assert.throws(() => review(single({ ...ref, eventId: ref.eventId + '1' })));
    assert.throws(() => review(single({ ...ref, url: ref.url.replace('https:', 'http:') })));
  }
  assert.throws(() => normalize(input(lead), ['tonamel'], now));
  assert.deepEqual(normalize(input(lead), sources, now), fixture);
  assert.deepEqual(normalize(require('./fixtures/tournament-leads-input-v1.json'), sources, now), fixture);
  for (const [ref, url] of [
    [tonamel, 'https://tonamel.com/competition/demoa'],
    [tonamel, 'https://tonamel.com.example.invalid/competition/DemoA'],
    [taiyoro, 'https://taiyoro.gg/en/g/DemoCal/2027-01'],
    [soop, 'https://www.sooplive.com/station/demo/board/12345678'],
    [challonge, 'https://challonge.com/CaseA'],
    [challonge, 'https://demo.challonge.com/casea']
  ]) assert.throws(() => review(single({ ...ref, url })), url);
});

test('permissions cover every exact bracket and remain valid at review time', () => {
  for (const change of [{ eventId: 'Other' }, { bracketId: 'doubles' },
    { validFrom: '2027-01-11T00:00:00Z' }, { validUntil: '2027-01-09T00:00:00Z' }]) {
    const data = input(lead);
    Object.assign(data.permissions[0], change);
    assert.throws(() => normalize(data, sources, now), JSON.stringify(change));
  }
  const data = input(lead);
  data.permissions.pop();
  assert.throws(() => normalize(data, sources, now));
});

test('co-references share one candidate while separate siblings retain distinct owners', () => {
  const sibling = { ...single({ ...tonamel, bracketId: 'doubles' }), candidateId: 'review:jp-b' };
  assert.deepEqual(review(lead, sibling), [lead, sibling]);
  assert.throws(() => review(lead, { ...sibling, references: [tonamel] }));
  assert.throws(() => review({ ...lead, references: [tonamel, tonamel] }));
  assert.throws(() => review(lead, { ...sibling, candidateId: lead.candidateId }));
});

test('identical replay is idempotent, corrections and withdrawals need fresh evidence', () => {
  const correction = { ...lead, revision: 2, observedAt: '2027-01-03T00:00:00Z',
    title: '架空大会 決勝', startsAt: '2027-01-09T05:00:00Z', endsAt: '2027-01-09T07:00:00Z' };
  const withdrawal = { ...correction, revision: 3, observedAt: '2027-01-04T00:00:00Z', state: 'withdrawn' };
  assert.deepEqual(review(lead, structuredClone(lead)), [lead]);
  assert.deepEqual(review(lead, correction), [correction]);
  assert.deepEqual(review(lead, correction, withdrawal), [withdrawal]);
  const missing = { ...lead };
  delete missing.revision;
  assert.throws(() => review(missing));
  assert.throws(() => review(lead, correction, lead));
  for (const change of [{ revision: 1 }, { observedAt: lead.observedAt },
    { gameId: 43868 }, { references: [soop] }]) {
    assert.throws(() => review(lead, { ...correction, ...change }), JSON.stringify(change));
  }
});

test('reject duplicate JSON keys, private fields, unsupported counts and invalid evidence', () => {
  assert.deepEqual(parseJson(JSON.stringify(fixture)), fixture);
  assert.throws(() => parseJson('{"a":1,"a":2}'));
  assert.throws(() => parseJson('{"rows":[{"eventId":"A","event\\u0049d":"B"}]}'));
  const native = 'ガイド大会';
  assert.equal(review({ ...lead, title: '  ' + native.normalize('NFD') + '  ' })[0].title, native);
  for (const change of [{ title: 'A\u202eB' }, { title: 'A\u0000B' }, { privateNotes: 'private' },
    { capacity: 256 }, { entrants: 256 }, { state: 'approved' }, { gameId: 999999 },
    { startsAt: '2027-02-29T04:00:00Z', endsAt: '2027-03-01T06:00:00Z' }, { endsAt: lead.startsAt },
    { observedAt: '1999-12-31T23:59:59Z' }, { observedAt: '2027-01-02T09:00:00+09:00' },
    { endsAt: '2100-01-01T00:00:00Z' }, { startsAt: '2027-01-09T04:00:00.123Z' },
    { venueCountry: 'US' }, { venueCountry: null }, { format: 'hybrid' }, { competitionScope: 'JP' },
    { format: 'unknown' }, { format: 'online', venueCountry: null, competitionScope: 'JP+US' },
    { candidateId: 'startgg:123' }, { startgg: { tournamentId: 123 } },
    { startgg: { tournamentId: 123, bracketId: 0 } },
    { startgg: { tournamentId: 'DemoA', bracketId: 456 } }]) {
    assert.throws(() => review({ ...lead, ...change }), JSON.stringify(change));
  }
  for (const competitionScope of [null, 'JP', 'KR', 'OCE', 'JP+KR', 'JP+OCE', 'KR+OCE', 'JP+KR+OCE']) {
    const online = { ...lead, format: 'online', venueCountry: null, competitionScope };
    assert.deepEqual(review(online), [online]);
  }
  const unknown = { ...lead, format: 'unknown', venueCountry: null };
  assert.deepEqual(review(unknown), [unknown]);
  const linked = { ...lead, venueCountry: 'KR', startgg: { tournamentId: 123, bracketId: 456 } };
  assert.deepEqual(review(linked), [linked]);
});

test('full snapshots preserve reviewed links and previous ledger records', () => {
  const original = { ...lead, startgg: { tournamentId: 12, bracketId: 99 } };
  const update = { ...original, revision: 2, observedAt: '2027-01-03T00:00:00Z', state: 'withdrawn' };
  const other = { ...single(soop), candidateId: 'review:other' };
  assert.throws(() => review(original, update, { ...other, startgg: { tournamentId: 13, bracketId: 99 } }));
  assert.throws(() => review(original, { ...update, startgg: { tournamentId: 13, bracketId: 99 } }));
  const prior = input(original);
  assert.deepEqual(normalize(input(original, update), sources, now, prior).candidates, [update]);
  assert.throws(() => normalize(input(other), sources, now, prior));
  assert.throws(() => normalize(input({ ...original, title: 'replacement' }), sources, now, prior));
  assert.throws(() => review({ ...lead, references: Array(9).fill(tonamel) }));
  assert.throws(() => review({ ...lead, title: 'x'.repeat(201) }));
  const many = Array.from({ length: 257 }, (_, index) => ({
    ...single({ ...soop, bracketId: 'session' + index }), candidateId: 'review:session' + index
  }));
  assert.equal(review(...many.slice(0, 256)).length, 256);
  assert.throws(() => review(...many));
});

test('CLI is private, explicit, non-overwriting and never prints review contents', () => {
  const root = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'sengoku-leads-')));
  const privateRoot = path.join(root, '.local-e2e', 'tournament-leads');
  const script = path.join(root, 'scripts', 'Review-TournamentLeads.cjs');
  const ledger = path.join(privateRoot, 'ledger.json');
  const snapshot = path.join(privateRoot, 'snapshot.json');
  fs.mkdirSync(privateRoot, { recursive: true });
  fs.mkdirSync(path.dirname(script));
  try {
    fs.copyFileSync(require.resolve('../scripts/Review-TournamentLeads.cjs'), script);
    const data = input({ ...lead, observedAt: '2020-02-01T00:00:00Z' });
    for (const permission of data.permissions) {
      permission.validFrom = '2020-01-01T00:00:00Z';
      permission.validUntil = '2099-02-01T00:00:00Z';
    }
    fs.writeFileSync(ledger, JSON.stringify(data), { flag: 'wx' });
    const run = (...args) => {
      const result = spawnSync(process.execPath, [script, ...args], { cwd: root, encoding: 'utf8', windowsHide: true });
      assert.doesNotMatch(result.stdout + result.stderr, /review:jp-a|架空大会|permit-1|DemoA|review-1/);
      return result.status;
    };
    const files = ['--input', 'ledger.json', '--output', 'snapshot.json'];
    const options = ['--enable', 'tonamel', '--enable', 'taiyoro'];
    assert.equal(run(...files), 1);
    assert.equal(run('--input', '../ledger.json', '--output', 'snapshot.json', ...options), 1);
    assert.equal(run('--input', 'ledger.json', '--output', '../attempt.json', ...options), 1);
    assert.ok(!fs.existsSync(snapshot));
    assert.equal(run(...files, ...options), 0);
    const bytes = fs.readFileSync(snapshot, 'utf8');
    assert.deepEqual(JSON.parse(bytes), { schemaVersion: 1, candidates: [{ ...lead, observedAt: data.records[0].observedAt }] });
    assert.equal(run(...files, ...options), 1);
    assert.equal(fs.readFileSync(snapshot, 'utf8'), bytes);
  } finally {
    for (const owned of [script, ledger, snapshot]) if (fs.existsSync(owned)) fs.unlinkSync(owned);
    for (const owned of [privateRoot, path.dirname(privateRoot), path.dirname(script), root]) fs.rmdirSync(owned);
  }
});
