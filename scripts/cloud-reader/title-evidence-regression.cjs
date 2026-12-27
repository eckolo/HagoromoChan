// Synthetic fixture only; no real conversations or connector calls.
const fs=require("node:fs"),path=require("node:path"),assert=require("node:assert/strict");
const reader=eval(fs.readFileSync(path.join(__dirname,"reader-adapter.js"),"utf8"));
let listed=[];
global.tools={mcp__thread_management__list_threads:async()=>({structuredContent:{threads:listed,nextCursor:null}})};
const catalog=eval(fs.readFileSync(path.join(__dirname,"catalog-page-adapter.js"),"utf8"));
const id="22222222-2222-4222-8222-222222222222",session="11111111-1111-4111-8111-111111111111";
const t=Math.floor(Date.now()/1000)-100000;
const iso=n=>new Date(n*1000).toISOString().replace(".000Z",".000000Z");
const list=(revision,project,title)=>({threadId:"https://chatgpt.com/c/"+id,product:"ChatGPT",projectId:project,updatedAt:revision,...(title?{title}:{})});
const op=(n,version=1)=>({requestId:"33333333-3333-4333-8333-"+String(n).padStart(12,"0"),provider:"chatgpt",accountScope:"fixture",kind:"catalog_recent",identity:null,cursor:null,expiresAt:new Date(now+600000).toISOString(),catalogMetadataVersion:1,fullCatalogRescanVersion:1,...(version?{titleEvidenceVersion:1}:{})});
const evt=o=>({name:"cloud.read.requested",eventId:"cloud_read_"+o.requestId,data:{channel_id:"hagoromo-cloud-reader",session_id:session,operation_id:o.requestId}});
const mem=new Map([["full-catalog-metadata.json",JSON.stringify({titles:{},projects:{}})]]);
let calls=0,published=[],active,revision=t-5,now=Date.now(),name="stale-name";
const io={now:()=>now,read:async p=>mem.get(p)??null,write:async(p,v)=>mem.set(p,v),
 catalog,getPending:async()=>({structuredContent:{operation:active}}),
 readTitle:async()=>{calls++;return {structuredContent:{thread:{id,kind:"chatgpt",isWork:false,updatedAt:revision,title:name},turns:[]}};},
 searchTitle:async()=>({structuredContent:{results:[],next_cursor:null}}),
 complete:async a=>{published.push(a.outcome);return {structuredContent:{accepted:true,first_completion:true}};}};
