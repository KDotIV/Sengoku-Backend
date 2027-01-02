'use strict';

// Local organizer handoff only. No HTTP, provider credentials, database or queue.
const fs = require('node:fs');
const path = require('node:path');
const { isDeepStrictEqual } = require('node:util');

const sources = new Set(['tonamel', 'taiyoro', 'challonge', 'soop']);
const games = new Set([114292, 73221, 48548, 33945, 107706, 43868, 49783, 18]);
const scopes = new Set(['JP', 'KR', 'OCE', 'JP+KR', 'JP+OCE', 'KR+OCE', 'JP+KR+OCE']);
const token = /^[A-Za-z0-9_-]{1,64}$/;
const referenceFields = ['source', 'eventId', 'bracketId', 'url'];
const candidateFields = ['candidateId', 'revision', 'state', 'observedAt', 'title', 'gameId',
  'format', 'venueCountry', 'competitionScope', 'startsAt', 'endsAt', 'references'];
const maxOutput = 1024 * 1024;
const maxInput = 4 * maxOutput;
const privateDirectory = path.resolve(__dirname, '..', '.local-e2e', 'tournament-leads');

class ReviewError extends Error {}
function check(valid, message) {
  if (!valid) throw new ReviewError(message);
}
function matches(value, pattern) {
  return typeof value === 'string' && pattern.test(value);
}
function shape(value, fields) {
  check(value && typeof value === 'object' && !Array.isArray(value) &&
    Object.keys(value).length === fields.length && fields.every(key => Object.hasOwn(value, key)),
    'Missing or unexpected fields.');
}
function positiveId(value) {
  return Number.isInteger(value) && value > 0 && value <= 2147483647;
}
function utc(value) {
  check(matches(value, /^20\d\d-\d\d-\d\dT\d\d:\d\d:\d\dZ$/), 'Expected exact UTC seconds.');
  const ms = Date.parse(value);
  check(Number.isFinite(ms) && new Date(ms).toISOString() === value.slice(0, -1) + '.000Z',
    'Invalid calendar instant.');
  return ms;
}

function parseJson(text) {
  check(typeof text === 'string' && Buffer.byteLength(text) <= maxInput, 'Oversized JSON.');
  let data;
  try { data = JSON.parse(text); }
  catch { throw new ReviewError('Invalid JSON.'); }
  // JSON.parse silently accepts repeated keys. Inspect the validated string tokens,
  // including escaped property names, before trusting any permission or revision.
  const stack = [];
  for (const match of text.matchAll(/("(?:[^"\\]|\\.)*")\s*(:)?|[{}]/g)) {
    if (match[0] === '{') stack.push(new Set());
    else if (match[0] === '}') stack.pop();
    else if (match[2]) {
      const key = JSON.parse(match[1]);
      check(!stack.at(-1).has(key), 'Duplicate JSON key.');
      stack.at(-1).add(key);
    }
  }
  return data;
}

function reference(row, enabled) {
  const { source, eventId, bracketId, url } = row;
  check(enabled.has(source), 'Source disabled.');
  check(matches(bracketId, token) && typeof eventId === 'string' &&
    typeof url === 'string' && url.length <= 256, 'Invalid source identity.');
  let valid = false;
  switch (source) {
    case 'tonamel':
      valid = token.test(eventId) && url === 'https://tonamel.com/competition/' + eventId;
      break;
    case 'taiyoro':
      valid = token.test(eventId) && ['en', 'ja'].some(locale =>
        url === 'https://taiyoro.gg/' + locale + '/e/' + eventId + '/schedule');
      break;
    case 'soop':
      valid = /^[1-9][0-9]{0,63}$/.test(eventId) &&
        /^https:\/\/www\.sooplive\.com\/station\/[a-z0-9_-]{1,64}\/post\/[1-9][0-9]*$/.test(url) &&
        url.endsWith('/' + eventId);
      break;
    case 'challonge': {
      const parts = eventId.split('/');
      const community = parts.length === 2 ? parts[0] : null;
      const slug = parts.at(-1);
      valid = parts.length <= 2 && token.test(slug) &&
        !/^(?:tournaments|communities|events|users|login|register|search|dashboard|settings|api|help|privacy|terms)$/i.test(slug) &&
        (community === null || (/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(community) &&
          !['www', 'api', 'apps', 'support', 'help', 'developer', 'admin'].includes(community))) &&
        url === 'https://' + (community ? community + '.' : '') + 'challonge.com/' + slug;
      break;
    }
  }
  check(valid, 'Source reference does not match a supported event URL.');
  return { source, eventId, bracketId, url };
}

