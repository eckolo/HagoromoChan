import assert from 'node:assert/strict';
import {prepareCloudSendBoundary,observeCloudSend,invokeCloudSend,handleCloudSendWake} from './cloud-send-worker.mjs';
const target={threadId:'10000000-0000-4000-8000-000000000001',kind:'work',
  identity:{provider:'chatgpt',accountScope:'owner-fixture',conversationId:'20000000-0000-4000-8000-000000000001'}};
const cfg={accountScope:'owner-fixture',grantBinding:'send-grant-fixture'};
const op={grantBinding:cfg.grantBinding,intent:{requestId:'30000000-0000-4000-8000-000000000001',
  origin:'userSsp',target,text:'日本語\nexact unmodified prompt'}};
function native(d){return {isError:false,content:[{type:'text',text:JSON.stringify(d)}]};}
function turn(id,body,status='completed',extra={}){
  return {id,status,items:[{type:'userMessage',id:id+'-user',content:[{type:'text',text:body}]},
    {type:'agentMessage',id:id+'-agent',text:'answer'}],...extra};}
const old=turn('old','old prompt'), sent=turn('new',op.intent.text), direct=turn('direct','other input');
function readFixture(turns,opts={}){
  return async args=>{
    assert.equal(args.threadId,target.identity.conversationId);
    assert.equal(args.turnLimit,1);
    let index=args.cursor===undefined?0:Number(args.cursor);
    let t=turns[index];
    return native({schemaVersion:1,thread:{id:target.identity.conversationId,kind:'chatgpt',isWork:true,status:{type:'idle'}},
      page:{order:'newest_first',hasMore:index+1<turns.length,nextCursor:index+1<turns.length?String(index+1):null},
      turns:t?[t]:[],...opts});
  };
}
const boundary=await prepareCloudSendBoundary(op,cfg,{readThread:readFixture([old])});
const truncatedOld={...old,items:old.items.map(x=>({...x,truncated:true}))};
assert.deepEqual(await prepareCloudSendBoundary(op,cfg,{readThread:readFixture([truncatedOld])}),boundary);
assert.deepEqual(boundary,{latestTurnId:'old',knownTurnIds:['old'],knownUserIds:['old-user'],verifiedEmpty:false});
let evidence=await observeCloudSend(op,cfg,{readThread:readFixture([direct,sent,old])},boundary);
assert.equal(evidence.completeRange,true);assert.equal(evidence.newTurns.length,2);
assert.equal(evidence.newTurns[1].userText,op.intent.text);
assert.equal(evidence.newTurns[1].completed,true);
assert.deepEqual(evidence.newTurns[1].completeAgentIds,['new-agent']);
assert.equal(evidence.newTurns[1].agentItemCount,1);
const unrelatedIncomplete={...direct,items:direct.items.map(x=>x.type==='agentMessage'?{...x,truncated:true}:x)};
const mixed=await observeCloudSend(op,cfg,{readThread:readFixture([unrelatedIncomplete,sent,old])},boundary);
assert.equal(mixed.completeRange,true);assert.equal(mixed.newTurns[0].allItemsKnown,true);
assert.deepEqual(mixed.newTurns[0].completeAgentIds,[]);
assert.equal((await observeCloudSend(op,cfg,{readThread:readFixture([direct,sent])},boundary)).completeRange,false);
assert.equal((await observeCloudSend(op,cfg,{readThread:readFixture([sent,old],{
  thread:{id:'wrong',kind:'chatgpt',isWork:true,status:{type:'idle'}}})},boundary)).completeRange,false);
const partial={...sent,items:sent.items.map(x=>x.type==='userMessage'?{...x,truncated:true}:x)};
assert.equal((await observeCloudSend(op,cfg,{readThread:readFixture([partial,old])},boundary)).newTurns[0].userTextComplete,false);
let n=0;const changing=async args=>{n++;return readFixture(n>=3?[direct,sent,old]:[sent,old])(args);};
assert.equal((await observeCloudSend(op,cfg,{readThread:changing},boundary)).completeRange,false);
await assert.rejects(prepareCloudSendBoundary(op,{...cfg,accountScope:'other'},{readThread:readFixture([old])}));
let externalCalls=0,claimed=false,finished=[];
const io={claim:async args=>{const first=!claimed;claimed=true;return {...args,claimed:first,intent:op.intent};},
  sendThread:async args=>{externalCalls++;assert.deepEqual(args,{threadId:target.identity.conversationId,prompt:op.intent.text});
    // Simulate timeout after external acceptance.
    throw Error('timeout');},
  finish:async result=>finished.push(result)};
