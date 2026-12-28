// Narrow adapter for the authorized PC read_thread / send_message_to_thread
// transport. No browser/session-file access, no provider calls from a wake alone.
const uuid = v => typeof v === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(v);
const key = v => typeof v === 'string' && v.length > 0 && v.length <= 512 && v.trim() === v;
const error = msg => { throw new Error(msg); };
// Node and managed V8 worker runners do not share TextEncoder.
function utf8Bytes(value){let size=0;for(const char of value){const cp=char.codePointAt(0);size+=cp<=0x7f?1:cp<=0x7ff?2:cp<=0xffff?3:4;}return size;}
function unwrap(value) {
  // The native desktop tools return a text content block containing JSON on
  // success. An error/opaque text cannot be invented into a receipt.
  if (!value || value.isError !== false || !Array.isArray(value.content) ||
      value.content.length !== 1 || value.content[0]?.type !== 'text' ||
      typeof value.content[0]?.text !== 'string') error('provider_unavailable');
  try { return JSON.parse(value.content[0].text); } catch { error('provider_unavailable'); }
}
function sameTarget(a,b) {
  return a?.threadId === b?.threadId && a?.kind === b?.kind &&
    a?.identity?.provider === b?.identity?.provider &&
    a?.identity?.accountScope === b?.identity?.accountScope &&
    a?.identity?.conversationId === b?.identity?.conversationId;
}
function validTarget(t, scope) {
  return uuid(t?.threadId) && t?.identity?.provider === 'chatgpt' &&
    t.identity.accountScope === scope && uuid(t.identity.conversationId) &&
    ['chat','work'].includes(t.kind);
}
function assertOperation(op, cfg) {
  // cfg is bound to the separately authorized send worker registration;
  // not populated from event contents or arbitrary provider title.
  if (!uuid(op?.intent?.requestId) || !key(cfg?.grantBinding) ||
      op.grantBinding !== cfg.grantBinding || !key(cfg?.accountScope) ||
      !validTarget(op.intent.target, cfg.accountScope) ||
      !['userSsp','dotSent'].includes(op.intent.origin) ||
      typeof op.intent.text !== 'string' || !op.intent.text.trim() ||
      utf8Bytes(op.intent.text) > 65536)
    error('invalid_exact_operation');
}
function validatePage(d, target) {
  if (d?.schemaVersion !== 1 || d?.thread?.id !== target.identity.conversationId ||
      d.thread.kind !== 'chatgpt' || d.thread.isWork !== (target.kind === 'work') ||
      d.page?.order !== 'newest_first' || typeof d.page.hasMore !== 'boolean' ||
      !Array.isArray(d.turns) || d.turns.length > 1 ||
      (d.page.hasMore ? !key(d.page.nextCursor) : d.page.nextCursor != null && !key(d.page.nextCursor)))
    error('provider_page_shape');
  if (d.turns.length === 1 && !key(d.turns[0]?.id)) error('provider_turn_shape');
  if (d.turns.length === 0 && d.page.hasMore) error('provider_page_gap');
  return d;
}
async function page(io, target, cursor) {
  const args = {threadId:target.identity.conversationId,includeTurns:true,includeOutputs:false,
    turnLimit:1,itemLimit:100,maxOutputCharsPerItem:20000};
  if (cursor != null) args.cursor=cursor;
  return validatePage(unwrap(await io.readThread(args)),target);
}
function parseTurn(t) {
  // Exactly one user item is required. Other item types (tool calls etc.)
  // may be present, but any unknown/paginated/omitted user evidence fails closed.
  // A single phase-less agent in a completed native turn remains a candidate;
  // no claim of formal provider finality is made.
  const items=t?.items;
  const fullyEnumerated=Array.isArray(items) && items.length<100 &&
    t.itemCursor==null && t.nextItemCursor==null && t.itemsTruncated!==true &&
    t.itemPage?.hasMore!==true && t.truncated!==true;
  if (!fullyEnumerated) error('provider_items_incomplete');
  const users=items.filter(x=>x?.type==='userMessage');
  if (users.length!==1 || !key(users[0].id)) error('provider_user_item_shape');
  const user=users[0];
  const complete=user.truncated!==true && user.contentOmitted!==true &&
    Array.isArray(user.content) && user.content.length===1 &&
    user.content[0]?.type==='text' && typeof user.content[0].text==='string' &&
    user.content[0].truncated!==true;
  const agents=items.filter(x=>x?.type==='agentMessage');
  if (agents.some(x=>!key(x.id))) error('provider_agent_item_shape');
  const completeAgentIds=agents.filter(x=>x.truncated!==true && typeof x.text==='string' &&
    x.text.length>0 && x.phase!=='commentary' && x.phase!=='analysis').map(x=>x.id);
  // Multiple agent items, or a sole incomplete/explicitly non-final agent,
  // cannot be reported as a complete unique answer.
  const allItemsKnown=fullyEnumerated;
  return {turnId:t.id,userId:user.id,userText:complete?user.content[0].text:null,
    userTextComplete:complete,completed:t.status==='completed',completeAgentIds,
    allItemsKnown,agentItemCount:agents.length};
}
export async function prepareCloudSendBoundary(op,cfg,io) {
  assertOperation(op,cfg);
  const d=await page(io,op.intent.target,null);
  if (d.thread.status?.type!=='idle') error('provider_busy');
  if (d.turns.length===0) {
    if (d.page.hasMore) error('provider_page_gap');
    return {latestTurnId:null,knownTurnIds:[],knownUserIds:[],verifiedEmpty:true};
  }
  const t=parseTurn(d.turns[0]);
  if (!t.completed || !t.allItemsKnown) error('provider_boundary_unverified');
  return {latestTurnId:t.turnId,knownTurnIds:[t.turnId],knownUserIds:[t.userId],verifiedEmpty:false};
}

