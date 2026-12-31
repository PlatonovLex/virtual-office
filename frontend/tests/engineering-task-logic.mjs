import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const source = await readFile(new URL('../engineering-task.js', import.meta.url), 'utf8');
const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
const app = await readFile(new URL('../app.js', import.meta.url), 'utf8');
const ids = ['task-project', 'engineering-task-dialog', 'engineering-task-subtitle',
  'engineering-task-detail', 'engineering-task-notice', 'engineering-task-refresh', 'engineering-task-prepare'];
for (const id of ids) assert.equal(html.split('id="' + id + '"').length, 2);
assert.match(html, /src="engineering-task\.js"/);
assert.match(app, /!t\.projectId&&!t\.teamWorkId&&!t\.codeQa&&!enqueued\.has/);
assert.match(app, /!task\.projectId\|\|s!=="done"/);
assert.doesNotMatch(source, /\b(?:localStorage|sessionStorage|innerHTML|insertAdjacentHTML|eval)\b/);

class Element {
  constructor(tag = 'div') { this.tag = tag; this.children = []; this.listeners = {}; this.disabled = false; this.value = ''; this.open = false; this._text = ''; }
  set textContent(value) { this._text = String(value); this.children = []; }
  get textContent() { return this._text + this.children.map(c => c.textContent).join(' '); }
  append(...items) { this.children.push(...items); }
  replaceChildren(...items) { this._text = ''; this.children = [...items]; this.value = items[0]?.value || ''; }
  addEventListener(kind, callback) { this.listeners[kind] = callback; }
  showModal() { this.open = true; }
  close() { this.open = false; this.listeners.close?.(); }
  click() { return this.listeners.click?.(); }
}
const nodes = new Map(ids.map(id => [id, new Element()]));
const [select, dialog, , details, notice, refresh, prepare] = ids.map(id => nodes.get(id));
const requests = [], replies = [];
const reply = (value, status = 200) => ({ ok: status === 200, status, json: async () => value });
const delayed = () => { let resolve; const result = new Promise(r => resolve = r); replies.push(result); return resolve; };
const settle = () => new Promise(r => setImmediate(r));
let polls = 0;
const context = vm.createContext({
  mode: 'live', document: { getElementById: id => nodes.get(id), createElement: tag => new Element(tag) },
  AbortSignal: { timeout: ms => ms },
  crypto: { randomUUID: () => '4df6f07e-8977-49c7-a3a0-905428e38819' },
  getAgent: id => ({ role: id === 'victor' ? 'Developer' : 'PO' }),
  nameOf: id => id, poll: async () => { polls++; },
  fetch: async (path, options) => {
    requests.push({ path, options }); assert.ok(replies.length, 'Unexpected request ' + path); return await replies.shift();
  }
});
vm.runInContext(source, context);
const id = 'task/a?1';
const task = { taskId: id, projectId: 'fixture', assigneeId: 'victor', taskStatus: 'backlog',
  workspaceState: 'not_prepared', workspaceId: null, workspaceAssigneeId: null, branch: null, baseCommit: null, error: null };
const ready = { ...task, workspaceState: 'ready', workspaceId: 'a'.repeat(32), workspaceAssigneeId: 'victor',
  branch: 'vo/task-test', baseCommit: 'b'.repeat(40) };
const open = async (t, enabled) => {
  replies.push(reply(t), reply({ workspaceCreationEnabled: enabled }));
  await context.openEngineeringTask(t.taskId, 'Task title');
};
const posts = () => requests.filter(r => r.options.method === 'POST');
assert.equal(requests.length, 0);
await context.loadEngineeringTaskProjects(false);
assert.equal(requests.length, 0); assert.equal(select.disabled, true);
replies.push(reply([{ id: 'fixture', name: 'Fixture <not markup>' }]));
await context.loadEngineeringTaskProjects(true);
assert.equal(select.disabled, false); assert.equal(select.children[1].value, 'fixture');
assert.equal(select.children[1].textContent, 'Fixture <not markup>');
select.value = 'fixture';
const projectsResponse = delayed(), projectsLoading = context.loadEngineeringTaskProjects(true);
assert.equal(select.value, 'fixture'); assert.equal(select.disabled, true);
projectsResponse(reply(null, 503)); await projectsLoading;
assert.equal(select.value, 'fixture'); assert.equal(select.children[1].disabled, true);
assert.equal(select.disabled, false);
replies.push(reply([{ id: 'other', name: 'Other project' }]));
await context.loadEngineeringTaskProjects(true);
assert.equal(select.value, 'fixture'); assert.equal(select.children.at(-1).disabled, true);
assert.match(app, /projectField\.selectedOptions\[0\]\?\.disabled/);
await open(task, false);
assert.equal(prepare.disabled, true); await prepare.click(); assert.equal(posts().length, 0);
await open({ ...task, assigneeId: 'kitty' }, true);
assert.equal(prepare.disabled, true);
await open({ ...task, taskStatus: 'review' }, true);
assert.equal(prepare.disabled, true);
await open(task, true);
assert.equal(prepare.disabled, false);
const resolve = delayed(), preparing = prepare.click();
assert.equal(prepare.disabled, true); assert.equal(refresh.disabled, true);
await prepare.click(); assert.equal(posts().length, 1);
assert.equal(posts()[0].path, '/api/engineering/tasks/' + encodeURIComponent(id) + '/workspace');
assert.equal(posts()[0].options.body, '{}');
resolve(reply(ready)); await preparing;
assert.equal(prepare.disabled, true); assert.equal(polls, 1);
assert.ok(details.textContent.includes(ready.baseCommit));
assert.ok(details.textContent.includes(ready.branch));
await open(task, true);
replies.push(reply(null, 503)); await prepare.click();
assert.equal(prepare.disabled, true); assert.match(notice.textContent, /не подтверждён/);
await prepare.click(); assert.equal(posts().length, 2);
replies.push(reply({ ...task, workspaceState: 'blocked', error: 'Safe error' }), reply({ workspaceCreationEnabled: true }));
await refresh.click(); await settle();
assert.equal(prepare.disabled, true); assert.ok(details.textContent.includes('Safe error'));
// A delayed response to task A must not overwrite the state or subtitle of task B.
const older = delayed(); replies.push(reply({ workspaceCreationEnabled: true }));
const olderLoad = context.openEngineeringTask(id, 'Older task');
await open({ ...task, taskId: 'new-task', projectId: 'new-project' }, true);
older(reply(ready)); await olderLoad;
assert.ok(details.textContent.includes('new-project'));
assert.ok(!details.textContent.includes(ready.baseCommit));
dialog.close(); await prepare.click(); assert.equal(posts().length, 2);
assert.equal(replies.length, 0);
console.log('PASS engineering task UI: projects live only, role/status/opt-in gates, explicit one POST, ready/blocked, uncertain outcome, stale GET, safe text.');

// V8.9: separate, owner-authorized proposal and file application, never auto-run from GET.
const docTask = { ...ready, taskId: 'e'.repeat(32), projectId: 'virtual-office', branch: 'vo/task-' + 'e'.repeat(32) };
const cap = { workspaceCreationEnabled: true, documentEngineering: { available: true, busy: false } };
const runId = 'd'.repeat(32), digest = 'c'.repeat(64);
const proposal = { taskId: docTask.taskId, workspaceId: docTask.workspaceId, runId, status: 'proposal_ready',
  path: 'docs/github-publishing-policy.md', proposalSha256: digest, proposalContent: '# Policy\n<not markup>' };
const find = (root, text) => root.tag === 'button' && root.textContent === text ? root : root.children.map(c => find(c, text)).find(Boolean);
const openDoc = async (document, capability = cap, taskView = docTask) => {
  replies.push(reply(taskView), reply(capability), reply({ document }));
  await context.openEngineeringTask(taskView.taskId, 'GitHub policy');
};
dialog.close(); context.mode = 'live';
await openDoc(null, { ...cap, documentEngineering: { available: false, busy: false } });
assert.equal(find(details, 'Поручить Виктору (1 запрос AI)').disabled, true);
const priorPostCount = posts().length;
await openDoc(null);
const propose = find(details, 'Поручить Виктору (1 запрос AI)'); assert(!propose.disabled);
const docReply = delayed();
const proposing = propose.click(); await propose.click();
assert.equal(posts().length, priorPostCount + 1);
assert.equal(posts().at(-1).path, '/api/engineering/tasks/' + docTask.taskId + '/document/propose');
assert.deepEqual(JSON.parse(posts().at(-1).options.body), {clientId:'4df6f07e-8977-49c7-a3a0-905428e38819', expectedWorkspaceId:docTask.workspaceId});
replies.push(reply(docTask), reply(cap), reply({ document: proposal }));
docReply(reply(proposal)); await proposing; await settle();
assert.match(details.textContent, /<not markup>/);
const apply = find(details, 'Создать предложенный файл'); assert(!apply.disabled);
const applied = { ...proposal, status:'applied' };
replies.push(reply(applied), reply({ ...docTask, taskStatus:'review' }), reply(cap), reply({document:applied}));
await apply.click(); await settle();
assert.equal(posts().length, priorPostCount + 2);
assert.deepEqual(JSON.parse(posts().at(-1).options.body), {expectedWorkspaceId:docTask.workspaceId,runId,expectedProposalSha256:digest});
assert.match(details.textContent, /публикация ещё не выполнена/);
assert.equal(find(details, 'Создать предложенный файл'), undefined);
await openDoc(proposal);
const failing = find(details,'Создать предложенный файл'); replies.push(reply(null,409)); await failing.click(); await settle();
assert.match(notice.textContent, /не подтверждён/); await failing.click(); assert.equal(posts().length,priorPostCount+3);
console.log('PASS engineering document UI: capability, explicit proposal, full safe preview, separate digest-bound apply, zero auto-replay.');

// V8.10: viewing an applied document reads the bounded review record only. No UI POST starts or retries AI.
const reviewCap = { ...cap, documentReview: { available: true, automatic: true, busy: false } };
const reviewTask = { ...docTask, taskStatus:'review' };
const reviewRecord = { taskId:reviewTask.taskId, workspaceId:applied.workspaceId, documentRunId:applied.runId,
  documentSha256:applied.proposalSha256, runId:'f'.repeat(32), status:'running', decision:null,
  summary:null, findings: [], error:null };
const openReview = async (review, capability=reviewCap, status=200) => {
  replies.push(reply(reviewTask),reply(capability),reply({document:applied}),reply({review},status));
  await context.openEngineeringTask(reviewTask.taskId,'Engineering review');
};
const noReviewPosts = posts().length;
await openReview(null);
assert.match(details.textContent,/Стив — инженерное ревью/);
assert.match(details.textContent,/Ожидает автоматической передачи Стиву/);
assert.equal(requests.at(-1).path, `/api/engineering/tasks/${reviewTask.taskId}/document/review`);
await openReview(null,{ ...reviewCap, documentReview:{available:false,automatic:false,reason:'Safe disabled reason'} });
assert.match(details.textContent,/Автоматическое ревью отключено/);
assert.match(details.textContent,/Safe disabled reason/);
await openReview(reviewRecord);
assert.match(details.textContent,/Стив проверяет документ/);
await openReview({ ...reviewRecord,status:'approved',decision:'approve',summary:'Проверенный <safe text>',findings:[] });
assert.match(details.textContent,/Стив одобрил локальный документ/);
assert.match(details.textContent,/<safe text>/);
assert.match(details.textContent,/Commit, push и публикация PR ещё не выполнены/);
await openReview({ ...reviewRecord,status:'changes_requested',decision:'changes_requested',summary:'Needs work',findings:['<не HTML>'] });
assert.match(details.textContent,/Стив вернул замечания Виктору/);
assert.match(details.textContent,/<не HTML>/);
await openReview({ ...reviewRecord,status:'blocked',error:'Safe failure' });
assert.match(details.textContent,/Ревью остановлено/);
assert.match(details.textContent,/Safe failure/);
await openReview({ ...reviewRecord,documentSha256:'d'.repeat(64) });
assert.match(details.textContent,/Не удалось подтвердить состояние ревью/);
await openReview(null,reviewCap,503);
assert.match(details.textContent,/Не удалось подтвердить состояние ревью/);
// A dialog may observe running state through bounded, read-only refresh. Closing it cancels further reads.
const reviewTimers = new Map(); let timerId = 0;
context.setTimeout = (fn, ms) => { assert.equal(ms,2500); reviewTimers.set(++timerId,fn); return timerId; };
context.clearTimeout = id => reviewTimers.delete(id);
await openReview(reviewRecord);
assert.equal(reviewTimers.size,1);
const timer = reviewTimers.entries().next().value;
reviewTimers.delete(timer[0]);
replies.push(reply({review:{ ...reviewRecord,status:'approved',decision:'approve',summary:'Automatic result',findings:[] }}));
timer[1](); await settle();
assert.equal(reviewTimers.size,0);
assert.match(details.textContent,/Automatic result/);
await openReview(null);
assert.equal(reviewTimers.size,1);
dialog.close(); assert.equal(reviewTimers.size,0);
assert.equal(posts().length,noReviewPosts);
assert.equal(replies.length,0);
console.log('PASS engineering review UI: read-only automatic states, complete safe findings, exact document binding, failure and no publication claim.');

