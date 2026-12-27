// Windows, normal user session. Source repository is inspected read-only. All
// Git writes are to new synthetic directories under qa/.runs. No remote write.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';

const args = process.argv.slice(2);
if (args.length > 1 || (args.length === 1 && args[0] !== '--probe-github')) throw Error('Use no arguments, or --probe-github (read-only network consent).');
if (process.platform !== 'win32') throw Error('This acceptance targets the normal Windows user session.');
const probe = args.includes('--probe-github');
const qa = path.dirname(fileURLToPath(import.meta.url));
const repo = path.dirname(qa);
const remote = 'git@github.com:PlatonovLex/virtual-office.git';
const baseBranch = 'main';
const branchRef = 'refs/heads/main';
const result = { baseline: { state: 'not-run' }, syntheticClone: { state: 'not-run' }, githubRead: { state: probe ? 'not-run' : 'not-requested' }, remoteWrite: 'not-tested' };

// Reject aliases/junctions; never perform writes via a redirected QA directory.
function ordinary(target, kind) {
  try {
    let current = path.resolve(target);
    const first = fs.lstatSync(current);
    if (kind === 'file' ? !first.isFile() : !first.isDirectory()) return false;
    while (true) {
      if (fs.lstatSync(current).isSymbolicLink()) return false;
      const parent = path.dirname(current);
      if (parent === current) return true;
      current = parent;
    }
  } catch { return false; }
}
if (!ordinary(repo, 'directory') || !ordinary(qa, 'directory')) throw Error('Project path is unavailable or redirected.');
const runs = path.join(qa, '.runs');
fs.mkdirSync(runs, { recursive: true });
if (!ordinary(runs, 'directory')) throw Error('QA directory is unavailable or redirected.');
const run = path.join(runs, 'github-readiness-' + randomUUID());
fs.mkdirSync(run, { recursive: false });
assert(ordinary(run, 'directory'));
const git = [process.env.ProgramFiles, process.env['ProgramFiles(x86)']]
  .filter(Boolean).map(p => path.join(p, 'Git', 'cmd', 'git.exe')).find(p => ordinary(p, 'file'));

const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^GIT_/i.test(key)));
Object.assign(env, {
  GIT_CONFIG_NOSYSTEM: '1', GIT_CONFIG_GLOBAL: 'NUL', GIT_ATTR_NOSYSTEM: '1',
  GIT_TERMINAL_PROMPT: '0', GCM_INTERACTIVE: 'Never', GIT_OPTIONAL_LOCKS: '0',
  GIT_NO_LAZY_FETCH: '1', GIT_ALLOW_PROTOCOL: 'file',
});
const fixed = ['--no-pager', '--no-optional-locks', '-c', 'core.hooksPath=NUL', '-c', 'core.fsmonitor=false',
  '-c', 'submodule.recurse=false', '-c', 'status.submoduleSummary=false'];

