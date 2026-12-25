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
 const fixture=({large=false,failWrite=false,interleave=false,legacy=false,multiple=false}={})=>{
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
   history:async a=>{calls.push({cursor:a.cursor??null,before:a.before_turns});if(a.cursor===undefined){return {structuredContent:a.before_turns!==0?{conversation_id:cid,truncated:true}:page(null,multiple&&++latestCount===2?"cursor-B":"cursor-A",large?"A".repeat(280000):"first")};}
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
 return "8 cursor publication regressions passed";
});
verify(adapter,encode).then(console.log,err=>{console.error(err.message);process.exitCode=1;});