// V8.11 publication capability takes precedence over the old local-review preview.
// The interface observes backend-owned work and never starts/retries a Git operation.
const publicationCap = { ...reviewCap, documentPublication:{available:true,busy:false,automatic:true} };
const publicationRecord = { taskId:reviewTask.taskId,workspaceId:applied.workspaceId,documentRunId:applied.runId,
  documentSha256:applied.proposalSha256,status:'committing',commitSha:null,prNumber:null,prUrl:null,error:null };
const commit = 'a'.repeat(40);
const published = {...publicationRecord,status:'pr_created',commitSha:commit,prNumber:17,
  prUrl:'https://github.com/PlatonovLex/virtual-office/pull/17'};
const openPublication = async (publication, capability=publicationCap, status=200) => {
  replies.push(reply(reviewTask),reply(capability),reply({document:applied}),reply({publication},status));
  await context.openEngineeringTask(reviewTask.taskId,'GitHub publication');
};
const findLink = root => root.tag === 'a' ? root : root.children.map(findLink).find(Boolean);
await openPublication(null);
assert.match(details.textContent,/Виктор — публикация в GitHub/);
assert.match(details.textContent,/Ожидает автоматической публикации/);
assert.doesNotMatch(details.textContent,/Стив — инженерное ревью/);
assert.equal(requests.at(-1).path,`/api/engineering/tasks/${reviewTask.taskId}/document/publication`);
assert.equal(reviewTimers.size,1);
await openPublication(null,{ ...publicationCap, documentPublication:{available:false,automatic:false,reason:'CLI ещё не авторизован'} });
assert.match(details.textContent,/Автоматическая публикация отключена/);
assert.match(details.textContent,/CLI ещё не авторизован/);
assert.equal(reviewTimers.size,0);
await openPublication(publicationRecord);
assert.match(details.textContent,/Виктор создаёт commit/);
for (const [status,label] of [['committed','Commit подтверждён'],['pushing','Виктор отправляет ветку в GitHub'],
  ['pushed','Ветка отправлена'],['creating_pr','Виктор создаёт Pull Request']]) {
  await openPublication({...publicationRecord,status,commitSha:commit});
  assert.match(details.textContent,new RegExp(label));
  assert.ok(details.textContent.includes(commit));
  assert.equal(findLink(details),undefined);
  assert.equal(reviewTimers.size,1);
}
await openPublication({...publicationRecord,status:'creating_pr',commitSha:commit});
const publicationTimer=reviewTimers.entries().next().value;
reviewTimers.delete(publicationTimer[0]);
replies.push(reply({publication:published}));
publicationTimer[1](); await settle();
assert.equal(reviewTimers.size,0);
assert.match(details.textContent,/Pull Request создан/);
assert.match(details.textContent,/Ревью Стива в GitHub ещё не отправлено/);
assert.match(details.textContent,/одобрение и merge не выполнены/);
const link=findLink(details);assert.equal(link.href,published.prUrl);assert.equal(link.target,'_blank');assert.equal(link.rel,'noopener noreferrer');
for(const stale of [{...published,documentSha256:'0'.repeat(64)},{...published,workspaceId:'x'},
  {...published,documentRunId:'other'},{...published,prUrl:'https://example.org/pull/17'},
  {...published,prUrl:'javascript:alert(1)'},{...published,prUrl:published.prUrl+'?redirect=other'},
  {...published,prNumber:18},{...published,commitSha:null},{...published,status:'approved'}]) {
  await openPublication(stale);assert.match(details.textContent,/Не удалось подтвердить состояние публикации/);
  assert.equal(findLink(details),undefined);
}
await openPublication({...publicationRecord,status:'blocked',commitSha:commit,error:'<safe failure>'});
assert.match(details.textContent,/Публикация остановлена/);assert.match(details.textContent,/<safe failure>/);
assert.match(details.textContent,/Автоматический повтор запрещён/);assert.equal(reviewTimers.size,0);
await openPublication(null,publicationCap,503);assert.match(details.textContent,/Не удалось подтвердить состояние публикации/);
await openPublication(null);assert.equal(reviewTimers.size,1);
dialog.close();assert.equal(reviewTimers.size,0);
assert.equal(posts().length,noReviewPosts);assert.equal(replies.length,0);
console.log('PASS GitHub publication UI: exact document-bound stages, read-only refresh, canonical PR link, no local pseudo-review or automatic POST.');

// V8.12: true published-PR review has independent state and a canonical GitHub COMMENT
// link. A backend decision is not an approval or remote comment until confirmed.
const prReviewCap = {...publicationCap,documentPrReview:{available:true,busy:false,automatic:true}};
const prReview = {taskId:reviewTask.taskId, workspaceId:applied.workspaceId, documentRunId:applied.runId,
  documentSha256:applied.proposalSha256, commitSha:published.commitSha, prNumber:published.prNumber,prUrl:published.prUrl,
  status:'running',runId:'f'.repeat(32),decision:null,summary:null,findings:[],error:null,reviewId:null,reviewUrl:null,
  updatedAt:'2026-12-27T23:36:05.1666097+04:00'};
const fullFinding = 'Finding: <script>not markup</script>\n' + 'Технические замечания '.repeat(35);
const verdict = {...prReview,status:'verdict_ready',decision:'changes_requested',
  summary:'Нужно исправить <text>',findings:[fullFinding,'Второе <замечание>']};
const commented = {...verdict,status:'commented',reviewId:12345,reviewUrl:published.prUrl+'#pullrequestreview-12345'};
const commentWithoutFindings = {...commented,decision:'approve',summary:'No issues found',findings:[]};
const openPrReview = async (record, capability=prReviewCap, status=200) => {
  replies.push(reply(reviewTask),reply(capability),reply({document:applied}),reply({publication:published}),reply({review:record},status));
  await context.openEngineeringTask(reviewTask.taskId,'Formal PR review');
};
const allLinks = root => [ ...(root.tag==='a'?[root]:[]), ...root.children.flatMap(allLinks) ];
const reviewReads = () => requests.filter(r=>r.path.endsWith('/document/pr-review'));
const fireTimer = async (path, response) => {
  assert.equal(reviewTimers.size,1);
  const timer=reviewTimers.entries().next().value;
  reviewTimers.delete(timer[0]); replies.push(response); const count=requests.length; timer[1](); await settle();
  assert.equal(requests.length,count+1); assert.equal(requests.at(-1).path,path);
};
const prReviewPath = '/api/engineering/tasks/'+reviewTask.taskId+'/document/pr-review';
const publicationPath='/api/engineering/tasks/'+reviewTask.taskId+'/document/publication';
const startingReads = reviewReads().length;
await openPublication({...publicationRecord,status:'creating_pr',commitSha:commit},prReviewCap);
assert.equal(reviewReads().length,startingReads);
assert.doesNotMatch(details.textContent,/Стив — ревью Pull Request/);
// When publishing finishes its one poll, the separate review GET starts exactly once.
const publicationPoll = reviewTimers.entries().next().value;
reviewTimers.delete(publicationPoll[0]);
const totalBeforePublicationPoll = requests.length;
replies.push(reply({publication:published}),reply({review:null}));
publicationPoll[1](); await settle();
assert.equal(requests.length,totalBeforePublicationPoll+2);
assert.equal(requests.at(-2).path,publicationPath);
assert.equal(requests.at(-1).path,prReviewPath);
assert.equal(reviewReads().length,startingReads+1);
assert.equal(reviewTimers.size,1);
assert.match(details.textContent,/Стив — ревью Pull Request/);
assert.match(details.textContent,/Ожидает автоматической проверки PR/);
assert.doesNotMatch(details.textContent,/Стив — инженерное ревью/);
await openPrReview(null,{...prReviewCap,documentPrReview:{available:false,automatic:false,busy:false,reason:'<Причина отключения>'}});
assert.match(details.textContent,/Автоматическое PR-ревью отключено/);
assert.match(details.textContent,/<Причина отключения>/);
assert.equal(reviewTimers.size,0);
await openPrReview(prReview);
assert.match(details.textContent,/Стив проверяет Pull Request/);
assert.equal(reviewTimers.size,1);
assert.equal(allLinks(details).length,1);
assert.equal(allLinks(details)[0].href,published.prUrl);
const panel=details.children.find(c=>c.className?.includes('engineering-pr-review'));
const unchangedHeading=panel.children[0];
await fireTimer(prReviewPath,reply({review:{...prReview}}));
assert.equal(panel.children[0],unchangedHeading,'Unchanged record must not replace the panel DOM');
await fireTimer(prReviewPath,reply({review:verdict}));
assert.match(details.textContent,/Заключение Стива готово/);
assert.match(details.textContent,/Требуются исправления/);
assert.match(details.textContent,/<text>/);
assert.ok(details.textContent.includes(fullFinding),'Render full findings, not clipped text');
assert.doesNotMatch(details.textContent,/переданы Виктору/);
assert.equal(allLinks(details).length,1);
await fireTimer(prReviewPath,reply({review:{...verdict,status:'posting'}}));
assert.match(details.textContent,/Стив публикует комментарий в GitHub/);
assert.equal(allLinks(details).length,1);
await fireTimer(prReviewPath,reply({review:commented}));
assert.match(details.textContent,/Комментарий опубликован в GitHub/);
assert.match(details.textContent,/Замечания переданы Виктору/);
assert.match(details.textContent,/повторное ревью ещё не выполнены/);
assert.match(details.textContent,/не формальное одобрение PR/);
assert.doesNotMatch(details.textContent,/Ревью Стива в GitHub ещё не отправлено/);
assert.match(details.textContent,/Merge не выполнен/);
assert.equal(reviewTimers.size,0);
const remoteReviewLink=allLinks(details).at(-1);
assert.equal(remoteReviewLink.href,commented.reviewUrl);
assert.equal(remoteReviewLink.target,'_blank');
assert.equal(remoteReviewLink.rel,'noopener noreferrer');
await openPrReview(commentWithoutFindings);
assert.match(details.textContent,/Замечаний нет/);
assert.match(details.textContent,/не формальное одобрение PR/);
assert.doesNotMatch(details.textContent,/одобрил|Одобрено|Стив одобрил локальный документ/);
assert.doesNotMatch(details.textContent,/переданы Виктору/);
await openPrReview({...verdict,status:'verdict_ready'},{...prReviewCap,documentPrReview:{available:true,automatic:false,busy:false}});
assert.equal(reviewTimers.size,0);
await openPrReview({...verdict,status:'posting'},{...prReviewCap,documentPrReview:{available:true,automatic:false,busy:false}});
assert.equal(reviewTimers.size,1,'Accepted posting stays visible while automation is disabled');
await openPrReview({...verdict,status:'blocked',error:'<Ошибка публикации>'});
assert.match(details.textContent,/PR-ревью остановлено/);
assert.match(details.textContent,/<Ошибка публикации>/);
assert.ok(details.textContent.includes(fullFinding),'Retain verified internal verdict after ambiguous posting');
assert.doesNotMatch(details.textContent,/переданы Виктору/);
assert.equal(allLinks(details).length,1);
assert.equal(reviewTimers.size,0);
await openPrReview({...prReview,status:'blocked',runId:null,error:'<PR изменился>'});
assert.match(details.textContent,/<PR изменился>/);
// Reject status, exact revision/identity, evidence-link, and verdict spoofing.
for(const bad of [
  {...commented,taskId:'other'}, {...commented,commitSha:'d'.repeat(40)},
  {...commented,workspaceId:'x'}, {...commented,documentRunId:'x'}, {...commented,documentSha256:'0'.repeat(64)},
  {...commented,prNumber:18}, {...commented,prUrl:published.prUrl+'?x=y'},
  {...commented,reviewUrl:'javascript:alert(1)'},{...commented,reviewUrl:'https://example.org/#pullrequestreview-12345'},
  {...commented,reviewUrl:commented.reviewUrl+'?x=y'},{...commented,reviewUrl:commented.reviewUrl.replace('12345','12346')},
  {...commented,reviewId:null},{...commented,reviewId:Number.MAX_SAFE_INTEGER+1},
  {...commented,status:'approved'}, {...commented,status:'pending'}, {...commented,status:'verdict_ready'},
  {...commented,runId:'other'}, {...commented,updatedAt:'unknown'},
  {...commented,decision:'approve'}, {...commented,findings:[]}, {...commented,findings:['']},
  {...commented,findings:['x'.repeat(1001)]}, {...commented,summary:null},
  {...prReview,status:'running',decision:'approve',summary:'False verdict'},
  {...prReview,status:'blocked',error:null}, {...commented,status:'blocked',error:'Untrusted remote result'}
]) {
  await openPrReview(bad);
  assert.match(details.textContent,/Не удалось подтвердить состояние PR-ревью/);
  assert.equal(allLinks(details).length,1);
  assert.doesNotMatch(details.textContent,/Комментарий опубликован в GitHub|переданы Виктору/);
  assert.equal(reviewTimers.size,0);
}
await openPrReview(null,prReviewCap,503);
assert.match(details.textContent,/Не удалось подтвердить состояние PR-ревью/);
// Malformed capability cannot start or fake a local review; V8.11 remains compatible.
const unavailableCap={...prReviewCap,documentPrReview:{available:true,automatic:'true'}};
const readsBeforeMalformedCap=reviewReads().length;
await openPublication(published,unavailableCap);
assert.equal(reviewReads().length,readsBeforeMalformedCap);
assert.match(details.textContent,/Не удалось подтвердить состояние PR-ревью/);
assert.doesNotMatch(details.textContent,/Стив — инженерное ревью/);
// A stale, in-flight review is ignored after selecting another task, including
// when it overlaps the asynchronous publication handoff. No timer is lost/recreated.
replies.push(reply(reviewTask),reply(prReviewCap),reply({document:applied}),reply({publication:published}));
const oldPrReviewResponse = delayed();
const stalePrReviewLoad = context.openEngineeringTask(reviewTask.taskId,'Stale PR review');
await settle();
assert.equal(requests.at(-1).path,prReviewPath);
await openPublication({...publicationRecord,status:'creating_pr',commitSha:commit},prReviewCap);
assert.equal(reviewTimers.size,1);
const newPublicationTimer=reviewTimers.entries().next().value[0];
oldPrReviewResponse(reply({review:commented})); await stalePrReviewLoad; await settle();
assert.equal(reviewTimers.size,1);
assert.ok(reviewTimers.has(newPublicationTimer));
assert.doesNotMatch(details.textContent,/Комментарий опубликован в GitHub|Стив — ревью Pull Request/);
// Closing during a delayed polling response prevents further scheduling or updates.
await openPrReview(prReview);
const closeTimer=reviewTimers.entries().next().value;
reviewTimers.delete(closeTimer[0]);
const afterClose=delayed(); closeTimer[1](); await settle();
dialog.close(); afterClose(reply({review:commented})); await settle();
assert.equal(reviewTimers.size,0);
assert.doesNotMatch(details.textContent,/Комментарий опубликован в GitHub/);
// Polling stops after the explicit limit even if state remains pending indefinitely.
await openPrReview(null);
for(let i=0;i<120;i++) await fireTimer(prReviewPath,reply({review:null}));
assert.equal(reviewTimers.size,0);
assert.equal(posts().length,noReviewPosts);
assert.equal(replies.length,0);
dialog.close();
console.log('PASS GitHub PR-review UI: published revision binding, full verdict and findings, confirmed COMMENT links only, bounded read-only polling, stale/closed/error guards, stable unchanged DOM, no false approval/handoff or automatic POST.');