function identity(ref) {
  return [ref.source, ref.eventId, ref.bracketId].join(':');
}

function normalize(input, enabledSources = [], now = Date.now(), previous = null) {
  shape(input, ['schemaVersion', 'permissions', 'records']);
  check(input.schemaVersion === 1 && Array.isArray(input.permissions) && input.permissions.length <= 4096 &&
    Array.isArray(input.records) && input.records.length > 0 && input.records.length <= 4096,
    'Expected a complete bounded v1 review ledger.');
  check(Array.isArray(enabledSources) && enabledSources.length && enabledSources.every(s => sources.has(s)),
    'Explicit source opt-in required.');
  const enabled = new Set(enabledSources);
  check(enabled.size === enabledSources.length, 'Enable each source only once.');
  const permissions = new Map();
  for (const grant of input.permissions) {
    shape(grant, [...referenceFields, 'permissionRef', 'validFrom', 'validUntil']);
    const ref = reference(grant, enabled);
    const from = utc(grant.validFrom);
    const until = utc(grant.validUntil);
    const key = identity(ref);
    check(matches(grant.permissionRef, token) && from <= now && now < until && !permissions.has(key),
      'Permission missing, ambiguous or outside its approved interval.');
    permissions.set(key, { from, url: ref.url });
  }

  const owners = new Map();
  const latest = new Map();
  const history = new Map();
  function claim(key, id) {
    check(!owners.has(key) || owners.get(key) === id, 'Identity already belongs to another candidate.');
    owners.set(key, id);
  }
  for (const record of input.records) {
    const linked = Object.hasOwn(record ?? {}, 'startgg');
    shape(record, [...candidateFields, 'reviewRef', ...(linked ? ['startgg'] : [])]);
    const { candidateId, revision, state, observedAt, gameId, format, venueCountry, competitionScope,
      startsAt, endsAt, startgg, reviewRef } = record;
    check(matches(candidateId, /^review:[a-z0-9][a-z0-9_-]{0,63}$/) && positiveId(revision) &&
      matches(reviewRef, token) && ['reviewOnly', 'withdrawn'].includes(state), 'Invalid review identity or state.');
    const observed = utc(observedAt);
    check(observed <= now && utc(startsAt) < utc(endsAt), 'Invalid observation or time interval.');
    check(typeof record.title === 'string' && !/[\p{Cc}\p{Cs}\p{Zl}\p{Zp}\u061c\u200e\u200f\u202a-\u202e\u2066-\u2069]/u.test(record.title),
      'Unsafe title.');
    const title = record.title.normalize('NFC').trim();
    check(title.length > 0 && title.length <= 200 && games.has(gameId), 'Invalid title or unsupported game.');
    check((format === 'offline' && ['JP', 'KR'].includes(venueCountry) && competitionScope === null) ||
      (format === 'online' && venueCountry === null && (competitionScope === null || scopes.has(competitionScope))) ||
      (format === 'unknown' && venueCountry === null && competitionScope === null), 'Unverified format or geography.');
    check(Array.isArray(record.references) && record.references.length >= 1 && record.references.length <= 8,
      'Expected one to eight distinct bracket references.');
    const seen = new Set();
    const references = record.references.map(value => {
      shape(value, referenceFields);
      const ref = reference(value, enabled);
      const key = identity(ref);
      const grant = permissions.get(key);
      check(grant && grant.url === ref.url && grant.from <= observed, 'Missing matching organizer permission.');
      check(!seen.has(key), 'Repeated bracket reference.');
      seen.add(key);
      claim(key, candidateId);
      return ref;
    });
    if (linked) {
      shape(startgg, ['tournamentId', 'bracketId']);
      check(positiveId(startgg.tournamentId) && positiveId(startgg.bracketId), 'Invalid Start.gg cross-reference.');
      claim('startgg:' + startgg.bracketId, candidateId);
    }
    const next = { candidateId, revision, state, observedAt, title, gameId, format, venueCountry,
      competitionScope, startsAt, endsAt, references, ...(linked ? { startgg } : {}) };
    const prior = latest.get(candidateId);
    const key = candidateId + ':' + revision;
    if (prior?.revision === revision) {
      check(isDeepStrictEqual(history.get(key), record), 'Conflicting replay.');
      continue;
    }
    check(revision === (prior?.revision ?? 0) + 1, 'Stale or missing revision.');
    if (prior) {
      check(observedAt > prior.observedAt && gameId === prior.gameId &&
        prior.references.some(ref => seen.has(identity(ref))), 'Correction lost its original bracket, game or chronology.');
      if (prior.startgg)
        check(isDeepStrictEqual(prior.startgg, startgg), 'Cannot retarget a reviewed Start.gg bracket.');
    }
    history.set(key, record);
    latest.set(candidateId, next);
    check(latest.size <= 256, 'Too many candidates.');
  }

  // On refresh, require the whole previous ledger as an unchanged prefix.
  if (previous !== null) {
    shape(previous, ['schemaVersion', 'permissions', 'records']);
    check(previous.schemaVersion === 1 && Array.isArray(previous.records) &&
      previous.records.every((record, i) => isDeepStrictEqual(input.records[i], record)),
      'Ledger would drop or rewrite a prior review.');
  }
  const candidates = [...latest.values()].sort((a, b) => a.candidateId < b.candidateId ? -1 : 1);
  const snapshot = { schemaVersion: 1, candidates };
  check(Buffer.byteLength(JSON.stringify(snapshot)) + 1 <= maxOutput, 'Review snapshot exceeds 1 MiB.');
  return snapshot;
}

