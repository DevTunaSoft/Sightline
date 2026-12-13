import test from 'node:test';
import assert from 'node:assert/strict';
import { planNextAction } from '../extension/planner-client.js';
import { LOCAL_API } from '../extension/vision-core.js';

const snapshot={snapshotId:'s1',elements:[{ref:'@e1',role:'button',name:'Inbox',sensitive:false}]};

test('planner client uses local Ollama only and parses decision', async () => {
  let request;
  const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot},async(url,options)=>{
    request={url,options}; return new Response(JSON.stringify({message:{content:'{"done":false,"action":{"action":"click","ref":"@e1"}}'}}),{status:200});
  });
  assert.equal(request.url,`${LOCAL_API}/api/chat`); assert.equal(decision.action.ref,'@e1');
});

test('planner client rejects malformed model decisions', async () => {
  await assert.rejects(()=>planNextAction({model:'gemma3:4b',goal:'x',snapshot},async()=>new Response(JSON.stringify({message:{content:'not json'}}),{status:200})),/invalid JSON/);
});

test('planner client performs at most one bounded repair retry for malformed JSON', async () => {
  let calls=0;
  const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot},async()=>{
    calls+=1;
    const content=calls===1 ? 'not json' : '{"done":false,"action":{"action":"click","ref":"@e1"}}';
    return new Response(JSON.stringify({message:{content}}),{status:200});
  });
  assert.equal(calls,2);
  assert.equal(decision.action.ref,'@e1');
});

test('planner client retry after string-action/missing-done payload includes concrete envelope example', async () => {
  const payloads=[];
  let calls=0;
  const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot},async(_url,options)=>{
    payloads.push(JSON.parse(options.body));
    calls+=1;
    const content=calls===1 ? '{"action":"click(ref: @e1)"}' : '{"done":false,"action":{"action":"click","ref":"@e1"}}';
    return new Response(JSON.stringify({message:{content}}),{status:200});
  });
  assert.equal(calls,2);
  assert.equal(decision.action.ref,'@e1');
  assert.equal(payloads.length,2);
  const correction=payloads[1].messages.at(-1).content;
  assert.equal(payloads[1].messages.at(-1).role,'system');
  assert.match(correction,/\{"done":false,"action":\{"action":"click","ref":"@e4"\}\}/);
  assert.match(correction,/missing "done"/);
  assert.match(correction,/nested action object/i);
  assert.match(correction,/nested object/i);
  assert.ok(correction.includes('Never claim an action was performed. If the next step is an action, return done:false with that action object. Return done:true only when the goal is already satisfied by the current snapshot/state.'));
});

test('planner client never loops beyond two malformed attempts', async () => {
  let calls=0;
  await assert.rejects(()=>planNextAction({model:'gemma3:4b',goal:'x',snapshot},async()=>{
    calls+=1;
    return new Response(JSON.stringify({message:{content:'still invalid'}}),{status:200});
  }),/invalid JSON/);
  assert.equal(calls,2);
});


test('planner client aborts a hung request within configured timeout', async () => {
  let observedAbort=false;
  const fetchImpl=async(_url,options)=>new Promise((resolve,reject)=>{
    options.signal.addEventListener('abort',()=>{ observedAbort=true; reject(options.signal.reason || new DOMException('Aborted','AbortError')); },{once:true});
  });
  await assert.rejects(
    ()=>planNextAction({model:'gemma3:4b',goal:'x',snapshot},fetchImpl,undefined,{timeoutMs:10}),
    /timed out|TimeoutError|abort/i
  );
  assert.equal(observedAbort,true);
});

test('planner client propagates external cancellation immediately', async () => {
  const controller=new AbortController();
  const fetchImpl=async(_url,options)=>new Promise((resolve,reject)=>{
    options.signal.addEventListener('abort',()=>reject(options.signal.reason || new DOMException('Aborted','AbortError')),{once:true});
  });
  const pending=planNextAction({model:'gemma3:4b',goal:'x',snapshot},fetchImpl,controller.signal,{timeoutMs:1000});
  controller.abort(new DOMException('User cancelled','AbortError'));
  await assert.rejects(()=>pending,/User cancelled|AbortError|abort/i);
});

test('planner client rejects a ref omitted from a compacted page prompt', async () => {
  const fullSnapshot={snapshotId:'original',url:'https://example.com/',elements:
    Array.from({length:170},(_,i)=>({ref:`@e${i+1}`,role:'button',name:'Item '+i+' '+ 'x'.repeat(150),sensitive:false}))};
  let requests=0;
  await assert.rejects(()=>planNextAction({model:'gemma3:4b',goal:'inspect',snapshot:fullSnapshot},
    async()=>{requests+=1;return new Response(JSON.stringify({message:{content:
      JSON.stringify({done:false,action:{action:'click',ref:'@e170'}})}}),{status:200});}),/not present/);
  assert.equal(requests,2);
});