// V8.13: one explicit, revision-bound retry after a confirmed timeout; never replay
// a request after a stale or unknown response, and poll independently of the long POST.
const retryOffer = {...prReview,status:'blocked',error:'Claude Code: тайм-аут',
  retryAvailable:true,previousRunId:null,retryCount:0};
const retryButtons = root => [...(root.tag === 'button' && root.textContent.includes('Повторить ревью') ? [root] : []),
  ...root.children.flatMap(retryButtons)];
const retryButton = () => retryButtons(details)[0];
const retryPosts = () => posts().filter(r => r.path.endsWith('/document/pr-review/retry'));
const confirmations = [];
let allowRetry = false;
context.confirm = message => { confirmations.push(message); return allowRetry; };
for (const capability of [
  {...prReviewCap,documentPrReview:{available:false,busy:false,automatic:true}},
  {...prReviewCap,documentPrReview:{available:true,busy:true,automatic:true}},
  {...prReviewCap,documentPrReview:{available:true,busy:false,automatic:false}},
  {...prReviewCap,documentPrReview:{available:true,automatic:true}}
]) {
  await openPrReview(retryOffer,capability);
  assert.equal(retryButton(),undefined,'Unavailable/busy/disabled/ambiguous capability cannot offer a retry');
}
for (const denied of [
  {...retryOffer,retryAvailable:false}, {...retryOffer,retryAvailable:'true'},
  {...retryOffer,runId:null}, {...retryOffer,retryCount:1,previousRunId:'a'.repeat(32)},
  {...retryOffer,workspaceId:null}, {...retryOffer,documentRunId:null}, {...retryOffer,documentSha256:null},
  {...verdict,status:'blocked',error:'Unconfirmed publication',retryAvailable:true,previousRunId:null,retryCount:0}
]) {
  await openPrReview(denied);
  assert.equal(retryButton(),undefined,'Only the exact eligible timeout can offer a retry');
}
await openPrReview(retryOffer);
assert.match(details.textContent,/Claude Code: тайм-аут/);
assert.match(details.textContent,/Автоматический повтор запрещён/);
assert.equal(reviewTimers.size,0);
assert.ok(retryButton());
assert.equal(retryPosts().length,0);
await retryButton().click();
assert.equal(confirmations.length,1);
assert.match(confirmations[0],/реальный вызов AI.*квоту/);
assert.equal(retryPosts().length,0,'Declining confirmation cannot POST');
const staleRetryButton = retryButton();
await openPrReview(retryOffer);
allowRetry = true;
await staleRetryButton.click();
assert.equal(confirmations.length,1,'Button from an older task generation cannot confirm or POST');
const oldRetryButton = retryButton(), resolveRetry = delayed();
const retryCall = oldRetryButton.click();
await settle();
assert.equal(retryPosts().length,1);
assert.equal(retryPosts()[0].path,prReviewPath+'/retry');
assert.deepEqual(JSON.parse(retryPosts()[0].options.body),{expectedRunId:retryOffer.runId,expectedCommit:published.commitSha,prNumber:published.prNumber});
assert.equal(retryPosts()[0].options.signal,420000);
assert.equal(retryButton(),undefined);
assert.match(details.textContent,/Запрос на повтор отправлен/);
await oldRetryButton.click(); assert.equal(retryPosts().length,1,'A duplicate stale click cannot consume quota');
const retryPanel = details.children.find(c => c.className?.includes('engineering-pr-review'));
const retryHeading = retryPanel.children[0];
await fireTimer(prReviewPath,reply({review:{...retryOffer}}));
assert.equal(retryPanel.children[0],retryHeading,'Unchanged pending retry must not replace the panel');
const newReview = {...prReview,runId:'a'.repeat(32),retryAvailable:false,previousRunId:retryOffer.runId,retryCount:1};
await fireTimer(prReviewPath,reply({review:newReview}));
assert.match(details.textContent,/Стив проверяет Pull Request/);
assert.match(details.textContent,/Предыдущая попытка \(тайм-аут\)/);
assert.match(details.textContent,/Повторное ревью \(1 из 1\)/);
assert.ok(details.textContent.includes(retryOffer.runId));
assert.ok(details.textContent.includes(newReview.runId));
assert.equal(retryButton(),undefined);
assert.equal(allLinks(details).length,1);
// Never treat the response of the long POST as a new verdict or a GitHub comment.
resolveRetry(reply({review:commented})); await retryCall; await settle();
assert.match(details.textContent,/Стив проверяет Pull Request/);
assert.doesNotMatch(details.textContent,/Комментарий опубликован в GitHub|Замечания переданы Виктору/);
assert.equal(allLinks(details).length,1);
const newBlocked = {...newReview,status:'blocked',error:'Повторная попытка остановлена'};
await fireTimer(prReviewPath,reply({review:newBlocked}));
assert.match(details.textContent,/Повторная попытка остановлена/);
assert.equal(retryButton(),undefined);
assert.equal(reviewTimers.size,0);

// An unknown result is not consent to another request, including after reopen.
const otherRetryTask = {...reviewTask,taskId:'1'.repeat(32)};
const otherDoc = {...applied,taskId:otherRetryTask.taskId};
const otherPublished = {...published,taskId:otherRetryTask.taskId};
const otherOffer = {...retryOffer,taskId:otherRetryTask.taskId,runId:'2'.repeat(32)};
const openOtherRetry = async () => {
  replies.push(reply(otherRetryTask),reply(prReviewCap),reply({document:otherDoc}),reply({publication:otherPublished}),reply({review:otherOffer}));
  await context.openEngineeringTask(otherRetryTask.taskId,'Other review retry');
};
await openOtherRetry();
const unknownButton = retryButton();
replies.push(reply(null,503)); await unknownButton.click();
assert.equal(retryPosts().length,2);
assert.match(details.textContent,/Результат запроса не подтверждён/);
assert.equal(retryButton(),undefined);
await unknownButton.click(); assert.equal(retryPosts().length,2);
await fireTimer('/api/engineering/tasks/'+otherRetryTask.taskId+'/document/pr-review',reply({review:otherOffer}));
dialog.close();
await openOtherRetry();
assert.match(details.textContent,/Результат запроса не подтверждён/);
assert.equal(retryButton(),undefined);
await openPrReview(newBlocked);
assert.doesNotMatch(details.textContent,/Результат запроса не подтверждён/);
await unknownButton.click(); assert.equal(retryPosts().length,2);
assert.equal(replies.length,0); assert.equal(reviewTimers.size,0);
dialog.close();
console.log('PASS PR-review retry UI: exact timeout eligibility, explicit quota confirmation, one revision-bound POST, independent GET polling, prior run visible, no stale/unknown replay or fabricated verdict.');

// V8.14: exactly one explicitly authorized next round keeps the original PR/review
// intact. The POST is never a source of remote confirmation, even if it returns a verdict.
const revisionCap = {...prReviewCap, documentRevision:{available:true,busy:false,automatic:true}};
const priorReview = {...commented, runId:newReview.runId, retryAvailable:false, previousRunId:retryOffer.runId,retryCount:1};
const revisionPath = '/api/engineering/tasks/'+reviewTask.taskId+'/document/revision';
const revisionButtonText = 'Запустить доработку (до 2 вызовов AI)';
const revisionButton = () => find(details,revisionButtonText);
const revisionPosts = () => posts().filter(r => r.path.endsWith('/document/revision'));
const nextContent = '# Исправленная версия\n<safe text>';
const nextCommit = '4'.repeat(40);
const revisionRecord = {taskId:reviewTask.taskId,workspaceId:applied.workspaceId,prNumber:published.prNumber,prUrl:published.prUrl,
  previousCommit:published.commitSha,previousReviewId:priorReview.reviewId,previousReviewRunId:priorReview.runId,
  previousDocumentSha256:applied.proposalSha256,status:'revising',victorRunId:'3'.repeat(32),
  content:null,documentSha256:null,commitSha:null,steveRunId:null,decision:null,summary:null,findings:[],reviewId:null,reviewUrl:null,error:null,
  createdAt:'2026-12-28T00:30:00+04:00',updatedAt:'2026-12-28T00:30:00+04:00'};
