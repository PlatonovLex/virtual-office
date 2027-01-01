import assert from 'node:assert/strict';
import vm from 'node:vm';
import {readFileSync} from 'node:fs';
import {randomUUID} from 'node:crypto';

const nodes = {};
const posts = [];
let tick;
let cycle = null;
const node = key => nodes[key] ??= {
  addEventListener(type,fn) { this[type]=fn; }, showModal() {}
};
const settle = () => new Promise(resolve => setImmediate(resolve));
vm.runInNewContext(readFileSync(new URL('../backlog.js',import.meta.url),'utf8'),{
  document:{getElementById:id=>node(id.slice(8))},
  crypto:{randomUUID}, AbortSignal, setInterval(fn) { tick=fn; },
  async fetch(url,opts) {
    if (url==='/api/engineering/backlog/recovery') {
      posts.push(JSON.parse(opts.body));
      cycle={series:'batch',phase:'assess',active:true,iteration:2,note:'PO review'};
      return {ok:true,json:async()=>cycle};
    }
    if (url==='/api/engineering/backlog/stop') {
      posts.push(JSON.parse(opts.body));
      return {ok:true};
    }
    assert.equal(url,'/api/engineering/backlog');
    if (opts.method === 'POST') {
      posts.push(JSON.parse(opts.body));
      if (posts.length===1) throw new Error('simulated disconnect');
      cycle={phase:'select',active:true,note:'Planning'};
      return {ok:true,json:async()=>cycle};
    }
    return {ok:true,json:async()=>({cycle})};
  }
});
await settle();
node('details').click();
await settle();
const submit = () => node('form').submit({preventDefault(){}});
await submit();
assert.equal(posts.length,0);
for(let i=0;i<2;i++) {
  node('allow').checked=true;
  node('allow').change();
  await Promise.all([submit(),submit()]);
  await settle();
}
assert.equal(posts.length,2);
assert.deepEqual(Object.keys(posts[0]),['clientId']);
assert.deepEqual(posts[0],posts[1]);
assert.equal(node('form').hidden,true);
cycle={phase:'merged',active:false,note:'<b>OK</b>',prNumber:42,mergeSha:'123456789'};
tick();
await settle();
assert.equal(node('state').textContent,'<b>OK</b>');
assert.equal(node('pr').href,'https://github.com/PlatonovLex/virtual-office/pull/42');
assert.equal(node('form').hidden,false);
assert.equal(node('start').disabled,true);
node('allow').checked=true;
node('queue').checked=true;
node('queue').change();
assert.equal(node('allow').checked,false);
node('allow').checked=true;
await submit();
await settle();
assert.equal(posts.length,3);
assert.notEqual(posts[2].clientId,posts[0].clientId);
assert.equal(node('stop').hidden,false);
assert.match(node('progress').textContent,/2 из 3/);
await node('stop').click();
assert.deepEqual(posts[3],{series:'batch'});
console.log('PASS backlog UI consent, idempotent submission and merge status');
