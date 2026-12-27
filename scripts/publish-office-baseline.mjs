// One-time operator action, not a service or model command. Default requires an interactive
// confirmation before network access, staging, commit and non-force push. --preview is read-only.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';
import { createInterface } from 'node:readline/promises';
import { createHash } from 'node:crypto';

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const remote = 'git@github.com:PlatonovLex/virtual-office.git';
const branch = 'main';
const args = process.argv.slice(2);
if (args.length > 1 || (args.length === 1 && args[0] !== '--preview')) throw new Error('Use no arguments or --preview.');
const preview = args.includes('--preview');
if (process.platform !== 'win32') throw new Error('Run in the normal Windows user session.');
const git = [process.env.ProgramFiles, process.env['ProgramFiles(x86)']].filter(Boolean)
  .map(p => path.join(p, 'Git', 'cmd', 'git.exe')).find(p => fs.existsSync(p) && fs.statSync(p).isFile());
if (!git) throw new Error('Trusted installed Git executable not found.');
const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^GIT_/i.test(k)));
Object.assign(env, { GIT_TERMINAL_PROMPT: '0', GCM_INTERACTIVE: 'Never', GIT_OPTIONAL_LOCKS: '0' });
const fail = message => { throw new Error(message); };
function run(argv, { inherit = false, timeout = 60000 } = {}) {
  // Use the same noninteractive, existing-user-key SSH path proven by readiness.
  // Never accept a new host key or prompt for a private credential.
  let commandEnv = env;
  if (argv[0] === 'ls-remote' || argv[0] === 'push') {
    const ssh = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'OpenSSH', 'ssh.exe');
    if (!fs.existsSync(ssh) || !fs.statSync(ssh).isFile() || /["\r\n]/.test(ssh)) fail('System OpenSSH unavailable.');
    commandEnv = { ...env, GIT_ALLOW_PROTOCOL: 'ssh', GIT_SSH_VARIANT: 'ssh',
      GIT_SSH_COMMAND: `"${ssh.replaceAll('\\', '/')}" -F NUL -o BatchMode=yes -o StrictHostKeyChecking=yes -o UpdateHostKeys=no -o ConnectTimeout=10 -o ServerAliveInterval=5 -o ServerAliveCountMax=2` };
  }
  const result = spawnSync(git, ['-C', root, ...argv], { cwd: root, env: commandEnv, encoding: 'utf8', timeout,
    stdio: inherit ? 'inherit' : ['ignore', 'pipe', 'pipe'], maxBuffer: 4 * 1024 * 1024, windowsHide: !inherit });
  if (result.error || result.status !== 0) fail(`Git ${argv[0]} failed. Stop; no automatic retry or reset.`);
  return result.stdout ?? '';
}
const oid = value => /^[a-f0-9]{40}(?:[a-f0-9]{24})?$/.test(value);
const samePath = (a, b) => path.resolve(a).toLowerCase() === path.resolve(b).toLowerCase();
const lines = value => value.trimEnd().split(/\r?\n/);
const head = () => { const h = run(['rev-parse', '--verify', 'HEAD^{commit}']).trim(); if (!oid(h)) fail('Invalid HEAD.'); return h; };
function fixedRepository() {
  if (!samePath(run(['rev-parse', '--show-toplevel']).trim(), root)) fail('The working directory is not the expected repository.');
  if (run(['symbolic-ref', '--short', 'HEAD']).trim() !== branch) fail('Switch to main manually; this script will not switch branches.');
  for (const flags of [[], ['--push']]) {
    const urls = lines(run(['remote', 'get-url', ...flags, '--all', 'origin']));
    if (urls.length !== 1 || urls[0] !== remote) fail('Unexpected origin. No changes made.');
  }
  for (const marker of ['MERGE_HEAD', 'CHERRY_PICK_HEAD', 'REVERT_HEAD', 'rebase-merge', 'rebase-apply']) {
    const gitPath = run(['rev-parse', '--git-path', marker]).trim();
    if (fs.existsSync(path.resolve(root, gitPath))) fail('Another Git operation is in progress.');
  }
}
const topFiles = new Set(['.gitignore','AGENTS.md','README.md','global.json','preview.mjs']);
const dirs = new Set(['backend','docs','frontend','qa','scripts','tests']);
const extensions = /\.(?:cs|csproj|sql|py|js|mjs|css|html|md|ps1|cmd|json|svg|txt|gitignore)$/i;
const forbiddenPart = /^(?:\.git|data|artifacts|\.runs|\.codex|\.claude|\.aws|bin|obj|node_modules|coverage|\.dotnet-home|\.packages|\.env(?:\..*)?|auth\.json|\.credentials\.json|credentials\.json|secrets\.json|.*\.local\.json)$/i;
const obviousSecret = /-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|\bgh[pousr]_[A-Za-z0-9]{24,}|\bgithub_pat_[A-Za-z0-9_]{25,}|\bsk-(?:proj|ant)-[A-Za-z0-9_-]{30,}|\bxox[baprs]-[A-Za-z0-9-]{24,}/;
function ordinaryFile(relative) {
  const parts = relative.split('/');
  if (parts.some(p => !p || p === '.' || p === '..' || forbiddenPart.test(p)) || /[\u0000-\u001f\u007f\\:]/.test(relative)) return false;
  const allowed = parts.length === 1 ? topFiles.has(relative) || /^(?:Start|Restart|Login|Setup|Test|Publish|Prepare)-[A-Za-z0-9-]+\.cmd$/.test(relative)
    : dirs.has(parts[0]) && (extensions.test(relative) || parts.at(-1) === '.gitignore');
  if (!allowed) return false;
  let target = root;
  for (let i = 0; i < parts.length; i++) {
    target = path.join(target, parts[i]);
    if (!fs.existsSync(target)) return i === parts.length - 1; // a tracked deletion
    const st = fs.lstatSync(target);
    if (st.isSymbolicLink() || (i === parts.length - 1 ? !st.isFile() : !st.isDirectory())) return false;
  }
  const st = fs.statSync(target);
  if (st.size > 2 * 1024 * 1024) return false;
  return !obviousSecret.test(fs.readFileSync(target, 'utf8'));
}
function changes() {
  const entries = run(['status', '--porcelain=v1', '-z', '--untracked-files=all']).split('\0').filter(Boolean);
  const paths = [];
  for (const item of entries) {
    const status = item.slice(0, 2), name = item.slice(3);
    if (![' M', ' D', '??'].includes(status) || item[2] !== ' ' || !ordinaryFile(name))
      fail(`Stopped: unexpected/staged/unsafe change (${JSON.stringify(name)}). Review Git status manually (no file content was printed).`);
    paths.push(name);
  }
  if (new Set(paths).size !== paths.length) fail('Duplicate changes.');
  return paths.sort();
}
const sameList = (a, b) => JSON.stringify(a) === JSON.stringify(b);
const contentFingerprint = files => files.map(p => {
  const target = path.join(root, p);
  return fs.existsSync(target) ? createHash('sha256').update(fs.readFileSync(target)).digest('hex') : 'deleted';
});
function remoteHead() {
  const output = run(['ls-remote', '--exit-code', '--heads', 'origin', 'refs/heads/main']).trim();
  const match = /^([a-f0-9]{40}(?:[a-f0-9]{24})?)\trefs\/heads\/main$/.exec(output);
  if (!match) fail('Remote main could not be confirmed.');
  return match[1];
}

try {
  fixedRepository();
  const initial = head(), files = changes(), fingerprints = contentFingerprint(files);
  console.log(`Repository: ${remote}\nBranch: ${branch}\nLocal HEAD: ${initial}\nSource files to commit: ${files.length}`);
  for (const p of files) console.log(`  ${p}`);
  console.log('Private data, credentials, builds and QA run directories are not eligible. This is a path/known-token guard, not a complete secret audit.');
  if (preview) { console.log('Preview only: no network, staging, commit or push.'); process.exitCode = 0; }
  else {
    if (!process.stdin.isTTY) fail('Interactive user confirmation is required.');
    const rl = createInterface({ input: process.stdin, output: process.stdout });
    let consent; try { consent = await rl.question('Review the listed source files. Commit the current baseline and push main (no force)? Type Yes or Y: '); }
    finally { rl.close(); }
    if (!['yes', 'y'].includes(consent.trim().toLowerCase())) { console.log('CANCELLED; no Git writes.'); process.exitCode = 2; }
    else {
      fixedRepository();
      if (head() !== initial || !sameList(changes(), files) || !sameList(contentFingerprint(files), fingerprints))
        fail('Working tree changed after preview.');
      const remoteBefore = remoteHead();
      if (remoteBefore !== initial) fail('GitHub main differs from local HEAD. No commit or push was attempted; reconcile history explicitly.');
      if (files.length) {
        if (head() !== initial || !sameList(changes(), files) || !sameList(contentFingerprint(files), fingerprints))
          fail('Working tree changed during remote verification.');
        run(['add', '--', ...files], { inherit: true });
        const staged = run(['diff', '--cached', '--name-only', '-z']).split('\0').filter(Boolean).sort();
        if (!sameList(staged, files)) fail('Unexpected staged paths. No commit; review the index manually.');
        console.log(run(['diff', '--cached', '--stat']));
        run(['commit', '-m', 'feat: integrate Virtual Office product workflow and GitHub engineering bootstrap'], { inherit: true });
        const committed = head();
        if (committed === initial || run(['rev-parse', 'HEAD^']).trim() !== initial) fail('Commit ancestry changed; no push attempted.');
        if (run(['status', '--porcelain=v1', '-z', '--untracked-files=all'])) fail('New local changes detected; no push attempted.');
        fixedRepository();
        run(['push', '--porcelain', 'origin', 'HEAD:refs/heads/main'], { inherit: true });
        if (remoteHead() !== committed) fail('Remote main does not report the new commit. Inspect before retry.');
        console.log(`PASS published baseline ${committed} to GitHub main.`);
      } else { console.log(`PASS local and GitHub main already match at ${initial}.`); }
    }
  }
} catch (err) { console.error(err.message); process.exitCode = 1; }