const openRevision = async (record, capability=revisionCap, status=200) => {
  replies.push(reply(reviewTask),reply(capability),reply({document:applied}),reply({publication:published}),
    reply({review:priorReview}),reply({revision:record},status));
  await context.openEngineeringTask(reviewTask.taskId,'Same PR revision');
};
const revisionGetCount=()=>requests.filter(r=>r.path===revisionPath && r.options.method!=='POST').length;
const beforeRevisionReads=revisionGetCount();
await openPrReview(commentWithoutFindings,revisionCap);
assert.equal(revisionGetCount(),beforeRevisionReads,'No next-round read before confirmed changes_requested');
assert.equal(revisionButton(),undefined);
await openPrReview({...priorReview,workspaceId:null},revisionCap);
assert.equal(revisionGetCount(),beforeRevisionReads,'No next-round read without exact prior workspace evidence');
await openPrReview(priorReview,{...revisionCap,documentRevision:{available:true,automatic:'true'}});
assert.equal(revisionGetCount(),beforeRevisionReads,'Malformed capability cannot read or launch');
for(const c of [{available:false,busy:false,automatic:true,reason:'Safe disabled reason'},
  {available:true,busy:true,automatic:true},{available:true,busy:false,automatic:false},{available:true,automatic:true}]) {
  await openRevision(null,{...revisionCap,documentRevision:c});
  assert.equal(revisionButton(),undefined);
  assert.match(details.textContent,/Доработка пока недоступна/);
}
await openRevision(null,revisionCap,503);
assert.equal(revisionButton(),undefined);
assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
const readyRevision={...revisionRecord,status:'proposal_ready',content:nextContent,documentSha256:'6'.repeat(64)};
const committedRevision={...readyRevision,status:'committed',commitSha:nextCommit};
const reviewingRevision={...committedRevision,status:'reviewing',steveRunId:'5'.repeat(32)};
const nextVerdict={...reviewingRevision,status:'verdict_ready',decision:'approve',summary:'Проверка исправлений <text>',findings:[]};
const nextReview={...nextVerdict,status:'commented',reviewId:321654,reviewUrl:published.prUrl+'#pullrequestreview-321654'};
for(const bad of [
  {...revisionRecord,taskId:'other'}, {...revisionRecord,workspaceId:'other'}, {...revisionRecord,previousCommit:nextCommit},
  {...revisionRecord,previousReviewId:543}, {...revisionRecord,previousReviewRunId:'7'.repeat(32)},
  {...revisionRecord,previousDocumentSha256:'8'.repeat(64)}, {...revisionRecord,prNumber:999},
  {...revisionRecord,prUrl:'https://example.com'}, {...revisionRecord,status:'untrusted'},
  {...revisionRecord,victorRunId:'invalid'}, {...readyRevision,documentSha256:applied.proposalSha256},
  {...committedRevision,commitSha:published.commitSha}, {...reviewingRevision,steveRunId:priorReview.runId},
  {...nextVerdict,reviewId:321654,reviewUrl:nextReview.reviewUrl}, {...nextReview,reviewId:priorReview.reviewId,reviewUrl:priorReview.reviewUrl},
  {...nextReview,reviewUrl:'javascript:alert(1)'},{...nextReview,reviewUrl:nextReview.reviewUrl+'?x=y'},
  {...nextReview,decision:'approve',findings:['false approval']},{...nextReview,summary:null}
]) {
  await openRevision(bad);
  assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
  assert.equal(revisionButton(),undefined);
  assert.equal(allLinks(details).length,2,'No fabricated new review anchor');
  assert.equal(reviewTimers.size,0);
}
await openRevision(null);
assert.ok(revisionButton());
assert.equal(revisionPosts().length,0);
assert.equal(allLinks(details).length,2);
assert.equal(reviewTimers.size,0,'Opening a completed prior review does not trigger work');
const revisionConfirmations=[];
let allowRevision=false;
context.confirm=message=>{revisionConfirmations.push(message);return allowRevision;};
await revisionButton().click(); assert.equal(revisionPosts().length,0);
assert.match(revisionConfirmations[0],/двух реальных вызовов AI.*квоту.*той же ветке.*Merge/);
const staleRevisionButton=revisionButton();
await openRevision(null);
allowRevision=true;
await staleRevisionButton.click(); assert.equal(revisionConfirmations.length,1);
const activeRevisionButton=revisionButton(), resolveRevisionPost=delayed();
const revisionCall=activeRevisionButton.click(); await settle();
assert.equal(revisionPosts().length,1);
assert.equal(revisionPosts()[0].path,revisionPath);
assert.deepEqual(JSON.parse(revisionPosts()[0].options.body),{expectedCommit:published.commitSha,expectedReviewId:priorReview.reviewId});
assert.equal(revisionButton(),undefined);
assert.match(details.textContent,/Запрос на доработку отправлен/);
await activeRevisionButton.click(); assert.equal(revisionPosts().length,1);
const revisionPanel=details.children.find(c=>c.className?.includes('engineering-revision'));
const unchangedRevisionHeading=revisionPanel.children[0];
await fireTimer(revisionPath,reply({revision:null}));
assert.equal(revisionPanel.children[0],unchangedRevisionHeading);
await fireTimer(revisionPath,reply({revision:revisionRecord}));
assert.match(details.textContent,/Виктор исправляет замечания/);
assert.equal(allLinks(details).length,2);
for(const [stage, label] of [[readyRevision,/Предложение Виктора готово/],
  [{...readyRevision,status:'committing'},/создаёт новый коммит/],
  [committedRevision,/Новый локальный коммит подтверждён/],
  [{...committedRevision,status:'pushing'},/публикует коммит в той же ветке/],
  [{...committedRevision,status:'pushed'},/Новая ревизия опубликована в PR/],
  [reviewingRevision,/Стив проверяет обновлённый PR/],
  [nextVerdict,/Новое заключение Стива готово/],
  [{...nextVerdict,status:'posting'},/Публикуется повторный комментарий/]]) {
  await fireTimer(revisionPath,reply({revision:stage}));
  assert.match(details.textContent,label);
  assert.equal(allLinks(details).length,2,'Only the initial review is confirmed by these stages');
  assert.equal(revisionButton(),undefined);
}
resolveRevisionPost(reply({revision:nextReview}));await revisionCall; await settle();
assert.equal(allLinks(details).length,2,'POST success does not establish remote review evidence');
assert.doesNotMatch(details.textContent,/Повторное ревью опубликовано в GitHub/);
await fireTimer(revisionPath,reply({revision:nextReview}));
assert.equal(reviewTimers.size,0);
assert.match(details.textContent,/Повторное ревью опубликовано в GitHub/);
assert.match(details.textContent,/Проверка исправлений <text>/);
assert.match(details.textContent,/Исходная документация/);
assert.ok(details.textContent.includes(nextContent));
assert.ok(details.textContent.includes(nextCommit));
assert.equal(allLinks(details).length,3);
assert.equal(allLinks(details).at(-1).href,nextReview.reviewUrl);
assert.equal(allLinks(details).at(-1).rel,'noopener noreferrer');
assert.equal(allLinks(details)[1].href,priorReview.reviewUrl);
assert.match(details.textContent,/не формальное одобрение PR|не формальное одобрение PR/);
assert.match(details.textContent,/Merge не выполнен/);
assert.equal(revisionButton(),undefined);
await openRevision(nextReview);
assert.equal(revisionButton(),undefined);
assert.equal(reviewTimers.size,0);

// An ambiguous submission, even if the server still returns null and the task
// is reopened, must not enable another request. Bounded read-only recovery.
const secondTask={...reviewTask,taskId:'9'.repeat(32)}, secondDoc={...applied,taskId:secondTask.taskId},
  secondPub={...published,taskId:secondTask.taskId}, secondPrior={...priorReview,taskId:secondTask.taskId};
const secondPath='/api/engineering/tasks/'+secondTask.taskId+'/document/revision';
const openSecond=async(record=null)=>{
  replies.push(reply(secondTask),reply(revisionCap),reply({document:secondDoc}),reply({publication:secondPub}),
    reply({review:secondPrior}),reply({revision:record}));
  await context.openEngineeringTask(secondTask.taskId,'Ambiguous next round');
};
await openSecond();
const unknownRevisionButton=revisionButton(); replies.push(reply(null,503));
await unknownRevisionButton.click();
assert.equal(revisionPosts().length,2); assert.equal(revisionButton(),undefined);
assert.match(details.textContent,/Результат запуска не подтверждён/);
await unknownRevisionButton.click(); assert.equal(revisionPosts().length,2);
await fireTimer(secondPath,reply(null,503));assert.equal(reviewTimers.size,1,'Transient read errors still poll within the bound');
dialog.close(); assert.equal(reviewTimers.size,0);
await openSecond(); assert.equal(revisionButton(),undefined);
assert.match(details.textContent,/Результат запуска не подтверждён/);
for(let i=0;i<420;i++) await fireTimer(secondPath,reply({revision:null}));
assert.equal(reviewTimers.size,0); assert.equal(revisionPosts().length,2);
await openSecond({...revisionRecord,taskId:secondTask.taskId,status:'blocked',error:'Безопасная остановка <error>'});
assert.match(details.textContent,/Безопасная остановка <error>/);
assert.match(details.textContent,/Автоматический повтор запрещён/);
assert.equal(revisionButton(),undefined); assert.equal(reviewTimers.size,0);
assert.equal(allLinks(details).length,2);
assert.equal(replies.length,0);
dialog.close();
console.log('PASS same-PR revision UI: exact previous evidence, explicit scope confirmation, one POST, independent bounded GET, all stages, new anchored COMMENT only after GET, preserved old history, fail-closed on malformed/stale/ambiguous state.');

// V8.15: verified chronological correction history, bounded explicitly
// authorized campaigns, polling across the brief COMMENTED-between-rounds state.
const campaignTask={...reviewTask,taskId:'13'.repeat(16)}, campaignDoc={...applied,taskId:campaignTask.taskId},
  campaignPub={...published,taskId:campaignTask.taskId}, campaignPrior={...priorReview,taskId:campaignTask.taskId};
const campaignPath='/api/engineering/tasks/'+campaignTask.taskId+'/document/revision';
const campaignButton=()=>find(details,'Запустить серию доработок');
const modernRecord=(round,previous,campaignId=null,campaignLastRound=null)=>({
  ...nextReview,taskId:campaignTask.taskId,roundNumber:round,campaignId,campaignLastRound,
  previousCommit:previous?.commitSha||campaignPub.commitSha,previousReviewId:previous?.reviewId||campaignPrior.reviewId,
  previousReviewRunId:previous?.steveRunId||campaignPrior.runId,previousDocumentSha256:previous?.documentSha256||campaignDoc.proposalSha256,
  victorRunId:'1'+String(round).repeat(31),steveRunId:'2'+String(round).repeat(31),
  commitSha:'8'+String(round).repeat(39),documentSha256:'9'+String(round).repeat(63),content:'# Исправления раунда '+round,
  decision:'changes_requested',summary:'Замечания раунда '+round, findings:['Ещё изменить безопасный текст'],
  reviewId:101000+round,reviewUrl:campaignPub.prUrl+'#pullrequestreview-'+(101000+round)
});
const campaign1='e1'.repeat(16), campaign2='ee'.repeat(16), firstRound=modernRecord(1,null),
  r2=modernRecord(2,firstRound,campaign1,4),r3=modernRecord(3,r2,campaign1,4),r4=modernRecord(4,r3,campaign1,4),
  r5=modernRecord(5,r4,campaign2,6),r6=modernRecord(6,r5,campaign2,6);