function command(step, location, argv, options = {}) {
  if (!git) throw Error('git-not-found');
  const r = spawnSync(git, [...fixed, ...(location ? ['-C', location] : []), ...argv], {
    cwd: run, windowsHide: true, input: '', encoding: 'utf8', maxBuffer: 1024 * 1024,
    timeout: 40000, env: options.env ?? env,
  });
  // Do not write raw git/SSH stderr to logs: it can include local paths,
  // usernames, auth messages or repository config. No prompts nor retries.
  if (r.error || !(options.codes ?? [0]).includes(r.status)) {
    const mode = r.error?.code === 'ETIMEDOUT' ? 'timeout' : 'failed';
    throw Error(`${step}-${mode}`);
  }
  return { output: r.stdout ?? '', code: r.status };
}
function singleLine(output) {
  const value = output.replace(/\r?\n$/, '');
  if (!value || /[\u0000-\u001f\u007f]/.test(value)) throw Error('invalid-git-output');
  return value;
}
function oid(output) {
  const value = singleLine(output);
  if (!/^[0-9a-f]{40}(?:[0-9a-f]{24})?$/.test(value)) throw Error('invalid-object-id');
  return value;
}
function safeSourceConfig() {
  const metadata = path.join(repo, '.git'), config = path.join(metadata, 'config');
  if (!ordinary(metadata, 'directory') || !ordinary(config, 'file')) throw Error('invalid-source-metadata');
  const output = command('inspect-source-config', null, ['config', '--file', config, '--no-includes', '--null', '--list']).output;
  if (output && !output.endsWith('\0')) throw Error('malformed-source-config');
  for (const entry of output.split('\0').filter(Boolean)) {
    const [rawKey] = entry.split('\n', 1), key = rawKey.toLowerCase();
    if (!key || /[\u0000-\u001f\u007f]/.test(key) || /^(include\.|includeif\.|filter\.|url\.)/.test(key) ||
        (key.startsWith('extensions.') && key !== 'extensions.objectformat') ||
        ['core.worktree', 'core.fsmonitor', 'core.attributesfile', 'core.excludesfile', 'diff.external'].includes(key) ||
        (/^diff\./.test(key) && /\.(command|textconv)$/.test(key)) ||
        (/^remote\./.test(key) && /\.(promisor|partialclonefilter)$/.test(key))) throw Error('unsafe-source-config');
  }
}
function baseline() {
  safeSourceConfig();
  if (singleLine(command('origin-fetch', repo, ['remote', 'get-url', '--all', 'origin']).output) !== remote ||
      singleLine(command('origin-push', repo, ['remote', 'get-url', '--push', '--all', 'origin']).output) !== remote) throw Error('unexpected-origin');
  const localBase = oid(command('base-ref', repo, ['rev-parse', '--verify', branchRef + '^{commit}']).output);
  const branch = singleLine(command('current-branch', repo, ['symbolic-ref', '--short', 'HEAD']).output);
  const localHead = oid(command('local-head', repo, ['rev-parse', '--verify', 'HEAD^{commit}']).output);
  const trackingResult = command('tracking-ref', repo, ['rev-parse', '--verify', '--quiet', 'refs/remotes/origin/main^{commit}'], { codes: [0, 1] });
  const tracking = trackingResult.code === 0 ? oid(trackingResult.output) : null;
  const clean = command('source-status', repo, ['status', '--porcelain=v1', '-z', '--ignore-submodules=all', '--untracked-files=normal']).output.length === 0;
  result.baseline = { state: 'pass', branch, localHead, localBase, tracking, clean,
    baselineReady: clean && branch === baseBranch && localHead === localBase,
    remoteParity: 'not-proven-by-local-tracking-ref' };
  console.log('PASS local Git origin and committed main checked (source read-only).');
  if (!result.baseline.baselineReady) console.warn('BLOCKED for current-source parity: the workspace would use committed main only. Do not treat dirty/other-branch files as already on GitHub.');
}
function syntheticClone() {
  const source = path.join(run, 'synthetic-source'), target = path.join(run, 'synthetic-workspace');
  fs.mkdirSync(source);
  fs.mkdirSync(target);
  command('fixture-init', source, ['init', '--template=', '-b', baseBranch]);
  fs.writeFileSync(path.join(source, 'README.txt'), 'Committed base only\n');
  command('fixture-add', source, ['add', '--', 'README.txt']);
  command('fixture-commit', source, ['-c', 'user.name=Virtual Office QA', '-c', 'user.email=qa@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-m', 'Synthetic main']);
  const pinned = oid(command('fixture-base', source, ['rev-parse', '--verify', branchRef]).output);
  command('alternate-branch', source, ['switch', '-c', 'qa-other']);
  fs.writeFileSync(path.join(source, 'alternate.txt'), 'Alternate committed file\n');
  command('alternate-add', source, ['add', '--', 'alternate.txt']);
  command('alternate-commit', source, ['-c', 'user.name=Virtual Office QA', '-c', 'user.email=qa@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-m', 'Synthetic alternate']);
  const sourceHead = oid(command('synthetic-head', source, ['rev-parse', '--verify', 'HEAD']).output);
  fs.appendFileSync(path.join(source, 'README.txt'), 'Dirty source changes\n');
  fs.writeFileSync(path.join(source, 'untracked.txt'), 'Never cloned\n');
  const sourceText = fs.readFileSync(path.join(source, 'README.txt'), 'utf8');
  const sourceStatus = command('synthetic-status-before', source, ['status', '--porcelain=v1', '-z']).output;

  // Same local-copy pattern as the service gateway. A denial fails closed;
  // no fallback shell, permissions change or retry.
  command('clone', null, ['clone', '--local', '--no-hardlinks', '--no-checkout', '--single-branch', '--branch', baseBranch,
    '--no-tags', '--no-recurse-submodules', '--template=', '--', source, target]);
  assert.equal(oid(command('clone-pinned', target, ['rev-parse', '--verify', 'HEAD']).output), pinned);
  command('clone-checkout', target, ['switch', '--no-track', '-c', 'vo/task-qa', pinned]);
  assert.equal(singleLine(command('clone-branch', target, ['symbolic-ref', '--short', 'HEAD']).output), 'vo/task-qa');
  assert.equal(fs.readFileSync(path.join(target, 'README.txt'), 'utf8').replace(/\r\n/g, '\n'), 'Committed base only\n');
  assert(!fs.existsSync(path.join(target, 'untracked.txt')) && !fs.existsSync(path.join(target, 'alternate.txt')));
  fs.appendFileSync(path.join(target, 'README.txt'), 'Independent work\n');
  assert.equal(fs.readFileSync(path.join(source, 'README.txt'), 'utf8'), sourceText);
  assert.equal(oid(command('source-head-after', source, ['rev-parse', '--verify', 'HEAD']).output), sourceHead);
  assert.equal(oid(command('source-base-after', source, ['rev-parse', '--verify', branchRef]).output), pinned);
  assert.equal(command('synthetic-status-after', source, ['status', '--porcelain=v1', '-z']).output, sourceStatus);
  result.syntheticClone = { state: 'pass', pinnedBase: pinned, branch: 'vo/task-qa', uncommittedSourceExcluded: true, sourcePreserved: true };
  console.log('PASS synthetic native Git clone, pinned main, independent checkout, source unchanged. Not an API/workspace or push acceptance.');
}
function githubRead() {
  if (result.baseline.state !== 'pass') throw Error('origin-not-confirmed');
  const ssh = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'OpenSSH', 'ssh.exe');
  if (!ordinary(ssh, 'file') || /["\r\n]/.test(ssh)) throw Error('system-ssh-unavailable');
  // No prompts, new host-key trust or custom SSH config. Standard installed
  // user keys/agent may authenticate; no private key/token is opened by us.
  // Explicit read-only Git transport on the fixed repository, outside source.
  const remoteEnv = { ...env, GIT_ALLOW_PROTOCOL: 'ssh', GIT_SSH_VARIANT: 'ssh',
    GIT_SSH_COMMAND: `"${ssh.replaceAll('\\', '/')}" -F NUL -o BatchMode=yes -o StrictHostKeyChecking=yes -o UpdateHostKeys=no -o ConnectTimeout=10 -o ServerAliveInterval=5 -o ServerAliveCountMax=2` };
  const r = command('github-ls-remote', null, ['ls-remote', '--exit-code', '--refs', '--', remote, branchRef], { env: remoteEnv });
  const match = /^([0-9a-f]{40}(?:[0-9a-f]{24})?)\trefs\/heads\/main\r?\n?$/.exec(r.output);
  if (!match) throw Error('unexpected-remote-main');
  result.githubRead = { state: 'pass', remoteMain: match[1], equalLocalBase: result.baseline.localBase === match[1] };
  console.log(`PASS GitHub read-only main query; local committed main ${result.githubRead.equalLocalBase ? 'matches' : 'DIFFERS from'} remote. Push/branch rules NOT tested.`);
}
function check(name, action) {
  try { action(); } catch (error) {
    // Caller receives a bounded opaque reason, not raw commands, config or
    // assertion actual/expected (which can include local filesystem data).
    const reason = error?.code === 'ERR_ASSERTION' ? 'assertion-failed' : (/^[a-z0-9-]{1,80}$/.test(error?.message ?? '') ? error.message : 'unexpected-failure');
    result[name] = { state: 'blocked', reason };
    console.warn(`BLOCKED ${name}: ${reason}. No retries or permission changes.`);
  }
}
check('baseline', baseline);
check('syntheticClone', syntheticClone);
if (probe) check('githubRead', githubRead);
else console.log('SKIP GitHub network check (not requested).');
fs.writeFileSync(path.join(run, 'readiness.json'), JSON.stringify(result, null, 2) + '\n', { flag: 'wx' });
console.log(`QA evidence: ${run}`);
console.log('No production database writes, provider calls, GitHub writes, or source commits.');
if (result.baseline.state !== 'pass' || result.syntheticClone.state !== 'pass' || (probe && result.githubRead.state !== 'pass')) process.exitCode = 1;
else if (!result.baseline.baselineReady || (probe && !result.githubRead.equalLocalBase)) {
  console.warn('NOT READY: the current source baseline has not been verified as clean and aligned.');
  process.exitCode = 2;
} else if (!probe) {
  console.warn('PARTIAL: local checks passed, but GitHub remote access/parity was not requested.');
  process.exitCode = 3;
} else console.log('READY for local workspace preparation: clean local baseline matches GitHub and synthetic clone passed. Remote write remains untested.');
