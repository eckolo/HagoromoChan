// Synthetic fixture only; no real conversation or connector access.
const fs=require("node:fs");
const path=require("node:path");
const adapter=eval(fs.readFileSync(path.join(__dirname,"reader-adapter.js"),"utf8"));
const encode=eval(fs.readFileSync(path.join(__dirname,"result-encoding.js"),"utf8"));
const verify=(async function verify(adapter,encode){
 const check=(x,msg)=>{if(!x)throw Error(msg);};
 const session="11111111-1111-4111-8111-111111111111",cid="22222222-2222-4222-8222-222222222222",scope="fixture";
 const id=n=>"33333333-3333-4333-8333-"+String(n).padStart(12,"0");
 const now=Date.parse("2026-12-25T01:00:00Z");
 const make=(n,cursor=null)=>({requestId:id(n),provider:"chatgpt",accountScope:scope,kind:"history",identity:{provider:"chatgpt",accountScope:scope,conversationId:cid},cursor,expiresAt:new Date(now+600000).toISOString(),historyEvidenceVersion:2,resultChunkVersion:1});
 const event=op=>({name:"cloud.read.requested",eventId:"cloud_read_"+op.requestId,data:{channel_id:"hagoromo-cloud-reader",session_id:session,operation_id:op.requestId}});
 const fixture=({large=false,failWrite=false,interleave=false,legacy=false,multiple=false,partial=false,partialNoCursor=false,emptyPartial=null,diagnostic=false,offsetCases=false,narrowPartial=null,targetRepair=null}={})=>{
  const memory=new Map,ops=new Map,calls=[],published=[],outputs=[],chunks=new Map;
  const run=op=>{ops.set(op.requestId,op);return adapter(event(op),io,{accountScope:scope,initialCount:1});};
  const page=(cursor,older,body)=>({conversation_id:cid,truncated:false,next_cursor:cursor===null?null:"newer",previous_cursor:older,messages:[{message_id:"msg-"+String(cursor),role:"user",text:body,content_omitted:false,created_at:"2026-12-24T00:00:00Z"}]});
  let overlapResult=null,triggered=false,latestCount=0;
  const publish=async outcome=>{
   published.push(outcome);
   if(interleave&&!triggered&&outcome.state==="available"&&outcome.history?.nextOlderCursor==="cursor-A"){
    triggered=true;overlapResult=await run(make(2,"cursor-A"));
   }
   return {structuredContent:{accepted:true,first_completion:true}};
  };
  const io={now:()=>now,encode,read:async p=>memory.get(p)??null,write:async(p,v)=>{if(failWrite&&p.startsWith("history-cursor"))throw Error("storage failed");memory.set(p,v);},getPending:async a=>({structuredContent:{operation:ops.get(a.operation_id)}}),
   history:async a=>{calls.push({cursor:a.cursor??null,before:a.before_turns,...(a.message_id?{message_id:a.message_id}:{})});if(targetRepair){
      const p=page(a.cursor??null,"narrow-older","anchor");
      p.anchor_message_id=p.messages[0].message_id;
      const missing={...p.messages[0],message_id:"missing-body",role:"assistant",content_omitted:true,text:"prefix"};
      if(a.message_id){
        const restored={...missing,content_omitted:false,text:"prefix full"};
        const out={...p,anchor_message_id:a.message_id,messages:[restored,{...restored,message_id:"unrelated"}],truncated:true};
        if(targetRepair==="foreign")out.conversation_id=id(99);
        if(targetRepair==="revision")restored.updated_at="2026-12-24T00:01:00Z";
        if(targetRepair==="anchor")out.anchor_message_id="unrelated";
        if(targetRepair==="omitted")restored.content_omitted=true;
        if(targetRepair==="offset")restored.start_offset=5;
        if(targetRepair==="duplicate")out.messages.push({...restored});
        if(targetRepair==="missing-flag")delete out.truncated;
        return {structuredContent:out};
      }
      if(a.before_turns===10){p.truncated=true;p.previous_cursor="original-older";p.messages.push(missing);}
      return {structuredContent:p};
    }if(narrowPartial){
      const p=page(a.cursor??null,a.cursor===undefined?"narrow-older":null,"actual");
      p.anchor_message_id=p.messages[0].message_id;
      if(a.cursor!==undefined)return {structuredContent:p};
      if(a.before_turns===10){
        p.truncated=true;p.previous_cursor="original-older";
        if(narrowPartial==="newer-cursor")p.next_cursor="partial-newer";
        if(narrowPartial==="anchor-omitted")p.anchor_message_id="anchor-exists";
        if(narrowPartial==="anchor-unknown")delete p.anchor_message_id;
        p.messages[0].content_omitted=true;p.messages[0].text="act";
        if(narrowPartial==="extra")p.messages.push({...p.messages[0],message_id:"extra",content_omitted:false,text:"older"});
        return {structuredContent:p};
      }
      if(narrowPartial==="anchor-omitted"){p.anchor_message_id="anchor-exists";p.messages.push({...p.messages[0],message_id:"anchor-exists"});}
      if(narrowPartial==="foreign")p.conversation_id=id(99);
      if(narrowPartial==="new-anchor")p.anchor_message_id="new";
      if(narrowPartial==="revision")p.messages[0].updated_at="2026-12-24T00:01:00Z";
      if(narrowPartial==="prefix-conflict")p.messages[0].text="different";
      if(narrowPartial==="false-terminal")p.previous_cursor=null;
      return {structuredContent:p};
    }if(emptyPartial){
      const p=page(a.cursor??null,null,"recovered");
      const gap=(rows=[],cursor=null)=>({...p,truncated:true,messages:rows,previous_cursor:cursor});
      if(a.cursor!==undefined)return {structuredContent:gap()};
      if(emptyPartial==="cursor")return {structuredContent:gap([],"usable-cursor")};
      if(emptyPartial==="all-empty")return {structuredContent:gap()};
      if(a.before_turns===10)return {structuredContent:gap(emptyPartial==="rejected"?[{...p.messages[0],role:"tool"}]:[])};
      if(emptyPartial==="unavailable")return {isError:true,structuredContent:{error_code:"NOT_FOUND"}};
      if(emptyPartial==="foreign")return {structuredContent:{...p,conversation_id:id(99)}};
      if(emptyPartial==="rejected"&&a.before_turns===2)return {structuredContent:gap()};
      return {structuredContent:p};
    }if(partial&&a.cursor===undefined){
     const p=page(null,"partial-cursor","partial-body");p.truncated=true;
     if(partialNoCursor){delete p.previous_cursor;p.next_cursor="newer-unconfirmed";}
     p.messages.push({...p.messages[0],message_id:"omitted",content_omitted:true,text:"preview"},{...p.messages[0],message_id:"bad",end_offset:1000});
     if(offsetCases){const row=p.messages[0];p.messages.push(
       {...row,message_id:"middle",text:"middle",start_offset:9,end_offset:15},
       {...row,message_id:"bad-range",text:"unknown",start_offset:5,end_offset:2},
       {...row,message_id:"bad-time",text:"unknown",start_offset:5,end_offset:12,created_at:"not-a-date"},
       {...row,message_id:"unicode",text:"😺",start_offset:0,end_offset:2});}
     if(diagnostic){const row=p.messages[0];p.messages.push(
       {...row,message_id:" "},{...row,message_id:"role",role:"tool"},{...row,message_id:"body",text:null},
       {...row,message_id:"limit",text:"x".repeat(1048577)},{...row,message_id:"flag",content_omitted:null},
       {...row,message_id:"date",created_at:"not-a-date"},{...row,message_id:"date-order",updated_at:"2026-12-23T00:00:00Z"},
       {...row,message_id:"dup"},{...row,message_id:"dup"});}
     return {structuredContent:p};
    }
    if(partial&&a.cursor==="partial-cursor")return {structuredContent:page(a.cursor,null,"older")};
    if(a.cursor===undefined){return {structuredContent:a.before_turns!==0?{conversation_id:cid,truncated:true}:page(null,multiple&&++latestCount===2?"cursor-B":"cursor-A",large?"A".repeat(280000):"first")};}
    if(a.before_turns!==0)return {structuredContent:{conversation_id:cid,truncated:true}};
    return {structuredContent:page(a.cursor,null,"older")};},
   complete:async a=>publish(a.outcome),
   stage:async a=>{const entries=chunks.get(a.operation_id)??[];entries.push(a);chunks.set(a.operation_id,entries);const bytes=entries.reduce((n,e)=>n+Math.floor(e.data_base64url.length*3/4),0);if(bytes===a.total_bytes){await publish({state:"available",history:{nextOlderCursor:"cursor-A"}});return {structuredContent:{total_bytes:a.total_bytes,received_bytes:bytes,completed:true,first_completion:true}};}return {structuredContent:{total_bytes:a.total_bytes,received_bytes:bytes,completed:false}};}
  };
  if(legacy)memory.set("history-cursor-"+session+"-"+cid+".json",JSON.stringify({"cursor-A":0}));
  return {run,memory,calls,published,overlap:()=>overlapResult};
 };
 for(const large of [false,true]){
  const f=fixture({large,interleave:true});const result=await f.run(make(1));
  check(result.state==="available"&&result.accepted,"initial page not available");
  check(f.overlap()?.state==="available","nested next cursor failed "+large);
  check(f.calls.filter(c=>c.cursor==="cursor-A").every(c=>c.before===0),"cursor options changed");
 }
 {const f=fixture({failWrite:true});const r=await f.run(make(1));check(r.state==="unavailable"&&r.historyFailureCategory==="cursor_settings_persistence_failed","storage failure leaked cursor");check(f.published.every(o=>o.state==="unavailable"),"cursor published before storage");}
 {const f=fixture({legacy:true});const r=await f.run(make(2,"cursor-A"));check(r.state==="available"&&r.cursorSettingsSource==="legacy","legacy binding failed");}
 {const f=fixture();const r=await f.run(make(2,"unknown"));check(r.state==="unavailable"&&r.historyFailureCategory==="cursor_settings_unavailable"&&f.calls.length===0,"unknown cursor guessed");}
 {const f=fixture();await f.run(make(1));const r=await f.run(make(2,"cursor-A"));check(r.state==="available"&&r.cursorSettingsSource==="immutable","persisted cursor failed");const n=f.calls.length;const replay=await f.run(make(2,"cursor-A"));check(replay.status==="already_accepted"&&f.calls.length===n,"receipt replay executed provider");}
 {const f=fixture({multiple:true});await Promise.all([f.run(make(1)),f.run(make(3))]);const rs=await Promise.all([f.run(make(2,"cursor-A")),f.run(make(4,"cursor-B"))]);check(rs.every(r=>r.state==="available"&&r.cursorSettingsSource==="immutable"),"distinct cursor bindings lost");}
 {const f=fixture();f.memory.set("history-cursor-"+session+"-"+cid+".json",JSON.stringify({"cursor-A":2}));const r=await f.run(make(1));check(r.state==="unavailable"&&r.historyFailureCategory==="cursor_settings_persistence_failed","conflicting legacy binding overwritten");}
 {const f=fixture({partial:true});const r=await f.run({...make(1),historyGapVersion:1});
   const h=f.published[0].history;
   check(r.state==="available"&&r.historyMayHaveGaps===true&&r.before_turns===10&&f.calls.length===3&&
     r.providerReturnedRows===3&&r.rejectedRows===0&&r.offsetRecoveredRows===1&&h.mayHaveGaps===true&&h.entries.length===3&&
     h.entries[1].bodyComplete===false&&h.entries[1].text===""&&h.entries[1].bodyPreview==="preview","partial evidence not preserved");
   check(r.offsetRecoveryReasons?.known_prefix===1&&Object.values(r.rejectedRowReasons).reduce((a,b)=>a+b,0)===r.rejectedRows&&r.providerTruncated===true,"offset recovery causes not counted");
   check(h.entries[2].bodyComplete===false&&h.entries[2].text===""&&h.entries[2].bodyPreview==="partial-body","known prefix must not be treated as complete");
   check(!JSON.stringify(r.rejectedRowReasons).includes("bad")&&!JSON.stringify(r.rejectedRowReasons).includes("partial-body"),"diagnostic must not contain message IDs or contents");
   const older=await f.run({...make(2,"partial-cursor"),historyGapVersion:1});
   check(older.state==="available"&&older.before_turns===10&&older.cursorSettingsSource==="immutable","partial cursor binding changed");
 }
 {const f=fixture({partial:true});const r=await f.run(make(1));check(r.state==="unavailable"&&f.calls.length===3&&r.historyFailureCategory==="provider_page_truncated","legacy client accepted unsupported partial page");}
 {const f=fixture({partial:true,partialNoCursor:true});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.state==="available"&&r.continuationUnconfirmed===true&&f.published[0].history.mayHaveGaps&&
     f.published[0].history.nextOlderCursor===null&&f.published[0].history.entries.length===3,"partial rows lost when continuation is unconfirmed");}
 {const f=fixture({emptyPartial:"recover"});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.state==="available"&&r.rows===1&&r.before_turns===2&&!r.historyMayHaveGaps&&
     f.calls.map(c=>c.before).join(",")==="10,2"&&f.published[0].history.entries[0].text==="recovered","empty latest partial did not recover smaller verified result");}
 {const f=fixture({emptyPartial:"rejected"});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.state==="available"&&r.rows===1&&r.before_turns===0&&!r.historyMayHaveGaps&&
     f.calls.map(c=>c.before).join(",")==="10,2,0","rejected rows incorrectly blocked bounded fallback");}
 {const f=fixture({emptyPartial:"cursor"});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.state==="available"&&r.rows===0&&r.hasOlder&&r.historyMayHaveGaps&&f.calls.length===1&&
     f.published[0].history.nextOlderCursor==="usable-cursor","valid cursor with no rows unnecessarily narrowed"); 
   const older=await f.run({...make(2,"usable-cursor"),historyGapVersion:1});
   check(older.state==="available"&&older.historyMayHaveGaps&&older.before_turns===10&&
     f.calls.length===2&&f.calls[1].before===10,"bound older empty page narrowed");}
 {const f=fixture({emptyPartial:"all-empty"});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.state==="available"&&r.rows===0&&r.historyMayHaveGaps&&r.before_turns===0&&
     f.calls.map(c=>c.before).join(",")==="10,2,0"&&f.published[0].history.mayHaveGaps===true,"all empty fallback cleared gap or stopped early");}
 for(const emptyPartial of ["unavailable","foreign"]){
   const f=fixture({emptyPartial});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.state==="available"&&r.rows===0&&r.historyMayHaveGaps&&r.before_turns===10&&f.calls.map(c=>c.before).join(",")==="10,2"&&
     f.published[0].history.entries.length===0&&f.published[0].history.identity.conversationId===cid,"later unusable result erased prior safe gap or imported foreign rows");
 }
 {const f=fixture({partial:true,diagnostic:true});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.accepted&&r.rows===3&&r.rejectedRows===9,"diagnostic changed accepted rows");
   const expected={invalid_message_id:1,invalid_role:1,invalid_body_type:1,body_limit_exceeded:1,missing_omission_flag:1,invalid_timestamp:1,timestamp_order_invalid:1,duplicate_message_id:2};
   check(JSON.stringify(r.rejectedRowReasons)===JSON.stringify(expected),"row reasons not exhaustive or not deterministic");
   const replay=await f.run({...make(1),historyGapVersion:1});check(replay.status==="already_accepted"&&JSON.stringify(replay.rejectedRowReasons)===JSON.stringify(expected)&&f.calls.length===3,"diagnostics not persisted or replayed provider");}
 {const f=fixture({partial:true,offsetCases:true});const r=await f.run({...make(1),historyGapVersion:1});const rows=f.published[0].history.entries;
   check(r.accepted&&r.rows===6&&r.offsetRecoveredRows===4&&r.rejectedRows===1&&r.rejectedRowReasons.invalid_timestamp===1,"invalid timestamp must remain rejected independently of offsets");
   check(r.offsetRecoveryReasons.known_prefix===2&&r.offsetRecoveryReasons.identity_only===2&&rows.find(x=>x.sourceMessageId==="middle")?.bodyPreview===null&&rows.find(x=>x.sourceMessageId==="bad-range")?.bodyPreview===null,"nonprefix or invalid range must never masquerade as a prefix");
   check(rows.find(x=>x.sourceMessageId==="unicode")?.bodyPreview==="😺"&&!rows.find(x=>x.sourceMessageId==="unicode").bodyComplete,"unicode offset mismatch is provisional, not complete");}
 {const f=fixture({narrowPartial:"complete"});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.accepted&&r.before_turns===2&&!r.historyMayHaveGaps&&f.published[0].history.entries[0].bodyComplete&&f.published[0].history.nextOlderCursor==="narrow-older","narrow exact-anchor complete page did not replace incomplete latest page");
   const older=await f.run({...make(2,"narrow-older"),historyGapVersion:1});check(older.before_turns===2&&older.accepted,"narrow cursor not bound");
 }
 {const f=fixture({narrowPartial:"extra"});const r=await f.run({...make(1),historyGapVersion:1});const rows=f.published[0].history.entries;
   check(r.accepted&&r.historyMayHaveGaps&&rows.length===2&&rows.find(x=>x.sourceMessageId==="msg-null").bodyComplete&&f.published[0].history.nextOlderCursor==="original-older","smaller result lost original rows or falsely certified wider range");
 }
 for(const mode of ["foreign","new-anchor","revision","prefix-conflict"]){const f=fixture({narrowPartial:mode});const r=await f.run({...make(1),historyGapVersion:1});
   check(r.historyMayHaveGaps&&r.before_turns===10&&!f.published[0].history.entries[0].bodyComplete&&f.published[0].history.nextOlderCursor==="original-older","invalid narrow evidence altered first result "+mode);}
 {const f=fixture({narrowPartial:"false-terminal"});const r=await f.run({...make(1),historyGapVersion:1});const h=f.published[0].history;
   check(r.historyMayHaveGaps&&h.nextOlderCursor==="original-older"&&h.entries[0].bodyComplete,"terminal contradiction must not erase older cursor");
 }
 for(const mode of ["newer-cursor","anchor-omitted"]){const f=fixture({narrowPartial:mode});const r=await f.run({...make(1),historyGapVersion:1});const h=f.published[0].history;
   check(r.accepted&&r.before_turns===2&&!r.historyMayHaveGaps&&h.entries.every(x=>x.bodyComplete)&&h.nextOlderCursor==="narrow-older","authentic narrower latest anchor failed "+mode);
 }
 {const f=fixture({narrowPartial:"anchor-unknown"});const r=await f.run({...make(1),historyGapVersion:1});const h=f.published[0].history;
   check(r.historyMayHaveGaps&&h.nextOlderCursor==="original-older"&&h.entries[0].bodyComplete,"missing original anchor must allow exact row recovery but not certify range");
 }
 {const f=fixture({targetRepair:"ok"});const r=await f.run({...make(1),historyGapVersion:1});const h=f.published[0].history;
   check(r.accepted&&r.historyMayHaveGaps&&h.nextOlderCursor==="original-older"&&h.entries.length===2&&h.entries.find(x=>x.sourceMessageId==="missing-body").text==="prefix full"&&r.targetedBodyUpgrades===1,"targeted body recovery failed or imported unrelated row");
   check(f.calls.filter(x=>x.message_id).every(x=>x.message_id==="missing-body"&&x.before===0&&x.cursor===null),"repair must use current identified row only");
 }
 for(const mode of ["foreign","revision","anchor","omitted","offset","duplicate","missing-flag"]){const f=fixture({targetRepair:mode});const r=await f.run({...make(1),historyGapVersion:1});const h=f.published[0].history;
   check(r.accepted&&r.historyMayHaveGaps&&h.nextOlderCursor==="original-older"&&h.entries.length===2&&!h.entries.find(x=>x.sourceMessageId==="missing-body").bodyComplete&&r.targetedBodyUpgrades===0,"unsafe anchored repair "+mode);
 }
 return "38 history cursor and partial publication regressions passed";
});
verify(adapter,encode).then(console.log,err=>{console.error(err.message);process.exitCode=1;});