const c1=(status='running',error=null)=>({id:campaign1,taskId:campaignTask.taskId,firstRound:2,lastRound:4,status,error});
const c2=(status='running',error=null)=>({id:campaign2,taskId:campaignTask.taskId,firstRound:5,lastRound:6,status,error});
const historyResponse=(history,campaign=null)=>({revision:history.at(-1)||null,history,campaign});
const openCampaign=async (result,capability=revisionCap)=>{
  replies.push(reply(campaignTask),reply(capability),reply({document:campaignDoc}),reply({publication:campaignPub}),
    reply({review:campaignPrior}),reply(result));
  await context.openEngineeringTask(campaignTask.taskId,'V8.15 campaign');
};
const campaignPosts=()=>revisionPosts().filter(r=>r.path===campaignPath);
const priorModernPosts=revisionPosts().length;
await openCampaign(historyResponse([]));
assert.ok(campaignButton()); assert.equal(campaignPosts().length,0); assert.equal(reviewTimers.size,0);
assert.match(details.textContent,/0 из 6.*Осталось раундов 6/);
await openCampaign(historyResponse([firstRound]));
assert.ok(campaignButton()); assert.equal(allLinks(details).length,3);
assert.match(details.textContent,/Раунд 1.*Замечания раунда 1/);
allowRevision=false; await campaignButton().click(); assert.equal(campaignPosts().length,0);
assert.match(revisionConfirmations.at(-1),/максимум раундов: 3.*До 6 реальных вызовов AI.*квоту.*той же ветке.*комментарии.*Merge/);
allowRevision=true;
const startCampaignButton=campaignButton(), acceptedCampaign=delayed(), campaignCall=startCampaignButton.click();
await settle(); assert.equal(campaignPosts().length,1); assert.equal(campaignButton(),undefined);
assert.deepEqual(JSON.parse(campaignPosts()[0].options.body),{expectedCommit:firstRound.commitSha,expectedReviewId:firstRound.reviewId,maxRounds:3});
await startCampaignButton.click(); assert.equal(campaignPosts().length,1);
await fireTimer(campaignPath,reply(historyResponse([firstRound])));
assert.match(details.textContent,/Запрос на доработку отправлен/);
// POST success is not a trusted source for a forged new review anchor.
acceptedCampaign(reply(historyResponse([firstRound,r2,r3,r4],c1('budget_exhausted')))); await campaignCall; await settle();
assert.equal(allLinks(details).length,3);
await fireTimer(campaignPath,reply(historyResponse([firstRound,r2],c1())));
assert.match(details.textContent,/Серия доработок выполняется/); assert.equal(campaignButton(),undefined);
assert.equal(reviewTimers.size,1,'Do not stop at a completed intermediate round');
assert.equal(allLinks(details).length,4);
const headingBefore=details.children.find(c=>c.className?.includes('engineering-revision')).children[0];
await fireTimer(campaignPath,reply(historyResponse([firstRound,r2],c1())));
assert.equal(details.children.find(c=>c.className?.includes('engineering-revision')).children[0],headingBefore);
await fireTimer(campaignPath,reply(null,503));
assert.equal(reviewTimers.size,1,'Continue GET after temporary network error in a running campaign');
assert.equal(campaignButton(),undefined);
const r3running={...r3,status:'reviewing',decision:null,summary:null,findings:[],reviewId:null,reviewUrl:null};
await fireTimer(campaignPath,reply(historyResponse([firstRound,r2,r3running],c1())));
assert.equal(allLinks(details).length,4,'No review link before confirmed COMMENT');
await fireTimer(campaignPath,reply(historyResponse([firstRound,r2,r3],c1())));
assert.equal(reviewTimers.size,1); assert.equal(allLinks(details).length,5);
await fireTimer(campaignPath,reply(historyResponse([firstRound,r2,r3,r4],c1('budget_exhausted'))));
assert.equal(reviewTimers.size,0); assert.ok(campaignButton());
assert.match(details.textContent,/4 из 6.*Осталось раундов 2.*Лимит серии исчерпан/);
assert.equal(allLinks(details).length,6);
assert.match(details.textContent,/Раунд 1.*Раунд 2.*Раунд 3.*Раунд 4/);
for(const r of [firstRound,r2,r3,r4]) assert.ok(allLinks(details).some(a=>a.href===r.reviewUrl));
assert.match(details.textContent,/не формальное одобрение PR.*Merge не выполнен/);
// No stale regression/relaunch or malformed lineage on reopen.
await openCampaign(historyResponse([firstRound,r2],c1()));
assert.equal(campaignButton(),undefined); assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
await openCampaign(historyResponse([firstRound,r2,r3,r4],c1('budget_exhausted')));
const secondCampaign=campaignButton(); replies.push(reply(null,503)); await secondCampaign.click();
assert.deepEqual(JSON.parse(campaignPosts()[1].options.body),{expectedCommit:r4.commitSha,expectedReviewId:r4.reviewId,maxRounds:2});
assert.equal(campaignButton(),undefined); assert.match(details.textContent,/Результат запуска не подтверждён/);
await secondCampaign.click(); assert.equal(campaignPosts().length,2);
dialog.close(); await openCampaign(historyResponse([firstRound,r2,r3,r4],c1('budget_exhausted')));
assert.equal(campaignButton(),undefined); assert.match(details.textContent,/Результат запуска не подтверждён/);
await fireTimer(campaignPath,reply(historyResponse([firstRound,r2,r3,r4,r5],c2())));
assert.ok(!campaignButton()); assert.equal(reviewTimers.size,1);
await fireTimer(campaignPath,reply(historyResponse([firstRound,r2,r3,r4,r5,r6],c2('budget_exhausted'))));
assert.match(details.textContent,/6 из 6.*Осталось раундов 0.*Общий лимит доработок исчерпан/);
assert.equal(campaignButton(),undefined); assert.equal(reviewTimers.size,0); assert.equal(campaignPosts().length,2);
assert.equal(allLinks(details).length,8); assert.equal(revisionPosts().length,priorModernPosts+2);
// Isolated histories can exercise terminal/recovery gating without rolling back
// the cache of any task previously opened in this session.
const inspectCampaign=async(history,campaign,taskId)=>{
  const t={...campaignTask,taskId},d={...campaignDoc,taskId},p={...campaignPub,taskId},q={...campaignPrior,taskId};
  const h=history.map(r=>({...r,taskId}));
  replies.push(reply(t),reply(revisionCap),reply({document:d}),reply({publication:p}),reply({review:q}),
    reply(historyResponse(h,campaign?{...campaign,taskId}:null)));
  await context.openEngineeringTask(taskId,'Campaign evidence fixture');
};
await inspectCampaign([firstRound,r2],c1('interrupted','Сервис остановлен между раундами'),'14'.repeat(16));
assert.ok(campaignButton()); assert.match(details.textContent,/Серия доработок прервана.*Сервис остановлен между раундами/);
await inspectCampaign([firstRound,r2],c1('blocked','Недоступен провайдер'),'15'.repeat(16));
assert.equal(campaignButton(),undefined); assert.match(details.textContent,/Серия доработок остановлена.*Недоступен провайдер/);
const approveRound={...r2,decision:'approve',findings:[],summary:'Замечаний нет'};
await inspectCampaign([firstRound,approveRound],c1('approved'),'16'.repeat(16));
assert.equal(campaignButton(),undefined); assert.match(details.textContent,/Стив подтвердил отсутствие замечаний.*не формальное одобрение PR/);
assert.equal(allLinks(details).length,4);
let malformedId=30;
for(const bad of [
  {...r2,roundNumber:3},{...r2,previousCommit:published.commitSha},{...r2,previousReviewId:priorReview.reviewId},
  {...r2,previousReviewRunId:priorReview.runId},{...r2,previousDocumentSha256:applied.proposalSha256},
  {...r2,reviewUrl:'https://example.com'},{...r2,victorRunId:firstRound.victorRunId},{...r2,campaignLastRound:6}
]){
  await inspectCampaign([firstRound,bad],c1(),String(malformedId++).repeat(16));
  assert.equal(campaignButton(),undefined); assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
  assert.equal(allLinks(details).length,2,'Malformed history cannot fabricate a new link');
}
await inspectCampaign([firstRound,r2],c1('approved'),'49'.repeat(16));
assert.equal(campaignButton(),undefined); assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
await inspectCampaign([firstRound,r2],{...c1(),lastRound:6},'50'.repeat(16));
assert.equal(campaignButton(),undefined); assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
await inspectCampaign([firstRound],null,'51'.repeat(16));
const roundControl=details.children.find(c=>c.className?.includes('engineering-revision')).children.find(c=>c.className==='engineering-revision-control');
const roundSelector=roundControl.children[0].children[0];
assert.equal(roundSelector.value,'3'); roundSelector.value='1'; roundSelector.listeners.change();
assert.match(roundControl.textContent,/До 2 реальных вызовов AI/);
allowRevision=false; await campaignButton().click();
assert.match(revisionConfirmations.at(-1),/максимум раундов: 1.*До 2 реальных вызовов AI/);
allowRevision=true;
assert.equal(replies.length,0); assert.equal(reviewTimers.size,0); assert.equal(campaignPosts().length,2);
dialog.close();
console.log('PASS revision campaign UI: independent polling at intermediate COMMENT, chronological immutable lineage, remaining global/campaign budget, explicit selected-round scope, ambiguous POST and stale GET fail closed, terminal recovery and confirmed review links only.');

// V8.16: an author failure before any commit can be retried explicitly once.
// Reopen the same round/campaign without replacing its confirmed lineage.
const authorRetryButton=()=>find(details,'Повторить доработку Виктора (до 2 вызовов AI)');
const authorRetryPosts=()=>posts().filter(r=>r.path.endsWith('/document/revision/retry-author'));
const recoveryError='Предложение превысило ограничение размера';
const failedFifth={...r5,status:'blocked',content:null,documentSha256:null,commitSha:null,
  steveRunId:null,decision:null,summary:null,findings:[],reviewId:null,reviewUrl:null,error:recoveryError,
  authorRetryAvailable:true,previousVictorRunId:null,previousVictorError:null};
const retriedFifth={...failedFifth,status:'revising',error:null,victorRunId:'a5'.repeat(16),
  previousVictorRunId:failedFifth.victorRunId,previousVictorError:recoveryError,authorRetryAvailable:false};
const recoveryHistory=[firstRound,r2,r3,r4];
const recoveryTaskId='52'.repeat(16), recoveryPath='/api/engineering/tasks/'+recoveryTaskId+'/document/revision';
const recoveryFixture=(row, c, taskId=recoveryTaskId)=>JSON.parse(JSON.stringify(historyResponse(
  [...recoveryHistory,row].map(r=>({...r,taskId})),{...c,taskId})));
const openRecovery=async(result, capability=revisionCap,taskId=recoveryTaskId)=>{
  const t={...campaignTask,taskId},d={...campaignDoc,taskId},p={...campaignPub,taskId},q={...campaignPrior,taskId};
  replies.push(reply(t),reply(capability),reply({document:d}),reply({publication:p}),reply({review:q}),reply(result));
  await context.openEngineeringTask(taskId,'V8.16 author retry');
};
const blockedCampaign=c2('blocked',recoveryError);
await openRecovery(recoveryFixture({...failedFifth,authorRetryAvailable:false},blockedCampaign));
assert.equal(authorRetryButton(),undefined);
await openRecovery(recoveryFixture(failedFifth,blockedCampaign),{...revisionCap,documentRevision:{available:true,busy:true,automatic:true}});
assert.equal(authorRetryButton(),undefined);
await openRecovery(recoveryFixture(failedFifth,blockedCampaign));
assert.ok(authorRetryButton()); assert.equal(campaignButton(),undefined); assert.equal(reviewTimers.size,0);
assert.match(details.textContent,/Серия доработок остановлена.*ограничение размера.*безопасный повтор/);
assert.equal(allLinks(details).length,6);
assert.equal(authorRetryPosts().length,0);
allowRevision=false;await authorRetryButton().click();assert.equal(authorRetryPosts().length,0);
assert.match(revisionConfirmations.at(-1),/раунде 5.*двух реальных вызовов AI.*квоту.*Только этот раунд.*тот же PR.*Merge/);
const staleAuthorRetry=authorRetryButton();
await openRecovery(recoveryFixture(failedFifth,blockedCampaign));
allowRevision=true;await staleAuthorRetry.click();assert.equal(authorRetryPosts().length,0);
const attemptAuthorRetry=authorRetryButton();replies.push(reply(null,503));await attemptAuthorRetry.click();
assert.equal(authorRetryPosts().length,1);assert.equal(authorRetryButton(),undefined);
assert.deepEqual(JSON.parse(authorRetryPosts()[0].options.body),{expectedRound:5,expectedRunId:failedFifth.victorRunId,
  expectedCommit:r4.commitSha,expectedReviewId:r4.reviewId});