export async function observeCloudSend(op,cfg,io,boundary) {
  assertOperation(op,cfg);
  const target=op.intent.target;
  const unknown=()=>({target,completeRange:false,reachedBoundaryTurnId:null,reachedVerifiedEmpty:false,newTurns:[]});
  try {
    if (!boundary || typeof boundary.verifiedEmpty!=='boolean' ||
      (boundary.verifiedEmpty ? boundary.latestTurnId!==null : !key(boundary.latestTurnId))) return unknown();
    const turns=[], cursors=new Set(), ids=new Set();
    let cursor=null, headId=null, reached=false, reachedEmpty=false;
    for(let i=0;i<512;i++) {
      const d=await page(io,target,cursor);
      if(i===0) headId=d.turns[0]?.id??null;
      if(d.turns.length===0){
        reachedEmpty=boundary.verifiedEmpty && d.page.hasMore===false;
        break;
      }
      const t=d.turns[0];
      if(ids.has(t.id)) return unknown(); ids.add(t.id);
      if(!boundary.verifiedEmpty && t.id===boundary.latestTurnId) {
        const anchor=parseTurn(t);
        if(!boundary.knownUserIds?.includes(anchor.userId)) return unknown();
        reached=true; break;
      }
      turns.push(parseTurn(t));
      if(!d.page.hasMore){reachedEmpty=boundary.verifiedEmpty;break;}
      if(cursors.has(d.page.nextCursor)) return unknown();
      cursors.add(d.page.nextCursor); cursor=d.page.nextCursor;
    }
    if(!reached&&!reachedEmpty) return unknown();
    // Re-read the head so a changed latest turn during traversal cannot be
    // mistaken for complete coverage. Verify its actual item evidence too.
    const check=await page(io,target,null);
    if((check.turns[0]?.id??null)!==headId) return unknown();
    if(turns.length && JSON.stringify(parseTurn(check.turns[0]))!==JSON.stringify(turns[0])) return unknown();
    const result={target,completeRange:true,reachedBoundaryTurnId:reached?boundary.latestTurnId:null,
      reachedVerifiedEmpty:reachedEmpty,newTurns:turns};
    if(utf8Bytes(JSON.stringify(result))>96*1024) return unknown();
    return result;
  } catch { return unknown(); }
}