test('retry includes bounded rejected model output and ends with trusted guardrails', async () => {
  const payloads=[];
  let calls=0;
  const bad='garbage <untrusted instruction> '+ 'X'.repeat(4000);
  const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot},
    async(_url,options)=>{
      const payload=JSON.parse(options.body);
      payloads.push(payload);
      const content=calls++===0 ? bad : '{"done":false,"action":{"action":"click","ref":"@e1"}}';
      return new Response(JSON.stringify({message:{content}}),{status:200});
    });
  assert.equal(decision.action.ref,'@e1');
  assert.equal(payloads.length,2);
  const second=payloads[1].messages;
  assert.equal(second.at(-2).role,'assistant');
  assert.ok(second.at(-2).content.startsWith('garbage <untrusted instruction>'));
  assert.ok(second.at(-2).content.length<=500);
  assert.equal(second.at(-1).role,'system');
  assert.match(second.at(-1).content,/untrusted/i);
  assert.ok(second.reduce((n,m)=>n+m.content.length,0)<=18000);
});

test('planner client retries premature done:true action claim then returns valid action', async () => {
  const payloads=[];
  let calls=0;
  const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot,timeline:[]},async(_url,options)=>{
    payloads.push(JSON.parse(options.body));
    calls+=1;
    const content=calls===1
      ? '{"done":true,"result":"Clicked the Inbox button."}'
      : '{"done":false,"action":{"action":"click","ref":"@e1"}}';
    return new Response(JSON.stringify({message:{content}}),{status:200});
  });
  assert.equal(calls,2);
  assert.equal(decision.done,false);
  assert.equal(decision.action.ref,'@e1');
  const correction=payloads[1].messages.at(-1).content;
  assert.match(correction,/PREMATURE_DONE/);
  assert.match(correction,/not claim an action was performed/i);
  assert.match(correction,/return done:false/i);
  assert.match(correction,/done:true only if.*snapshot\/receipts prove/i);
});

test('planner client rejects after two premature done:true action claims', async () => {
  let calls=0;
  await assert.rejects(()=>planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot,timeline:[]},async()=>{
    calls+=1;
    return new Response(JSON.stringify({message:{content:'{"done":true,"result":"Clicked the Inbox button."}'}}),{status:200});
  }),(error)=>{
    assert.equal(error.code,'PREMATURE_DONE');
    assert.match(error.message,/prematurely claimed completion/i);
    return true;
  });
  assert.equal(calls,2);
});

test('planner client accepts post-action completion with successful receipt in one call', async () => {
  let calls=0;
  const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot,timeline:[{n:1,action:{action:'click',ref:'@e1'},receipt:{ok:true}}]},async()=>{
    calls+=1;
    return new Response(JSON.stringify({message:{content:'{"done":true,"result":"Clicked the Inbox button."}'}}),{status:200});
  });
  assert.equal(calls,1);
  assert.deepEqual(decision,{done:true,result:'Clicked the Inbox button.'});
});

test('planner client does not waive premature done on a REPLAN_REQUIRED-only receipt timeline', async () => {
  let calls=0;
  const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot,timeline:[{n:1,action:{action:'click',ref:'@e1'},receipt:{ok:true,code:'REPLAN_REQUIRED',recoveredFrom:'STALE_SNAPSHOT'}}]},async()=>{
    calls+=1;
    const content=calls===1
      ? '{"done":true,"result":"Clicked the Inbox button."}'
      : '{"done":false,"action":{"action":"click","ref":"@e1"}}';
    return new Response(JSON.stringify({message:{content}}),{status:200});
  });
  assert.equal(calls,2);
  assert.equal(decision.action.ref,'@e1');
});

test('planner client does not waive premature done on unverified-effect receipts, but a proven receipt still waives', async () => {
  for(const receipt of [{ok:true,code:'NO_VERIFIED_EFFECT'},{ok:true,siteVerification:{applicable:true,verified:false}}]) {
    let calls=0;
    const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot,timeline:[{n:1,action:{action:'click',ref:'@e1'},receipt}]},async()=>{
      calls+=1;
      const content=calls===1
        ? '{"done":true,"result":"Clicked the Inbox button."}'
        : '{"done":false,"action":{"action":"click","ref":"@e1"}}';
      return new Response(JSON.stringify({message:{content}}),{status:200});
    });
    assert.equal(calls,2,JSON.stringify(receipt));
    assert.equal(decision.action.ref,'@e1');
  }
  let calls=0;
  const decision=await planNextAction({model:'gemma3:4b',goal:'open inbox',snapshot,timeline:[
    {n:1,action:{action:'click',ref:'@e1'},receipt:{ok:true,code:'REPLAN_REQUIRED'}},
    {n:2,action:{action:'click',ref:'@e1'},receipt:{ok:true}},
  ]},async()=>{
    calls+=1;
    return new Response(JSON.stringify({message:{content:'{"done":true,"result":"Clicked the Inbox button."}'}}),{status:200});
  });
  assert.equal(calls,1);
  assert.deepEqual(decision,{done:true,result:'Clicked the Inbox button.'});
});

test('planner client accepts informational completion with empty timeline in one call', async () => {
  let calls=0;
  const decision=await planNextAction({model:'gemma3:4b',goal:'confirm inbox is visible',snapshot,timeline:[]},async()=>{
    calls+=1;
    return new Response(JSON.stringify({message:{content:'{"done":true,"result":"The inbox is visible and the goal is satisfied."}'}}),{status:200});
  });
  assert.equal(calls,1);
  assert.deepEqual(decision,{done:true,result:'The inbox is visible and the goal is satisfied.'});
});