assert.equal(authorRetryPosts()[0].path,recoveryPath+'/retry-author');
assert.match(details.textContent,/Результат запуска не подтверждён/);
await attemptAuthorRetry.click();assert.equal(authorRetryPosts().length,1);
await fireTimer(recoveryPath,reply(recoveryFixture(failedFifth,blockedCampaign)));
assert.match(details.textContent,/Результат запуска не подтверждён/);
assert.equal(authorRetryButton(),undefined);assert.equal(reviewTimers.size,1);
dialog.close();
await openRecovery(recoveryFixture(failedFifth,blockedCampaign));
assert.equal(authorRetryButton(),undefined);assert.match(details.textContent,/Результат запуска не подтверждён/);
// Wrong old run provenance must not confirm the pending submission.
await fireTimer(recoveryPath,reply(recoveryFixture({...retriedFifth,previousVictorRunId:'f6'.repeat(16)},c2())));
assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
assert.equal(authorRetryButton(),undefined);assert.equal(reviewTimers.size,1);
await fireTimer(recoveryPath,reply(recoveryFixture(retriedFifth,c2())));
assert.match(details.textContent,/Виктор исправляет замечания.*Неудачная попытка Виктора.*ограничение размера.*Повторная попытка Виктора/);
assert.doesNotMatch(details.textContent,/Результат запуска не подтверждён/);
assert.ok(details.textContent.includes(retriedFifth.victorRunId));
assert.equal(authorRetryButton(),undefined);assert.equal(reviewTimers.size,1);assert.equal(allLinks(details).length,6);
const longRevisedContent='# Исправление\n'+'x'.repeat(10806);
const retriedProposal={...retriedFifth,status:'proposal_ready',content:longRevisedContent,documentSha256:r5.documentSha256};
await fireTimer(recoveryPath,reply(recoveryFixture({...retriedProposal,content:'x'.repeat(20001)},c2())));
assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
await fireTimer(recoveryPath,reply(recoveryFixture(retriedProposal,c2())));
assert.ok(details.textContent.includes(longRevisedContent));
assert.match(details.textContent,/Предложение Виктора готово/);
assert.equal(allLinks(details).length,6);
const recoveredVerdict={...r5,content:longRevisedContent,victorRunId:retriedFifth.victorRunId,
  authorRetryAvailable:false,previousVictorRunId:failedFifth.victorRunId,previousVictorError:recoveryError,
  decision:'approve',summary:'Замечаний больше нет',findings:[]};
await fireTimer(recoveryPath,reply(recoveryFixture(recoveredVerdict,c2('approved'))));
assert.equal(reviewTimers.size,0);assert.equal(allLinks(details).length,7);
assert.equal(allLinks(details).at(-1).href,recoveredVerdict.reviewUrl);
assert.match(details.textContent,/Стив подтвердил отсутствие замечаний.*Неудачная попытка Виктора.*Повторная попытка Виктора/);
assert.equal(authorRetryButton(),undefined);
// A stale snapshot showing the original failure cannot reenable the retry.
await openRecovery(recoveryFixture(failedFifth,blockedCampaign));
assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
assert.equal(authorRetryButton(),undefined);
await openRecovery(recoveryFixture(recoveredVerdict,c2('approved')));
assert.equal(allLinks(details).length,7);
assert.equal(authorRetryPosts().length,1);

// Completed recovery can arrive in the first GET, without an observable
// revising state. An ambiguous POST's payload is not a source of confirmation.
const completeTaskId='53'.repeat(16), completePath='/api/engineering/tasks/'+completeTaskId+'/document/revision';
const oneRoundBlocked={...failedFifth,campaignLastRound:5};
const oneRoundCampaign={...blockedCampaign,lastRound:5};
const oneRoundDone={...recoveredVerdict,campaignLastRound:5,decision:'changes_requested',
  findings:['Новое проверяемое замечание'],summary:'Нужна следующая самостоятельная серия'};
await openRecovery(recoveryFixture(oneRoundBlocked,oneRoundCampaign,completeTaskId),revisionCap,completeTaskId);
assert.ok(authorRetryButton());
replies.push(reply(recoveryFixture(oneRoundDone,{...c2('budget_exhausted'),lastRound:5},completeTaskId)));
await authorRetryButton().click();
assert.equal(authorRetryPosts().length,2);assert.equal(allLinks(details).length,6);
await fireTimer(completePath,reply(recoveryFixture(oneRoundDone,{...c2('budget_exhausted'),lastRound:5},completeTaskId)));
assert.equal(allLinks(details).length,7);assert.equal(reviewTimers.size,0);
assert.equal(authorRetryButton(),undefined);assert.ok(campaignButton());
assert.match(details.textContent,/Лимит серии исчерпан.*Неудачная попытка Виктора.*Повторная попытка Виктора/);

// Forged retry eligibility after a commit, or a second retry after the
// durable audit record, must fail closed. A terminal failed retry has no button.
for (const [index,row] of [
  {...failedFifth,content:r5.content,documentSha256:r5.documentSha256,commitSha:r5.commitSha},
  {...failedFifth,previousVictorRunId:'a5'.repeat(16),previousVictorError:recoveryError},
  {...retriedFifth,status:'blocked',error:'Повтор остановлен',authorRetryAvailable:true}
].entries()) {
  const taskId=String(54+index).repeat(16);
  await openRecovery(recoveryFixture(row,blockedCampaign,taskId),revisionCap,taskId);
  assert.equal(authorRetryButton(),undefined);
  assert.match(details.textContent,/Не удалось подтвердить состояние доработки/);
}
const failedRetryTask='57'.repeat(16);
await openRecovery(recoveryFixture({...retriedFifth,status:'blocked',error:'Повтор остановлен'},blockedCampaign,failedRetryTask),
  revisionCap,failedRetryTask);
assert.equal(authorRetryButton(),undefined);assert.match(details.textContent,/Неудачная попытка Виктора.*Повторная попытка Виктора.*Повтор остановлен/);
assert.equal(authorRetryPosts().length,2);assert.equal(replies.length,0);assert.equal(reviewTimers.size,0);
dialog.close();
console.log('PASS revision author recovery UI: precise one-shot POST, persisted old/new author evidence, unchanged round/campaign, quota confirmation, >10k proposal, independent GET, stale/ambiguous guards, failure after commit and second retry prohibited.');

// V8.18: new tasks use a fixed reciprocal peer; old Steve lineages are untouched.
const peerCap = {...cap, documentEngineering:{available:true,peerAvailable:true,busy:false}};
for (const [i,author,reviewer,label] of [[1,'victor','foxy','Виктору'],[2,'foxy','victor','Фокси']]) {
  const t={...docTask,taskId:`8${i}`.repeat(16),assigneeId:author,workspaceAssigneeId:author};
  await openDoc(null,{...peerCap,documentEngineering:{...peerCap.documentEngineering,peerAvailable:false}},t);
  assert.equal(find(details,`Поручить ${label} (1 запрос AI)`).disabled,true);
  await openDoc(null,peerCap,t);
  const button=find(details,`Поручить ${label} (1 запрос AI)`);assert.ok(button&&!button.disabled);
  const p={...proposal,taskId:t.taskId,authorId:author,reviewerId:reviewer};
  const startCount=posts().length;
  replies.push(reply(p),reply(t),reply(peerCap),reply({document:p}));
  await button.click();await settle();
  assert.equal(posts().length,startCount+1);
  assert.equal(JSON.parse(posts().at(-1).options.body).peerReview,true);
  assert.match(details.textContent,author==='foxy'?/Автор — Фокси; независимый ревьюер — Виктор/:/Автор — Виктор; независимый ревьюер — Фокси/);
  assert.ok(find(details,'Создать предложенный файл'));
  await openDoc({...p,reviewerId:author},peerCap,t);
  assert.equal(find(details,'Создать предложенный файл'),undefined);
  assert.match(notice.textContent,/Не удалось/);
  dialog.close();
}
assert.equal(replies.length,0);
console.log('PASS reciprocal peer UI: both directions, fixed reviewer shown, explicit peer flag, unavailable pair and forged self-review fail closed.');

// V8.19 scoped code: explicit request and exact digest apply, never auto-publish.
const codeCap={...peerCap,codeEngineering:{available:true,busy:false,peerAvailable:true}};
const codeTask={...docTask,taskId:'91'.repeat(16),assigneeId:'victor',workspaceAssigneeId:'victor'};
const before={path:'frontend/example.js',beforeSha256:'a'.repeat(64),content:'export const answer = 1;'};
const after={...before,sha256:'b'.repeat(64),content:'export const answer = 2;'};
const codeProposal={taskId:codeTask.taskId,workspaceId:codeTask.workspaceId,clientId:'4df6f07e897749c7a3a0905428e38819',runId:'c'.repeat(32),
  authorId:'victor',reviewerId:'foxy',status:'proposal_ready',baselines:[before,{path:'frontend/tests/example.mjs',beforeSha256:null,content:null}],changes:[after],proposalSha256:'d'.repeat(64)};
const openCode=async(c,capability=codeCap,d=null)=>{
  replies.push(reply(codeTask),reply(capability),reply({code:c}),reply({document:d}));
  await context.openEngineeringTask(codeTask.taskId,'Source change');
};
const tags=(e,tag)=>[...(e.tag===tag?[e]:[]),...e.children.flatMap(child=>tags(child,tag))];
await openCode(null,{...codeCap,codeEngineering:{available:false,reason:'OFF'}});
assert.match(details.textContent,/OFF/);assert.equal(tags(details,'textarea').length,0);
await openCode(null);const codeInput=tags(details,'textarea')[0];assert.ok(codeInput);
const codeAsk=find(details,'Поручить victor работу с кодом (1 запрос AI)');assert.ok(codeAsk.disabled);
codeInput.value='frontend/example.js\nfrontend/tests/example.mjs';codeInput.listeners.input();assert.equal(codeAsk.disabled,false);
const codeBefore=posts().length;
replies.push(reply(codeProposal),reply(codeTask),reply(codeCap),reply({code:codeProposal}),reply({document:null}));
await codeAsk.click();await settle();assert.equal(posts().length,codeBefore+1);
assert.deepEqual(JSON.parse(posts().at(-1).options.body).paths,['frontend/example.js','frontend/tests/example.mjs']);
assert.match(details.textContent,/export const answer = 1;.*export const answer = 2;/);
assert.equal(find(details,'Поручить Виктору (1 запрос AI)'),undefined);
const codeApply=find(details,'Применить к отдельной рабочей копии'); assert.ok(codeApply&&!codeApply.disabled);
const appliedCode={...codeProposal,status:'applied'};
replies.push(reply(appliedCode),reply({...codeTask,taskStatus:'in_progress'}),reply(codeCap),reply({code:appliedCode}),reply({document:null}));
await codeApply.click();await settle();assert.equal(posts().length,codeBefore+2);
assert.equal(JSON.parse(posts().at(-1).options.body).expectedProposalSha256,codeProposal.proposalSha256);
assert.match(details.textContent,/Изменения применены локально.*Задача не считается выполненной/);
replies.push(reply(codeTask),reply(codeCap),reply({code:{...codeProposal,reviewerId:'victor'}}));
await context.openEngineeringTask(codeTask.taskId,'Invalid reviewer');
assert.equal(find(details,'Применить к отдельной рабочей копии'),undefined);
assert.equal(posts().length,codeBefore+2);assert.equal(replies.length,0);dialog.close();
console.log('PASS scoped-code UI: disabled capability, explicit paths, separate digest-bound apply, self-review refused, no automatic PR.');

