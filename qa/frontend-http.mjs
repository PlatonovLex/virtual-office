#!/usr/bin/env node
// HTTP asset delivery only. Does not render the browser or execute client JavaScript.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
const base=new URL(process.argv[2]??'http://127.0.0.1:5187');
assert(['localhost','127.0.0.1','[::1]'].includes(base.hostname),'Local API only');
try{
  for(const [route,file,mime] of [
    ['/','index.html',/^text\/html\b/i],
    ['/app.css','app.css',/^text\/css\b/i],
    ['/app.js','app.js',/^(?:text|application)\/(?:javascript|ecmascript)\b/i],
    ['/engineering.js','engineering.js',/^(?:text|application)\/(?:javascript|ecmascript)\b/i],
    ['/engineering-task.js','engineering-task.js',/^(?:text|application)\/(?:javascript|ecmascript)\b/i],
    ['/team-work.js','team-work.js',/^(?:text|application)\/(?:javascript|ecmascript)\b/i],
  ]){
    const response=await fetch(new URL(route,base),{signal:AbortSignal.timeout(10_000)});
    assert.equal(response.status,200,`${route} must return HTTP 200`);
    assert(mime.test(response.headers.get('content-type')??''),`${route} unexpected content-type ${response.headers.get('content-type')}`);
    const bytes=Buffer.from(await response.arrayBuffer());
    assert.deepEqual(bytes,await readFile(new URL(`../frontend/${file}`,import.meta.url)),`${route} differs from expected frontend source`);
    console.log(`PASS GET ${route}: 200, ${response.headers.get('content-type')}, source bytes match (${bytes.length} bytes)`);
  }
}catch(error){console.error(`FAIL frontend HTTP: ${error.message}`);process.exitCode=1;}
