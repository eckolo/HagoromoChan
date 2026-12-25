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
 console.log("7 title evidence regressions passed");
})().catch(e=>{console.error(e);process.exitCode=1;});