assert.equal((await invokeCloudSend(op,cfg,io)).delivery,'unknown');
assert.equal((await invokeCloudSend(op,cfg,io)).state,'not_claimed');
assert.equal(externalCalls,1);assert.equal(finished.length,1);
assert.equal((await invokeCloudSend({...op,intent:{...op.intent,origin:'dotSent'}},cfg,io)).state,'metadata_only');
assert.equal(externalCalls,1);
let lost=false;
const lostClaim={...io,claim:async()=>{lost=true;throw Error('response lost');}};
assert.equal((await invokeCloudSend(op,cfg,lostClaim)).state,'claim_unconfirmed');
assert.equal(lost,true);assert.equal(externalCalls,1);
const acceptedIo={...io,claim:async args=>({...args,claimed:true,intent:op.intent}),sendThread:async args=>native({threadId:args.threadId})};
assert.equal((await invokeCloudSend(op,cfg,acceptedIo)).delivery,'accepted');
const wrongIo={...io,claim:async args=>({...args,claimed:true,intent:op.intent}),sendThread:async()=>native({threadId:'other'})};
assert.equal((await invokeCloudSend(op,cfg,wrongIo)).delivery,'unknown');
const event={name:'cloud.send.requested',eventId:'cloud_send_40000000-0000-4000-8000-000000000001',data:{
  channel_id:'hagoromo-cloud-sender',session_id:'50000000-0000-4000-8000-000000000001',
  request_id:op.intent.requestId,operation_id:'40000000-0000-4000-8000-000000000001'}};
let pendingReads=0;
const workerIo={...io,getPending:async()=>{pendingReads++;return null;}};
assert.equal((await handleCloudSendWake(event,cfg,workerIo)).state,'unconfirmed_operation');
assert.equal(pendingReads,1);assert.equal(externalCalls,1);
assert.equal((await handleCloudSendWake({...event,data:{...event.data,channel_id:'hagoromo-mini'}},cfg,workerIo)).state,'ignored');
assert.equal(pendingReads,1);

const exactOp={...op,phase:'send',sessionId:event.data.session_id,operationId:event.data.operation_id,boundary};
async function preclaimFixture(phase,readData,reason,opts={}){
  const current={...exactOp,phase};
  let claims=0,sends=0,stops=0,prepares=0,finished=0;
  const fake={
    getPending:async()=>current,readThread:readData,
    completeBoundary:async a=>{prepares++;assert.deepEqual(a.boundary,boundary);},
    claim:async a=>{claims++;return {...a,claimed:true,intent:current.intent};},
    sendThread:async a=>{sends++;assert.deepEqual(a,{threadId:target.identity.conversationId,prompt:op.intent.text});return native({threadId:a.threadId});},
    finish:async()=>{finished++;},
    stopUnclaimed:async a=>{stops++;assert.equal(a.reason,reason);assert.deepEqual(a.intent,current.intent);
      assert.equal(a.sessionId,event.data.session_id);assert.equal(a.operationId,event.data.operation_id);
      assert.equal(a.requestId,current.intent.requestId);assert.equal(a.grantBinding,cfg.grantBinding);
      assert.deepEqual(a.target,target);if(opts.lost)throw Error('preclaim receipt lost');return {accepted:true};}
  };
  if(opts.old)delete fake.stopUnclaimed;
  const r=await handleCloudSendWake(event,cfg,fake);
  if(opts.old){
    assert.equal(r.state,'stop_tool_unavailable_no_operation');assert.deepEqual([claims,sends,stops,prepares,finished],[0,0,0,0,0]);
  }else if(reason){
    assert.equal(r.state,opts.lost?'preclaim_stop_unconfirmed':'not_sent');
    if(!opts.lost)assert.equal(r.reason,reason);
    assert.deepEqual([claims,sends,stops,prepares,finished],[0,0,1,0,0]);
  }else if(phase==='prepare'){
    assert.equal(r.state,'boundary_verified');assert.deepEqual([claims,sends,stops,prepares,finished],[0,0,0,1,0]);
  }else{
    assert.equal(r.delivery,'accepted');assert.deepEqual([claims,sends,stops,prepares,finished],[1,1,0,0,1]);
  }
}
await preclaimFixture('prepare',readFixture([old]),null);
await preclaimFixture('send',readFixture([old]),null);
await preclaimFixture('prepare',readFixture([old],{thread:{id:target.identity.conversationId,kind:'chatgpt',isWork:true,status:{type:'running'}}}),'provider_busy');
await preclaimFixture('send',readFixture([old],{thread:{id:target.identity.conversationId,kind:'chatgpt',isWork:true,status:{type:'running'}}}),'provider_busy');
await preclaimFixture('send',readFixture([direct,old]),'boundary_changed');
await preclaimFixture('send',readFixture([old],{thread:{id:'wrong',kind:'chatgpt',isWork:true,status:{type:'idle'}}}),'provider_unavailable');
await preclaimFixture('send',async()=>{throw Error('read unavailable');},'provider_unavailable');
await preclaimFixture('send',readFixture([direct,old]),'boundary_changed',{lost:true});
await preclaimFixture('send',readFixture([old]),null,{old:true});
await preclaimFixture('prepare',readFixture([old]),null,{old:true});
console.log('CLOUD_SEND_WORKER_FIXTURES_OK');
