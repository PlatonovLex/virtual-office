// Regression check of profile rendering primitives with a minimal DOM stand-in.
// Actual viewport and scrolling require a browser; this test does not contact a server.
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';

class Element {
  constructor(tag='div'){this.tagName=tag.toUpperCase();this.children=[];this.dataset={};this.style={};this.scrollTop=0;this.replacements=0;this.value='';this._text='';}
  set textContent(value){this._text=String(value);this.children=[];}
  get textContent(){return this._text+this.children.map(x=>x.textContent).join('');}
  append(...items){this.children.push(...items);}
  replaceChildren(...items){this.replacements++;this.children=[...items];this._text='';}
  closest(){return this.pane||null;}
  getContext(){return {};}
  addEventListener(name,fn){(this.events??={})[name]=fn;}
}
const html=new Map(),document={
  getElementById(id){if(!html.has(id))html.set(id,new Element());return html.get(id);},
  querySelectorAll:()=>[],createElement:tag=>new Element(tag),createTextNode:text=>({textContent:text})
};
const src=await readFile(new URL('../app.js',import.meta.url),'utf8');
const boot='requestAnimationFrame(drawFrame);connect();';
assert.ok(src.includes(boot));
const sandbox=vm.createContext({document,console,Date,Math,AbortSignal,URLSearchParams,setTimeout,clearTimeout});
vm.runInContext(src.replace(boot,''),sandbox);
const evaluate=source=>vm.runInContext(source,sandbox);
const officeHtml=await readFile(new URL('../index.html',import.meta.url),'utf8');
assert.match(officeHtml,/id="open-product-chat"[^>]*>Обсудить с Китти</);
evaluate('var productActions=[];var originalFns=[getAgent,selectAgent,selectProfileTab];getAgent=id=>({id});selectAgent=id=>productActions.push(id);selectProfileTab=tab=>productActions.push(tab)');
document.getElementById('owner-chat-composer').querySelector=()=>({focus:()=>evaluate('productActions.push("focus")')});
document.getElementById('open-product-chat').events.click();
assert.equal(evaluate('productActions.join(",")'),'kitty,chat,focus');
evaluate('[getAgent,selectAgent,selectProfileTab]=originalFns');
const pane=new Element(),host=new Element();host.pane=pane;pane.scrollTop=420;
sandbox.testHost=host;
assert.equal(evaluate("updateProfileRegion(testHost,{result:'first'},()=>[node('p','','first')])"),true);
const original=host.children[0];
assert.equal(evaluate("updateProfileRegion(testHost,{result:'first'},()=>{throw Error('Redundant redraw')})"),false);
assert.equal(host.children[0],original);
assert.equal(host.replacements,1);
assert.equal(pane.scrollTop,420);
assert.equal(evaluate("updateProfileRegion(testHost,{result:'changed'},()=>[node('p','','changed')])"),true);
assert.equal(pane.scrollTop,420);
assert.equal(evaluate("selectedProfileRun([{id:'new'},{id:'reading'}],'reading').id"),'reading');
assert.equal(evaluate("selectedProfileRun([{id:'new'},{id:'old'}],null).id"),'new');
assert.equal(evaluate("selectedProfileRun([],null)"),null);

sandbox.markdown=[
  '# Review', '', '**Safe** output <script>alert(1)</script>', '', '- Bullet',
  '', '| Tool | Status |', '|---|---|', '| Search | Allowed |', '',
  '~~~js', 'const x = "<tag>";', '~~~'
].join('\n');
const result=evaluate('renderResultDocument(markdown)');
assert.deepEqual(result.children.map(x=>x.tagName),['H3','P','UL','TABLE','PRE']);
assert.match(result.textContent,/<script>alert\(1\)<\/script>/);
assert.equal(result.children[1].children[0].tagName,'STRONG');
assert.equal(result.children[3].children[1].children[0].children[1].textContent,'Allowed');
assert.equal(result.children[4].textContent,'const x = "<tag>";');
// Blocked is a separate office state: do not render the sleeping marker.
assert.equal(evaluate("agentBlockReason({status:'blocked',statusReason:'Лимит серии исчерпан'})"),'Лимит серии исчерпан');
assert.match(evaluate("agentBlockReason({status:'blocked'})"),/Требуется решение/);
assert.match(evaluate("agentBlockReason({status:'blocked',statusReason:'x'.repeat(501)})"),/Требуется решение/);
assert.match(src,/blockReason=status==='blocked'\?agentBlockReason\(a\):null/);
const marks=[];
sandbox.mark=value=>marks.push(value);
sandbox.requestAnimationFrame=()=>{};
evaluate(`floor=()=>{};drawSprite=()=>{};label=()=>{};rect=()=>{};posOf=()=>({x:20,y:30,walking:false,talking:false});
ctx.fillText=mark; state.agents=[{id:'victor',name:'Виктор',status:'blocked'}];animations.clear();selection=null;drawFrame(0)`);
assert.deepEqual(marks,['!'],'Blocked employee uses the distinct exclamation marker');
marks.length=0;
evaluate("state.agents[0].status='idle';drawFrame(0)");
assert.deepEqual(marks,['zzz'],'Only genuine idle displays the sleeping marker');
console.log('PASS profile UI primitives: stable DOM, preserved scroll, pinned run selection, safe Markdown headings/lists/tables/code. DOM stand-in; no provider calls.');
console.log('PASS blocked office status: actual backend reason, amber/red marker distinct from idle zzz. Canvas stand-in; no visual claim.');
