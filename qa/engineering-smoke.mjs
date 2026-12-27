// Disposable engineering API smoke. Never run against production, never contact a remote.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import http from 'node:http';
import { fileURLToPath } from 'node:url';

const [baseArg, mode, fixtureArg, expectedRemote] = process.argv.slice(2);
assert(baseArg && mode, 'Usage: node qa/engineering-smoke.mjs <isolated-base-url> <empty|invalid|match-unborn|match-ready|match-dirty|mismatch|unavailable|blocked-config> [fixture-path] [configured-remote]');
const base = new URL(baseArg);
assert.equal(base.protocol, 'http:');
assert.equal(base.hostname, '127.0.0.1');
assert(base.port && base.port !== '5187', 'Production port is forbidden');
assert.equal(base.pathname, '/');
assert(!base.username && !base.password && !base.search && !base.hash);
assert(['empty', 'invalid', 'match-unborn', 'match-ready', 'match-dirty', 'mismatch', 'unavailable', 'blocked-config'].includes(mode));
const id = 'qa-project';
const marker = 'ENGINEERING_QA_SECRET_NOT_FOR_RESPONSE';
const endpoint = '/api/engineering/projects';
const preflight = `${endpoint}/${id}/preflight`;

async function req(route, { method = 'GET', body, headers = {} } = {}) {
  const response = await fetch(new URL(route, base), {
    method,
    headers: { Origin: base.origin, 'Sec-Fetch-Site': 'same-origin',
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' }), ...headers },
    ...(body === undefined ? {} : { body: JSON.stringify(body) }),
    redirect: 'error', signal: AbortSignal.timeout(35000)
  });
  const text = await response.text();
  assert(!text.includes(marker), 'Internal sentinel leaked to HTTP response');
  let data = null;
  try { data = JSON.parse(text); } catch { /* Framework-generated 403/404/405 can be plain text. */ }
  return { status: response.status, data, cacheControl: response.headers.get('cache-control') ?? '' };
}
function status(result, expected, label) {
  assert.equal(result.status, expected, label);
  if (![403, 415].includes(expected)) assert(/\bno-store\b/i.test(result.cacheControl ?? ''), 'Engineering response must not be cached');
  return result.data;
}
async function nonLocalHostRequest() {
  // Fetch implementations may silently replace the forbidden Host header.
  // Send a raw local HTTP request to check the actual server-side Host gate.
  return new Promise((resolve, reject) => {
    const r = http.request({ host: base.hostname, port: base.port, path: endpoint, method: 'GET',
      headers: { Host: 'example.invalid' }, timeout: 5000 }, resp => {
      resp.setEncoding('utf8');
      let text = '';
      resp.on('data', chunk => { text += chunk; });
      resp.on('end', () => {
        if (text.includes(marker)) reject(new Error('Internal sentinel leaked to HTTP response'));
        else resolve({ status: resp.statusCode });
      });
      resp.on('error', reject);
    });
    r.on('error', reject);
    r.on('timeout', () => r.destroy(new Error('Host gate test timed out')));
    r.end();
  });
}

// All sensitive fixture-byte reads are restricted to QA's own disposable directory.
// Do not hash/read the working office repository or its production data.
const qaDir = path.dirname(fileURLToPath(import.meta.url));
function normalized(s) { return process.platform === 'win32' ? s.toLowerCase() : s; }
function isChild(root, child) {
  const rel = path.relative(normalized(root), normalized(child));
  return rel && rel !== '..' && !rel.startsWith(`..${path.sep}`) && !path.isAbsolute(rel);
}
function fixturePath() {
  assert(fixtureArg, 'Registered modes require a disposable fixture path');
  const runs = fs.realpathSync(path.join(qaDir, '.runs'));
  const fixture = fs.realpathSync(fixtureArg);
  assert(isChild(runs, fixture), 'Only fixtures inside qa/.runs are allowed; do not point the test at a real project');
  return fixture;
}
function treeWitness(root) {
  const items = [];
  function visit(directory) {
    for (const name of fs.readdirSync(directory).sort()) {
      const p = path.join(directory, name), s = fs.lstatSync(p);
      assert(!s.isSymbolicLink(), 'QA fixture must not contain symlinks/junctions');
      if (s.isDirectory()) {
        items.push([path.relative(root, p), 'directory', s.mtimeMs]);
        visit(p);
      } else {
        assert(s.isFile(), 'Unexpected fixture object');
        items.push([path.relative(root, p), 'file', s.mtimeMs, s.size, crypto.createHash('sha256').update(fs.readFileSync(p)).digest('hex')]);
      }
    }
  }
  visit(root);
  return items;
}

const foreign = { Origin: 'https://example.invalid', 'Sec-Fetch-Site': 'cross-site' };
status(await req(endpoint, { headers: foreign }), 403, 'Foreign GET could disclose local project data');
status(await nonLocalHostRequest(), 403, 'Non-local Host on GET must be rejected');
status(await req(preflight, { method: 'POST', body: {}, headers: foreign }), 403, 'Foreign POST preflight must be rejected');
status(await req(preflight, { method: 'POST', body: {}, headers: { 'Content-Type': 'text/plain' } }), 415, 'POST must require JSON');
// No write capability is included in this release. Use this route check before any success assertions.
for (const name of ['commit', 'push', 'branch', 'add']) {
  const result = await req(`${endpoint}/${id}/${name}`, { method: 'POST', body: {} });
  assert([404, 405].includes(result.status), `Unexpected mutating route: ${name}`);
}
console.log('PASS same-origin/loopback + JSON gates; no Git mutation API routes');

if (mode === 'invalid') {
  status(await req(endpoint), 503, 'Unsafe configuration must fail closed');
  status(await req(preflight, { method: 'POST', body: {} }), 503, 'No preflight on invalid configuration');
  console.log('PASS invalid registry fails closed without leaking configuration marker');
} else if (mode === 'empty') {
  assert.deepEqual(status(await req(endpoint), 200, 'Empty registry GET'), []);
  status(await req(preflight, { method: 'POST', body: {} }), 404, 'No access to an unregistered project');
  console.log('PASS default empty allowlist denies arbitrary projects');
} else {
  assert(expectedRemote, 'Registered modes require the authorized remote as an explicit expected value');
  const fixture = fixturePath(), before = treeWitness(fixture);
  const projects = status(await req(endpoint), 200, 'Registered project GET');
  assert(Array.isArray(projects));
  assert.equal(projects.length, 1);
  const registered = projects[0];
  assert.equal(registered.id, id);
  assert.equal(registered.name, 'QA synthetic project');
  assert.equal(normalized(fs.realpathSync(registered.repositoryPath)), normalized(fixture));
  assert.equal(registered.remoteUrl, expectedRemote);
  assert.equal(registered.baseBranch, 'main');
  status(await req(`${endpoint}/not-authorized/preflight`, { method: 'POST', body: {} }), 404, 'Preflight must refuse an unknown project');
  const result = status(await req(preflight, { method: 'POST', body: {} }), 200, 'Registered preflight');
  assert(result && typeof result.message === 'string' && result.message.length > 0);
  assert.equal(result.projectId, id);
  if (mode === 'mismatch') {
    assert.equal(result.state, 'blocked');
    assert.equal(result.available, false);
    assert.equal(result.repositoryRootMatches, true);
    assert.equal(result.remoteMatches, false);
  } else if (mode === 'unavailable') {
    assert.equal(result.state, 'unavailable');
    assert.equal(result.available, false);
  } else if (mode === 'blocked-config') {
    assert.equal(result.state, 'blocked');
    assert.equal(result.available, false);
  } else {
    assert.equal(result.available, true);
    assert.equal(result.repositoryRootMatches, true);
    assert.equal(result.remoteMatches, true);
    assert.equal(result.branch, 'main');
    if (mode === 'match-unborn') {
      assert.equal(result.state, 'unborn');
      assert.equal(result.head, null);
    } else {
      assert.equal(result.state, 'ready');
      assert.match(result.head, /^(?:[a-f0-9]{40}|[a-f0-9]{64})$/);
      assert.equal(result.isClean, mode === 'match-ready');
    }
  }
  // The endpoint may reject extra properties, or ignore them. It must never use them
  // to switch the configured directory/remote (the marker is deliberately non-executable).
  const override = await req(preflight, { method: 'POST', body: {
    repositoryPath: marker, remoteUrl: marker, gitExecutable: marker
  } });
  if (override.status === 200) {
    assert.equal(override.data.projectId, result.projectId);
    assert.equal(override.data.state, result.state);
    assert.equal(override.data.remoteMatches, result.remoteMatches);
    assert.equal(override.data.head, result.head);
  } else assert.equal(override.status, 400, 'Only malformed body rejection or safe ignore are permitted');
  assert.deepEqual(treeWitness(fixture), before, 'Read-only preflight modified the repository or .git');
  console.log(`PASS ${mode}: authorized project and read-only preflight, no path overrides, no fixture byte/mtime changes`);
}