function file(name) {
  check(matches(name, /^[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}\.json$/) &&
    !/^(?:con|nul|prn|aux|com\d|lpt\d)\./i.test(name), 'Expected a simple JSON filename.');
  return path.join(privateDirectory, name);
}
function read(name) {
  const target = file(name);
  const stat = fs.lstatSync(target);
  check(stat.isFile() && stat.nlink === 1 && stat.size <= maxInput, 'Unsafe or oversized input file.');
  return parseJson(new TextDecoder('utf-8', { fatal: true }).decode(fs.readFileSync(target)));
}

function main(args) {
  const enabled = [];
  const options = new Map();
  for (let i = 0; i < args.length; i += 2) {
    const option = args[i];
    check(args[i + 1], 'Missing argument.');
    if (option === '--enable') enabled.push(args[i + 1]);
    else {
      check(['--input', '--output', '--previous'].includes(option) && !options.has(option), 'Invalid option.');
      options.set(option, args[i + 1]);
    }
  }
  const output = file(options.get('--output'));
  check(enabled.length > 0, 'No sources enabled.');
  for (const dir of [path.dirname(privateDirectory), privateDirectory]) {
    const stat = fs.lstatSync(dir);
    check(stat.isDirectory() && !stat.isSymbolicLink() && fs.realpathSync.native(dir) === dir, 'Unsafe input directory.');
  }
  const previous = options.has('--previous') ? read(options.get('--previous')) : null;
  const snapshot = normalize(read(options.get('--input')), enabled, Date.now(), previous);
  fs.writeFileSync(output, JSON.stringify(snapshot) + '\n', { flag: 'wx', mode: 0o600 });
  console.log('Private review snapshot written. Candidates ' + snapshot.candidates.length +
    ', withdrawn ' + snapshot.candidates.filter(item => item.state === 'withdrawn').length + '.');
}

module.exports = { normalize, parseJson };
if (require.main === module) {
  try { main(process.argv.slice(2)); }
  catch (error) {
    console.error(error instanceof ReviewError ? error.message : 'Private file operation failed. Check paths, encoding and output availability.');
    process.exitCode = 1;
  }
}