// Recover, apply and publish are three distinct explicit actions on one pinned attempt.
{
  const t = {...codeTask, taskId:'92'.repeat(16),branch:'vo/task-'+'92'.repeat(16),taskStatus:'in_progress',
    assigneeId:'foxy',workspaceAssigneeId:'foxy'};
  const cap = {...codeCap,codePublication:{available:true,busy:false}};
  const recovered = {...codeProposal,taskId:t.taskId,authorId:'foxy',reviewerId:'victor',canRecover:false,recovered:true,publication:null};
  const failed = {...recovered,status:'blocked',changes:null,proposalSha256:null,error:'Ответ не принят',canRecover:true,recovered:false};
  const local = {...recovered,status:'applied'};
  const pr = {status:'published',commitSha:'1'.repeat(40),pullRequestNumber:84,
    pullRequestUrl:'https://github.com/PlatonovLex/virtual-office/pull/84',error:null};
  const published = {...local,publication:pr};
  const review = {...t,taskStatus:'review'};
  const responses = (code,task=t,settings=cap) => [reply(task),reply(settings),reply({code}),reply({document:null})];
  const open = async (...args) => {
    replies.push(...responses(...args));
    await context.openEngineeringTask(t.taskId,'Foxy task');
  };
  const restore = () => find(details,'Восстановить ответ без запроса AI');
  const apply = () => find(details,'Применить к отдельной рабочей копии');
  const publish = () => find(details,'Опубликовать ветку и открыть PR');
  const links = () => tags(details,'a');
  const intent = {expectedWorkspaceId:t.workspaceId,runId:failed.runId};
  const approved = {...intent,expectedProposalSha256:local.proposalSha256};
  const initial = posts().length;
  const assertLast = (count,action,payload) => {
    assert.equal(posts().length,initial+count);
    assert.equal(posts().at(-1).path,'/api/engineering/tasks/'+t.taskId+'/code/'+action);
    assert.deepEqual(JSON.parse(posts().at(-1).options.body),payload);
  };
  await open({...failed,canRecover:false});
  assert.equal(restore(),undefined);
  await open(failed);
  assert.equal(apply(),undefined);assert.equal(publish(),undefined);
  const first=restore();assert.ok(first&&!first.disabled);
  const finishRecovery = delayed();
  first.click();first.click();assertLast(1,'recover',intent);
  assert.match(notice.textContent,/без обращения к AI/);
  replies.push(...responses(recovered));
  finishRecovery(reply(recovered));await settle();
  assert.doesNotMatch(notice.textContent,/Некорректное/);
  assert.match(details.textContent,/восстановлен без повторного запроса AI.*export const answer = 2;/);
  assert.equal(restore(),undefined);assert.equal(publish(),undefined);
  first.click();assertLast(1,'recover',intent);
  replies.push(reply(local),...responses(local));
  apply().click();await settle();assertLast(2,'apply',approved);
  assert.equal(apply(),undefined);assert.ok(publish()&&!publish().disabled);
  const publishOnce=publish();
  const finishPublish=delayed();
  publishOnce.click();publishOnce.click();assertLast(3,'publish',approved);
  assert.equal(links().length,0);
  replies.push(...responses(published,review));
  finishPublish(reply(published));await settle();
  assert.equal(notice.textContent,'');assert.equal(publish(),undefined);
  assert.match(details.textContent,/Ожидается независимое ревью.*victor/);
  assert.equal(links().length,1);assert.equal(links()[0].href,pr.pullRequestUrl);
  assert.equal(links()[0].target,'_blank');assert.equal(links()[0].rel,'noopener noreferrer');
  await open(published,t);assert.equal(links().length,0);
  await open(local,t,{...cap,codePublication:{available:false,reason:'Доступ закрыт'}});
  assert.equal(publish(),undefined);assert.match(details.textContent,/Доступ закрыт/);
  await open(local,t,{...cap,codePublication:{available:true,busy:true}});
  assert.equal(publish().disabled,true);publish().click();assertLast(3,'publish',approved);
  for (const publication of [
    {...pr,pullRequestNumber:85}, {...pr,pullRequestUrl:pr.pullRequestUrl+'/files'},
    {...pr,pullRequestUrl:'https://github.com/other/repo/pull/84'}, {...pr,pullRequestUrl:'javascript:void(0)'},
    {...pr,commitSha:null}, {...pr,commitSha:t.baseCommit}, {...pr,status:'blocked'}
  ]) {
    replies.push(reply(review),reply(cap),reply({code:{...local,publication}}));
    await context.openEngineeringTask(t.taskId,'Invalid publication');
    assert.match(notice.textContent,/Не удалось/);
    assert.equal(links().length,0);assert.equal(publish(),undefined);
  }
  // A successful POST is never a substitute for a fresh GET.
  await open(local);
  replies.push(reply(published),...responses({...local,publication:{status:'publishing'}}));
  publish().click();await settle();assertLast(4,'publish',approved);
  assert.match(details.textContent,/Публикация выполняется/);
  assert.equal(links().length,0);assert.equal(publish(),undefined);
  await open(local);
  replies.push(reply({error:'Конфликт версии'},409),...responses({...local,publication:{status:'blocked',error:'<Ошибка Git>'}}));
  publish().click();await settle();assertLast(5,'publish',approved);
  assert.match(notice.textContent,/Конфликт версии/);assert.match(details.textContent,/Публикация остановлена.*<Ошибка Git>/);
  assert.equal(links().length,0);assert.equal(publish(),undefined);
  await open(local);
  const lost=delayed();publish().click();assertLast(6,'publish',approved);
  replies.push(...responses(published,review));lost(undefined);await settle();
  assert.match(notice.textContent,/не подтверждён/);
  assert.equal(links()[0].href,pr.pullRequestUrl);assert.equal(publish(),undefined);
  await open(local);
  const reopened=delayed();publish().click();dialog.close();
  await open(local);assert.equal(publish().disabled,true);
  replies.push(...responses(published,review));reopened(reply(published));await settle();
  assert.equal(links()[0].href,pr.pullRequestUrl);assert.equal(refresh.disabled,false);
  assertLast(7,'publish',approved);assert.equal(replies.length,0);assert.equal(reviewTimers.size,0);
  dialog.close();
}
console.log('PASS scoped recovery and PR UI: one explicit POST per stage, safe GET-only evidence, canonical links, blocked, stale, uncertain and reopened states.');