const apply=async(o)=>{active=o;return reader(evt(o),io,{accountScope:"fixture",initialCount:1});};
(async()=>{
 listed=[list(t,"A")];
 let r=await catalog(op(1),session,{titles:{[id]:{title:"ahead",update_time:t+5}}});
 let row=r.args.outcome.catalog.conversations[0];
 assert.equal(row.sourceUpdatedAt,iso(t));assert.equal(row.projectId,"A");assert.equal(row.title,"ahead");assert.equal(row.titleSourceUpdatedAt,iso(t+5));
 listed=[list(t+5,"B")];
 r=await catalog(op(2),session,{titles:{[id]:{title:"ahead",update_time:t+5}}});
 row=r.args.outcome.catalog.conversations[0];assert.equal(row.sourceUpdatedAt,iso(t+5));assert.equal(row.projectId,"B");assert.equal(row.title,"ahead");assert.equal(row.titleSourceUpdatedAt,undefined);
 listed=[list(t,"A")];
 r=await catalog(op(3,0),session,{titles:{[id]:{title:"ahead",update_time:t+5}}});
 row=r.args.outcome.catalog.conversations[0];assert.equal(row.title,null);assert.equal(row.sourceUpdatedAt,iso(t));assert.equal(row.titleSourceUpdatedAt,undefined);
 r=await apply(op(4));assert.equal(r.accepted,true);row=published.at(-1).catalog.conversations[0];assert.equal(row.title,"stale-name");assert.equal(row.titleSourceUpdatedAt,iso(t-5));assert.equal(row.sourceUpdatedAt,iso(t));assert.equal(JSON.parse(mem.get("fixed-metadata-queue.json")).pending[id].lastFailureCategory,"source_revision_stale");
 const counter=JSON.parse(mem.get("fixed-metadata-queue.json")).revision;
 r=await apply(op(5));assert.equal(r.accepted,true);assert.equal(calls,1);assert.equal(JSON.parse(mem.get("fixed-metadata-queue.json")).revision,counter);assert.equal(published.at(-1).catalog.requiresFullRescan,true);
 r=await apply(op(6));assert.equal(published.at(-1).catalog.requiresFullRescan,undefined);assert.equal(r.unverifiedTitles,1);
 now+=660000;revision=t;name="verified";r=await apply(op(7));row=published.at(-1).catalog.conversations[0];assert.equal(row.title,"verified");assert.equal(row.titleSourceUpdatedAt,undefined);assert.equal(JSON.parse(mem.get("fixed-metadata-queue.json")).pending[id],undefined);
 // Duplicate identities can straddle pages while a project move is observed.
 const across=async (first,second,n,meta={})=>{
   global.tools.mcp__thread_management__list_threads=async a=>({structuredContent:{threads:a.cursor?[second]:[first],nextCursor:a.cursor?null:"next"}});
   return catalog(op(n),session,meta);
 };
 const a=list(t,"A","same"),b=list(t+1,"B","same");
 for(const [first,second,n] of [[a,b,8],[b,a,9]]){
   r=await across(first,second,n);assert.equal(r.args.outcome.state,"available");
   assert.equal(r.args.outcome.catalog.conversations.length,1);
   assert.equal(r.args.outcome.catalog.conversations[0].projectId,"B");
   assert.equal(r.args.outcome.catalog.conversations[0].sourceUpdatedAt,iso(t+1));
 }
 r=await across(a,list(t,"B","same"),10);assert.equal(r.args.outcome.state,"unavailable");
 const unknown=list(t,null,"same");delete unknown.projectId;
 const explicitNone=list(t,null,"same");
 for(const [first,second,n] of [[unknown,explicitNone,11],[explicitNone,unknown,12]]){
   r=await across(first,second,n);assert.equal(r.args.outcome.state,"available");
   assert.equal(r.args.outcome.catalog.conversations[0].projectKnown,true);
   assert.equal(r.args.outcome.catalog.conversations[0].projectId,null);
 }
 r=await across(a,explicitNone,13);assert.equal(r.args.outcome.state,"unavailable");
 r=await across(a,{...b,product:"ChatGPT Work"},14);assert.equal(r.args.outcome.state,"unavailable");
 const newerUnknown=list(t+1,null,"same");delete newerUnknown.projectId;
 for(const [first,second,n] of [[a,newerUnknown,15],[newerUnknown,a,16]]){
   r=await across(first,second,n);assert.equal(r.args.outcome.state,"available");
   assert.equal(r.args.outcome.catalog.conversations[0].projectKnown,false);
   assert.equal(r.args.outcome.catalog.conversations[0].sourceUpdatedAt,iso(t+1));
 }
 const withList=list(t,"A","old-confirmed"),withoutList=list(t,"A");
 const futureTitle={titles:{[id]:{title:"newer-provisional",update_time:t+1}}};
 for(const [first,second,n] of [[withList,withoutList,17],[withoutList,withList,18]]){
   r=await across(first,second,n,futureTitle);assert.equal(r.args.outcome.state,"available");
   assert.equal(r.args.outcome.catalog.conversations[0].title,"newer-provisional");
   assert.equal(r.args.outcome.catalog.conversations[0].titleSourceUpdatedAt,iso(t+1));
 }
 // Cloud-only path uses a genuine cached title as a query. An exact
 // title hit may attest the required revision without a desktop tool.
 global.tools.mcp__thread_management__list_threads=async()=>({structuredContent:{threads:[list(t,"A")],nextCursor:null}});
 const cached={title:"known name",update_time:t-1,source:"desktop_read_thread_metadata_only"};
 const hit=(overrides={})=>({kind:"conversation",match_kind:"title",conversation_id:id,is_archived:false,is_work:false,update_time:t,title:"known name",...overrides});
 const reset=()=>{mem.set("full-catalog-metadata.json",JSON.stringify({titles:{[id]:cached},projects:{}}));mem.delete("fixed-metadata-queue.json");};
 delete io.readTitle;
 for(const [n,returned,category] of [
   [19,[hit()],null],
   [20,[hit({conversation_id:session})],"cloud_title_no_current_hit"],
   [21,[hit({is_work:true})],"cloud_title_no_current_hit"],
   [22,[hit({match_kind:"content"})],"cloud_title_no_current_hit"],
   [23,[hit({update_time:t-1})],"cloud_title_no_current_hit"],
   [24,[hit({is_archived:true})],"cloud_title_no_current_hit"],
   [25,[hit(),hit({title:"other"})],"cloud_title_ambiguous"],
   [26,[],"cloud_title_no_current_hit"],
   [27,[hit({update_time:t+1})],"source_revision_ahead"]
 ]){
   reset();let queries=0;
   io.searchTitle=async args=>{queries++;assert.deepEqual(args,{query:"known name",sources:["conversation"]});return {structuredContent:{results:returned,next_cursor:null}};};
   r=await apply(op(n));assert.equal(r.accepted,true);assert.equal(queries,1);
   row=published.at(-1).catalog.conversations[0];
   const pending=JSON.parse(mem.get("fixed-metadata-queue.json")).pending;
   if(category===null){assert.equal(pending[id],undefined);assert.equal(row.titleSourceUpdatedAt,undefined);}
   else {assert.equal(pending[id].lastFailureCategory,category);assert.notEqual(row.titleSourceUpdatedAt,undefined);if(n===27){assert.deepEqual(pending[id].lastCloudTitleEvidence,{titleRevision:t+1,requiredRevision:t,sameCachedTitle:true});assert.deepEqual(r.cloudTitleEvidence,{sameCachedTitle:1,differentCachedTitle:0,exactVersion:0,aheadVersion:1});}else assert.equal(pending[id].lastCloudTitleEvidence,undefined);}
 }
 reset();io.searchTitle=async()=>({isError:true,structuredContent:{error:"429 rate limited"}});
 r=await apply(op(28));assert.equal(r.accepted,true);
 let state=JSON.parse(mem.get("fixed-metadata-queue.json"));assert.equal(state.pending[id].lastFailureCategory,"rate_limited");assert.equal(state.nextTitleAttemptAt,now+300000);
 // No known title must not invent a search string or lose the pending row.
 reset();mem.set("full-catalog-metadata.json",JSON.stringify({titles:{},projects:{}}));
 io.searchTitle=async()=>{throw Error("unexpected query")};
 r=await apply(op(29));assert.equal(r.accepted,true);assert.equal(JSON.parse(mem.get("fixed-metadata-queue.json")).pending[id].lastFailureCategory,"cloud_title_query_unavailable");
 reset();io.searchTitle=async()=>({structuredContent:{results:[hit({update_time:t+1,title:"renamed title"})],next_cursor:null}});
 r=await apply(op(30));assert.equal(r.accepted,true);
 state=JSON.parse(mem.get("fixed-metadata-queue.json"));assert.deepEqual(state.pending[id].lastCloudTitleEvidence,{titleRevision:t+1,requiredRevision:t,sameCachedTitle:false});
 assert.deepEqual(r.cloudTitleEvidence,{sameCachedTitle:0,differentCachedTitle:1,exactVersion:0,aheadVersion:1});
 assert.equal(published.at(-1).catalog.conversations[0].titleSourceUpdatedAt,iso(t+1));
 // A new relay can accept independent matching evidence for the exact list
 // revision while retaining both real source timestamps. Old relay gets no
 // such field and continues to display its conservative unresolved mark.
 reset();io.searchTitle=async()=>({structuredContent:{results:[hit({update_time:t+1})],next_cursor:null}});
 r=await apply({...op(31),titleMatchVersion:1});assert.equal(r.accepted,true);
 row=published.at(-1).catalog.conversations[0];
 assert.equal(row.titleSourceUpdatedAt,iso(t+1));assert.equal(row.sourceUpdatedAt,iso(t));
 assert.equal(row.titleVerifiedForListUpdatedAt,iso(t));
 state=JSON.parse(mem.get("fixed-metadata-queue.json"));assert.equal(state.pending[id],undefined);
 const saved=JSON.parse(mem.get("full-catalog-metadata.json"));
 assert.equal(saved.titles[id].verifiedForListRevision,t);
 r=await catalog({...op(32),titleMatchVersion:1},session,saved);
 assert.equal(r.args.outcome.catalog.conversations[0].titleVerifiedForListUpdatedAt,iso(t));
 r=await catalog(op(33),session,saved);
 assert.equal(r.args.outcome.catalog.conversations[0].titleVerifiedForListUpdatedAt,undefined);
 global.tools.mcp__thread_management__list_threads=async()=>({structuredContent:{threads:[list(t+2,"A")],nextCursor:null}});
 r=await catalog({...op(34),titleMatchVersion:1},session,saved);
 assert.equal(r.args.outcome.catalog.conversations[0].titleVerifiedForListUpdatedAt,undefined);
 global.tools.mcp__thread_management__list_threads=async()=>({structuredContent:{threads:[list(t,"A")],nextCursor:null}});
 reset();io.searchTitle=async()=>({structuredContent:{results:[hit({update_time:t+1,title:"different"})],next_cursor:null}});
 r=await apply({...op(35),titleMatchVersion:1});assert.equal(r.accepted,true);
 assert.equal(published.at(-1).catalog.conversations[0].titleVerifiedForListUpdatedAt,undefined);
 assert.equal(JSON.parse(mem.get("fixed-metadata-queue.json")).pending[id].lastFailureCategory,"source_revision_ahead");
 reset();mem.set("full-catalog-metadata.json",JSON.stringify({titles:{[id]:{...cached,update_time:t+1}},projects:{}}));
 mem.set("fixed-metadata-queue.json",JSON.stringify({pending:{[id]:{id,kind:"chat",requiredRevision:t,lastAttemptAt:now-1000,nextTryAt:now+600000,lastFailureCategory:"source_revision_ahead"}},revision:1,lastFullRescanRevision:0}));
 let checked=0;io.searchTitle=async()=>{checked++;return {structuredContent:{results:[hit({update_time:t+1})],next_cursor:null}};};
 r=await apply({...op(36),titleMatchVersion:1});assert.equal(r.accepted,true);assert.equal(checked,1);
 assert.equal(published.at(-1).catalog.conversations[0].titleVerifiedForListUpdatedAt,iso(t));
 console.log("36 catalog/title evidence regressions passed");
})().catch(e=>{console.error(e);process.exitCode=1;});