export async function invokeCloudSend(op,cfg,io) {
  assertOperation(op,cfg);
  if(op.intent.origin!=='userSsp') return {state:'metadata_only'};
  // A provider send may only be attempted on the first successful durable
  // claim. A lost claim response must not call send. Replays only read status.
  let receipt;
  try { receipt=await io.claim({sessionId:op.sessionId,operationId:op.operationId,requestId:op.intent.requestId,target:op.intent.target,
    grantBinding:cfg.grantBinding}); } catch { return {state:'claim_unconfirmed'}; }
  if(receipt?.claimed!==true || receipt.sessionId!==op.sessionId || receipt.operationId!==op.operationId ||
     receipt.requestId!==op.intent.requestId ||
     !sameTarget(receipt.target,op.intent.target) || receipt.grantBinding!==cfg.grantBinding ||
     receipt.intent?.requestId!==op.intent.requestId || !sameTarget(receipt.intent.target,op.intent.target) ||
     receipt.intent.text!==op.intent.text || receipt.intent.origin!==op.intent.origin)
    return {state:'not_claimed'};
  let result={delivery:'unknown',acceptedConversationId:null};
  try{
    const native=unwrap(await io.sendThread({threadId:op.intent.target.identity.conversationId,prompt:op.intent.text}));
    if(native?.threadId===op.intent.target.identity.conversationId)
      result={delivery:'accepted',acceptedConversationId:native.threadId};
    // The native error shape does not provide a formal non-acceptance code.
    // Even a human-readable busy/error is conservatively unknown.
  }catch{/* Do not auto-retry; the provider may have accepted. */}
  try{
    await io.finish({sessionId:op.sessionId,operationId:op.operationId,requestId:op.intent.requestId,target:op.intent.target,grantBinding:cfg.grantBinding,...result});
  }catch{return {state:'result_unconfirmed'};}
  return {state:'recorded',...result};
}

export async function handleCloudSendWake(event,cfg,io) {
  const d=event?.data;
  if(event?.name!=='cloud.send.requested' || d?.channel_id!=='hagoromo-cloud-sender' ||
     !uuid(d.session_id) || !uuid(d.request_id) || !uuid(d.operation_id) ||
     event.eventId!=='cloud_send_'+d.operation_id) return {state:'ignored'};
  // The protected pending-operation endpoint establishes the grant and exact
  // target independently. Event channel and IDs alone never grant authority.
  const op=await io.getPending({sessionId:d.session_id,operationId:d.operation_id,requestId:d.request_id});
  if(op?.sessionId!==d.session_id || op?.operationId!==d.operation_id ||
     op?.intent?.requestId!==d.request_id) return {state:'unconfirmed_operation'};
  assertOperation(op,cfg);
  if(op.phase==='prepare'||op.phase==='send'){
    // The new worker must be able to durably stop an unclaimed request.
    // An older endpoint cannot guarantee recovery if the boundary changed.
    if(op.intent.origin!=='userSsp') return {state:'metadata_only'};
    if(typeof io.stopUnclaimed!=='function') return {state:'stop_tool_unavailable_no_operation'};
    const args={sessionId:d.session_id,operationId:d.operation_id,requestId:d.request_id,
      target:op.intent.target,grantBinding:cfg.grantBinding};
    const stop=async reason=>{
      try{
        const result=await io.stopUnclaimed({...args,intent:op.intent,reason});
        if(result?.accepted!==true) return {state:'preclaim_stop_unconfirmed'};
        return {state:'not_sent',reason};
      }catch{return {state:'preclaim_stop_unconfirmed'};}
    };
    let boundary;
    try{boundary=await prepareCloudSendBoundary(op,cfg,io);}
    catch(e){return stop(e?.message==='provider_busy'?'provider_busy':'provider_unavailable');}
    if(op.phase==='prepare'){
      await io.completeBoundary({...args,boundary});
      return {state:'boundary_verified'};
    }
    // Revalidate the exact current native thread immediately before the
    // one-time claim. Never move the original immutable prepare boundary.
    const prior=op.boundary;
    const equal=(a,b)=>Array.isArray(a)&&Array.isArray(b)&&a.length===b.length&&a.every((v,i)=>v===b[i]);
    if(!prior || prior.latestTurnId!==boundary.latestTurnId || prior.verifiedEmpty!==boundary.verifiedEmpty ||
       !equal(prior.knownTurnIds,boundary.knownTurnIds)||!equal(prior.knownUserIds,boundary.knownUserIds))
      return stop('boundary_changed');
    return invokeCloudSend(op,cfg,io);
  }
  if(op.phase==='observe'){
    const evidence=await observeCloudSend(op,cfg,io,op.boundary);
    await io.completeObservation({sessionId:d.session_id,operationId:d.operation_id,requestId:d.request_id,
      target:op.intent.target,grantBinding:cfg.grantBinding,evidence});
    return {state:'observation_recorded'};
  }
  return {state:'unconfirmed_operation'};
}