// A published code PR is reviewed independently of the document PR workflow.
{
  const t = {...codeTask,taskId:'93'.repeat(16),taskStatus:'review',assigneeId:'foxy',workspaceAssigneeId:'foxy'};
  const developing = {...t,taskStatus:'in_progress'};
  const cap = {...codeCap,codePublication:{available:true,busy:false},codeReview:{available:true,busy:false,peerAvailable:true}};
  const applied = {...appliedCode,taskId:t.taskId,authorId:'foxy',reviewerId:'victor',publication:null,review:null};
  const publication = {status:'published',commitSha:'1'.repeat(40),pullRequestNumber:84,
    pullRequestUrl:'https://github.com/PlatonovLex/virtual-office/pull/84'};
  const pub = {...applied,publication};
  const queued = {status:'queued',taskId:t.taskId,workspaceId:pub.workspaceId,authorId:'foxy',reviewerId:'victor',
    documentRunId:pub.runId,documentSha256:pub.proposalSha256,
    commitSha:publication.commitSha,prNumber:84,prUrl:publication.pullRequestUrl,runId:null,decision:null,summary:null,
    findings:[],error:null,reviewId:null,reviewUrl:null};
  const running = {...queued,status:'running',runId:'2'.repeat(32)};
  const verdict = {...running,status:'verdict_ready',decision:'changes_requested',summary:'Исправить сортировку <b>0</b>',
    findings:['frontend/example.js, строка 9 — теряется нулевое значение']};
  const posted = {...verdict,status:'commented',reviewId:499,reviewUrl:queued.prUrl+'#pullrequestreview-499'};
  const approval = {...posted,decision:'approve',summary:'Проверил граничные случаи',findings:[]};
  const blocked = {...queued,status:'blocked',error:'Ревизия PR изменилась'};
  const path = '/api/engineering/tasks/'+t.taskId+'/code';
  const responses = (code,task=t,settings=cap) => [reply(task),reply(settings),reply({code}),reply({document:null})];
  const openSource = async (code,task=t,settings=cap) => {
    replies.push(...responses(code,task,settings));
    await context.openEngineeringTask(task.taskId,'Code review');
  };
  const state = review => ({...pub,review});
  const tick = review => fireTimer(path,reply({code:state(review)}));
  const request = () => find(details,'Передать Виктору на ревью');
  const combined = () => find(details,'Опубликовать и передать Виктору на ревью');
  const publishOnly = () => find(details,'Опубликовать ветку и открыть PR');
  const links = () => tags(details,'a');
  const startCount = posts().length;
  const body = {expectedWorkspaceId:t.workspaceId,runId:pub.runId,expectedProposalSha256:pub.proposalSha256};
  for (const flags of [{available:false,reason:'Ревью выключено'},{available:true,busy:true},
    {available:true,busy:false,peerAvailable:false}]) {
    await openSource(pub,t,{...cap,codeReview:flags});
    assert.ok(!request() || request().disabled); request()?.click();
  }
  assert.equal(posts().length,startCount);
  await openSource(pub);
  const start = request();
  assert.ok(start && !start.disabled);assert.match(details.textContent,/Один запрос AI.*комментарий в GitHub/);
  const accepted = delayed();
  start.click();start.click();assert.equal(posts().length,startCount+1);
  assert.equal(posts().at(-1).path,path+'/review');
  assert.deepEqual(JSON.parse(posts().at(-1).options.body),{...body,expectedCommit:queued.commitSha,prNumber:'84'});
  replies.push(...responses(state(queued)));
  accepted(reply(state(approval)));await settle();
  // Only the fresh GET, never a POST response, may assert a verdict or link.
  assert.equal(links().length,1);assert.match(details.textContent,/Ревью в очереди/);
  assert.equal(request(),undefined);assert.equal(reviewTimers.size,1);
  const file = tags(details,'details')[0]; file.open = true;
  await tick(running);assert.match(details.textContent,/Проверка изменений в GitHub/);
  assert.equal(file,tags(details,'details')[0]);assert.equal(file.open,true);
  await tick(verdict);assert.match(details.textContent,/Заключение готово.*<b>0<\/b>.*теряется нулевое значение/);
  assert.equal(tags(details,'b').length,0);assert.equal(links().length,1);
  await tick({...verdict,status:'posting'});assert.match(details.textContent,/Публикуется комментарий/);
  assert.doesNotMatch(details.textContent,/возвращена Фокси/);
  await tick(posted);assert.match(details.textContent,/Задача возвращена Фокси.*За слияние отвечает команда/);
  assert.equal(links()[1].href,posted.reviewUrl);assert.equal(links()[1].rel,'noopener noreferrer');assert.equal(links()[1].target,'_blank');
  assert.equal(reviewTimers.size,0);assert.equal(posts().length,startCount+1);
  await openSource(state(posted),developing);
  assert.equal(links().length,2);assert.equal(request(),undefined);assert.equal(combined(),undefined);
  assert.equal(publishOnly(),undefined);assert.match(details.textContent,/Задача возвращена Фокси/);
  await openSource(state(approval));assert.match(details.textContent,/Замечаний нет.*проверка QA.*За слияние отвечает команда/);
  await openSource(state(blocked));assert.match(details.textContent,/Ревью остановлено.*Ревизия PR изменилась/);
  assert.equal(links().length,1);assert.equal(request(),undefined);assert.equal(reviewTimers.size,0);
  await openSource(applied,developing);
  assert.ok(!combined().disabled && !publishOnly().disabled);
  const both=combined(), plain=publishOnly();
  replies.push(reply(state(queued)),...responses(state(queued)));
  both.click();plain.click();both.click();await settle();
  assert.equal(posts().length,startCount+2);assert.equal(posts().at(-1).path,path+'/publish-and-review');
  assert.deepEqual(JSON.parse(posts().at(-1).options.body),body);assert.equal(reviewTimers.size,1);
  dialog.close();assert.equal(reviewTimers.size,0);
  // The reciprocal pair is also supported. Do not reuse a stale request button.
  const other = {...t,assigneeId:'victor',workspaceAssigneeId:'victor'};
  await openSource({...pub,authorId:'victor',reviewerId:'foxy'},other);
  assert.equal(find(details,'Передать Фокси на ревью').disabled,false);
  start.click();assert.equal(posts().length,startCount+2);
  await openSource({...pub,authorId:'victor',reviewerId:'foxy',review:{...posted,authorId:'victor',reviewerId:'foxy'}},other);
  assert.match(details.textContent,/комментарий Фокси.*возвращена Виктору/);
  // No mismatched PR, revision, peer, verdict or remote link can be presented as verified.
  for (const forged of [
    {...posted,taskId:'abc'}, {...posted,workspaceId:'f'.repeat(32)}, {...posted,authorId:'victor'}, {...posted,reviewerId:'foxy'},
    {...posted,documentRunId:'4'.repeat(32)}, {...posted,documentSha256:'7'.repeat(64)},
    {...posted,runId:pub.runId}, {...posted,commitSha:'0'.repeat(40)}, {...posted,prNumber:85},
    {...posted,prUrl:posted.prUrl+'/files'}, {...posted,reviewId:500}, {...posted,reviewUrl:'javascript:void(0)'},
    {...posted,reviewUrl:posted.reviewUrl+'/'}, {...posted,decision:'approve'}, {...posted,status:'posting'},
    {...queued,runId:running.runId}, {...running,summary:'Неподтверждённое заключение'}, {...blocked,error:null}
  ]) {
    replies.push(reply(t),reply(cap),reply({code:state(forged)}));
    await context.openEngineeringTask(t.taskId,'Unverified evidence');
    assert.match(notice.textContent,/Не удалось/);assert.equal(links().length,0);
    assert.equal(request(),undefined);assert.equal(reviewTimers.size,0);
  }
  await openSource(state(running));await tick({...posted,runId:'f'.repeat(32)});
  assert.match(details.textContent,/Не удалось подтвердить состояние ревью/);
  assert.equal(links().length,1);assert.equal(reviewTimers.size,0);
  await openSource(state(running));const timeout = reviewTimers.entries().next().value;
  reviewTimers.delete(timeout[0]);const late = delayed();timeout[1]();dialog.close();
  await openSource(state(approval));late(reply({code:state(posted)}));await settle();
  assert.match(details.textContent,/проверка QA/);assert.doesNotMatch(details.textContent,/возвращена Фокси/);
  await openSource(pub);
  const lost = delayed();request().click();
  replies.push(...responses(pub));lost(undefined);await settle();
  assert.match(notice.textContent,/не подтверждён/);assert.equal(request(),undefined);
  dialog.close();await openSource(pub);assert.equal(request(),undefined);
  assert.equal(posts().length,startCount+3);assert.equal(reviewTimers.size,0);assert.equal(replies.length,0);
  dialog.close();

  // Corrections reuse the PR and fixed pair. A grant is off by default and scopes a
  // single server-side campaign, never a series of actions in the browser.
  const correct = () => find(details,'Исправить и перепроверить');
  const cycle = () => tags(details,'input').find(i => i.type==='checkbox');
  const support = (code,rounds=[]) => ({...code,rounds,correctionEnabled:rounds.length>0});
  const pendingRequest = support(pub);
  const needsChanges = support(state(posted));
  const reviewBody = {...body,expectedCommit:posted.commitSha,prNumber:String(posted.prNumber)};
  await openSource(support(state(approval)));
  assert.equal(correct(),undefined);assert.equal(cycle(),undefined);
  await openSource(pendingRequest);
  assert.equal(cycle().checked,false);assert.equal(cycle().disabled,false);
  assert.match(details.textContent,/до 3 раз.*6 дополнительных запросов AI.*ветку PR/);
  const once = request();
  replies.push(reply(support(state(queued))),...responses(support(state(queued))));
  once.click();once.click();await settle();
  assert.equal(posts().at(-1).path,path+'/review');
  await openSource(pendingRequest);
  cycle().checked=true;
  const authorized = request();
  const autoQueue={...support(state(queued)),correctionEnabled:true};
  replies.push(reply(autoQueue),...responses(autoQueue));
  authorized.click();authorized.click();await settle();
  assert.equal(posts().at(-1).path,path+'/review-cycle');
  assert.deepEqual(JSON.parse(posts().at(-1).options.body),reviewBody);
  assert.match(details.textContent,/Автоматическая доработка включена/);
  await fireTimer(path,reply({code:{...needsChanges,correctionEnabled:true}}));
  assert.equal(correct(),undefined);assert.equal(reviewTimers.size,1);
  await openSource(support(applied),developing);
  assert.equal(cycle().checked,false);cycle().checked=true;assert.ok(publishOnly());
  replies.push(reply(autoQueue),...responses(autoQueue));
  combined().click();await settle();
  assert.equal(posts().at(-1).path,path+'/publish-and-review-cycle');
  assert.deepEqual(JSON.parse(posts().at(-1).options.body),body);
  assert.equal(posts().length,startCount+6);
  const nextCommit = n => String(n+2).repeat(40);
  const nextDigest = n => String(n+4).repeat(64);
  const nextReview = (n,r=posted) => ({...r,commitSha:nextCommit(n),documentSha256:nextDigest(n),
    runId:r.runId ? String(n+4).repeat(32) : null,
    reviewId:r.reviewId ? 499+n : null,reviewUrl:r.reviewId ? queued.prUrl+'#pullrequestreview-'+(499+n) : null});
  const round = (number,status='commented') => ({number,status,priorReview:number===1?posted:nextReview(number-1),
    previousCommit:number===1?posted.commitSha:nextCommit(number-1),
    commitSha:['queued','authoring','proposed','committing'].includes(status)?null:nextCommit(number),
    authorRunId:status==='queued'?null:'a'+String(number).repeat(31),error:null});
  const version = (n,rounds,r=posted) => ({...support(pub,rounds),proposalSha256:nextDigest(n),
    publication:{...publication,commitSha:nextCommit(n)},review:r ? nextReview(n,r) : null,
    changes:[{...after,sha256:nextDigest(n),content:'// исправление '+n}]});
  const pollState = code => fireTimer(path,reply({code}));
  const r1 = round(1), r2=round(2), r3=round(3,'escalated');
  const queuedFix=support(needsChanges,[round(1,'queued')]);
  await openSource(needsChanges,developing);
  assert.ok(correct()&&!correct().disabled);assert.equal(cycle(),undefined);
  assert.match(details.textContent,/До трёх раундов.*До 6 запросов AI.*Стив/);
  const startCorrection = correct();
  replies.push(reply(queuedFix),...responses(queuedFix,developing));
  startCorrection.click();startCorrection.click();await settle();
  assert.equal(posts().at(-1).path,path+'/correct');
  assert.deepEqual(JSON.parse(posts().at(-1).options.body),reviewBody);
  assert.equal(correct(),undefined);assert.match(details.textContent,/Доработка 1 из 3.*Исправления в очереди/);
  assert.equal(links()[1].href,posted.reviewUrl);
  tags(details,'details')[0].open = true;
  tags(details,'details').at(-1).open = true;
  for (const stage of ['authoring','proposed','committing','pushing']) {
    await pollState(support(needsChanges,[round(1,stage)]));
    assert.equal(correct(),undefined);assert.equal(request(),undefined);assert.equal(reviewTimers.size,1);
    assert.equal(tags(details,'details').at(-1).open,true);
  }
  await pollState(version(1,[round(1,'reviewing')],null));
  assert.equal(request(),undefined);assert.equal(tags(details,'details')[0].open,true);
  assert.match(details.textContent,/исправление 1.*Повторное ревью/);
  await pollState(version(1,[round(1,'reviewing')],queued));
  await pollState(version(1,[round(1,'reviewing')],running));
  await pollState(version(1,[r1,round(2,'queued')]));
  assert.match(details.textContent,/Доработка 2 из 3/);assert.equal(links().length,3);
  await pollState(version(2,[r1,r2,round(3,'queued')]));
  assert.equal(links().length,4);assert.equal(correct(),undefined);
  await pollState(version(3,[r1,r2,r3]));
  assert.match(details.textContent,/исправление 3.*Доработка 3 из 3.*переданы Стиву/);
  assert.equal(links().length,5);assert.equal(correct(),undefined);assert.equal(reviewTimers.size,0);
  startCorrection.click();assert.equal(posts().length,startCount+7);
  await openSource(version(1,[r1],approval));assert.match(details.textContent,/Следующий шаг — проверка QA/);
  assert.equal(links().length,3);assert.equal(reviewTimers.size,0);
  const clean=version(1,[r1],approval);
  const qa={taskId:t.taskId,cardId:'3'.repeat(32),commitSha:clean.publication.commitSha,prNumber:clean.publication.pullRequestNumber,
    runId:'4'.repeat(32),status:'passed',report:{decision:'passed',commitSha:clean.publication.commitSha,checks:['Проверка покрытия'],defects:[]}};
  await openSource({...clean,qa:[qa]});
  assert.match(details.textContent,/QA пройдено.*передано Стиву.*Проверка покрытия/);
  assert.doesNotMatch(details.textContent,/Автоматические тесты не запускаются/);
  const steps=['steve','kitty','sam'].map((employee,i)=>({stage:i+1,employee,status:i===2?'ready':'approve',
    runId:String(i+1).repeat(32),summary:'Этап '+(i+1)}));
  await openSource({...clean,qa:[{...qa,acceptance:[{...steps[0],status:'running',summary:null}]}]});
  assert.equal(reviewTimers.size,1);
  await pollState({...clean,qa:[{...qa,acceptance:steps}]});
  assert.match(details.textContent,/Стив · техническая оценка.*Китти · продуктовая приёмка.*Сэм · итог команды.*Приёмка пройдена/);
  assert.equal(reviewTimers.size,0);
  await openSource({...clean,qa:[{...qa,acceptance:steps,merge:{status:'pending',reason:'Ждём CI'}}]});
  assert.match(details.textContent,/Ждём CI/);
  assert.doesNotMatch(details.textContent,/В main · задача завершена/);
  await openSource({...clean,qa:[{...qa,acceptance:steps,merge:{status:'merged',mergeSha:'9'.repeat(40)}}]});
  assert.match(details.textContent,/В main · задача завершена.*Коммит в main.*99999999/);
  assert.doesNotMatch(details.textContent,/решению владельца|выполняется вручную/);
  await openSource({...clean,qa:[{...qa,acceptance:steps,changedHead:'7'.repeat(40)}]});
  assert.doesNotMatch(details.textContent,/Приёмка пройдена|Начать приёмку/);
  assert.match(details.textContent,/История.*требуется новое ревью и QA/);
  await openSource({...clean,qa:[{...qa,status:'defect',report:{...qa.report,decision:'defect',defects:['Ошибка сортировки']}}]});
  assert.match(details.textContent,/Найден дефект.*Ошибка сортировки/);
  // A different client starts the review or the correction while this card is idle.
  assert.match(app,/observeEngineeringTaskEvents\(unseen\)/);
  const external = (kind,taskId=t.taskId) => context.observeEngineeringTaskEvents([{taskId,type:'engineering.code.'+kind}]);
  await openSource(needsChanges,developing);
  tags(details,'details')[0].open=true;
  external('correction_requested','other');assert.equal(reviewTimers.size,0);
  external('correction_requested');external('correcting');
  await pollState(queuedFix);
  assert.equal(correct(),undefined);
  external('corrected');assert.equal(reviewTimers.size,1);
  await pollState(version(1,[r1],approval));
  assert.equal(tags(details,'details')[0].open,true);
  assert.match(details.textContent,/Следующий шаг — проверка QA/);assert.equal(reviewTimers.size,0);
  await openSource(pendingRequest);
  external('review_queued');
  await pollState(autoQueue);
  assert.equal(request(),undefined);assert.equal(reviewTimers.size,1);
  await pollState({...support(state(approval)),correctionEnabled:true});
  assert.match(details.textContent,/Следующий шаг — проверка QA/);
  dialog.close();external('review_commented');assert.equal(reviewTimers.size,0);
  assert.equal(posts().length,startCount+7);
  await openSource(support(needsChanges,[{...round(1,'queued'),status:'blocked',error:'Ветка изменилась'}]),developing);
  assert.match(details.textContent,/Доработка остановлена.*Ветка изменилась/);assert.equal(reviewTimers.size,0);
  assert.equal(correct(),undefined);
  for (const invalid of [
    version(1,[{...r1,priorReview:approval}]),version(1,[{...r1,number:2}]),
    version(1,[{...r1,status:'escalated'}]),version(1,[{...r1,authorRunId:posted.runId}]),
    version(1,[{...r1,status:'pushing'}]),version(1,[{...r1,status:'authoring'}]),
    version(1,[{...r1,priorReview:{...posted,reviewUrl:'https://other.invalid/'}}]),
    version(1,[{...r1,priorReview:{...posted,documentSha256:'short'}}]),version(1,[{...r1,commitSha:r1.previousCommit}]),
    version(2,[r1,{...r2,previousCommit:posted.commitSha}]),version(3,[r1,r2,r3,r3]),
    version(3,[r1,r2,r3],approval),version(1,[r1],running)
  ]) {
    replies.push(reply(t),reply(cap),reply({code:invalid}));
    await context.openEngineeringTask(t.taskId,'Invalid correction lineage');
    assert.match(notice.textContent,/Не удалось/);assert.equal(links().length,0);assert.equal(correct(),undefined);
  }
  await openSource(queuedFix,developing);
  await pollState(version(1,[{...r1,priorReview:{...posted,summary:'Подмена'}}],approval));
  assert.match(details.textContent,/Не удалось подтвердить состояние ревью/);assert.equal(reviewTimers.size,0);
  assert.equal(posts().length,startCount+7);assert.equal(replies.length,0);
  dialog.close();
}
console.log('PASS source peer review UI: one-shot and combined handoff, GET-only polling, trusted COMMENT, immutable pair, revision mismatch, rework, QA and lost response.');
console.log('PASS scoped corrections UI: opt-in review cycles, one three-round grant, linked revision history, no repeat on refresh, pending QA, blocking and escalation.');
