(async function(op,session,metadata,options={}){
if(!op||op.provider!=="chatgpt"||!op.accountScope||!["catalog","catalog_recent"].includes(op.kind)||op.identity!==null||!op.requestId||!(op.cursor===null||typeof op.cursor==="string")||Date.parse(op.expiresAt)<=Date.now())throw Error("invalid operation");
const iso=t=>{if(typeof t!=="number"||!Number.isFinite(t))return null;const m=Math.round(t*1e6),sec=Math.floor(m/1e6);return new Date(sec*1000).toISOString().slice(0,19)+"."+String(m-sec*1e6).padStart(6,"0")+"Z"};
const titles=metadata.titles??{},projects=metadata.projects??{},known=metadata.latestTimes??{};
let cursor=op.cursor,seen=new Map(),cursors=new Set(cursor?[cursor]:[]),valid=true,pages=0;
do {
 const r=await tools.mcp__thread_management__list_threads({children_only:false,archived:false,limit:50,...(cursor?{cursor}:{})});
 const x=r.structuredContent??JSON.parse(r.content[0].text);
 if(r.isError||!Array.isArray(x.threads)||!(x.nextCursor===null||typeof x.nextCursor==="string")||(x.nextCursor!==null&&cursors.has(x.nextCursor))){valid=false;break}
 for(const t of x.threads){
  if(!["ChatGPT","ChatGPT Work"].includes(t.product))continue;
  const id=t.threadId?.match(/^https:\/\/chatgpt\.com\/c\/([0-9a-f-]{36})$/i)?.[1];
  if(!id||!iso(t.updatedAt)){valid=false;break}
  const pk=Object.hasOwn(t,"projectId")&&(t.projectId===null||typeof t.projectId==="string"),pid=pk?t.projectId:null;
  const ttl=titles[id],source=t.updatedAt,project=pid?projects[pid]:null;
  const listTitle=typeof t.title==="string"&&t.title.trim()?t.title:null;
  const titleRevision=ttl&&iso(ttl.update_time);
  const exact=titleRevision&&titleRevision===iso(source);
  const usable=titleRevision&&typeof ttl.title==="string"&&ttl.title.trim()&&
    (exact||op.titleEvidenceVersion===1);
  // A title lookup must never promote the revision of unrelated listing
  // fields (such as project membership and latest-message evidence).
  const row={identity:{provider:op.provider,accountScope:op.accountScope,conversationId:id},kind:t.product==="ChatGPT Work"?"work":"chat",
    title:listTitle??(usable?ttl.title:null),projectKnown:pk,projectId:pid,projectName:project?.title??null,
    sourceUpdatedAt:iso(source),latestMessageAt:known[id]&&iso(known[id].update_time)===iso(source)?known[id].created_at:null,latestExcerpt:null};
  if(!listTitle&&usable&&!exact&&op.titleEvidenceVersion===1){
   row.titleSourceUpdatedAt=titleRevision;
   if(op.titleMatchVersion===1&&iso(ttl.verifiedForListRevision)===row.sourceUpdatedAt&&ttl.update_time>=source)
     row.titleVerifiedForListUpdatedAt=row.sourceUpdatedAt;
  }
  if(op.catalogMetadataVersion===1&&project?.title&&iso(project.update_time))row.projectNameUpdatedAt=iso(project.update_time);
  if(seen.has(id)){
   const old=seen.get(id);
   if(old.kind!==row.kind){valid=false;break}
   // Overlapping provider pages may observe a real move at different list
   // revisions. The newest row wins, independently of page order.
   if(old.sourceUpdatedAt>row.sourceUpdatedAt)continue;
   if(old.sourceUpdatedAt===row.sourceUpdatedAt){
    if(old.projectKnown&&row.projectKnown&&old.projectId!==row.projectId){valid=false;break}
    if(!row.projectKnown&&old.projectKnown){row.projectKnown=true;row.projectId=old.projectId;row.projectName=old.projectName;
     if(old.projectNameUpdatedAt)row.projectNameUpdatedAt=old.projectNameUpdatedAt;else delete row.projectNameUpdatedAt;}
    const oldConfirmed=old.title!==null&&!old.titleSourceUpdatedAt,confirmed=row.title!==null&&!row.titleSourceUpdatedAt;
    if(oldConfirmed&&confirmed&&old.title!==row.title){valid=false;break}
    const oldTitleVersion=old.titleSourceUpdatedAt??old.sourceUpdatedAt,newTitleVersion=row.titleSourceUpdatedAt??row.sourceUpdatedAt;
    if(old.title!==null&&(row.title===null||oldTitleVersion>newTitleVersion||oldTitleVersion===newTitleVersion&&oldConfirmed&&!confirmed)){
     row.title=old.title;if(old.titleSourceUpdatedAt)row.titleSourceUpdatedAt=old.titleSourceUpdatedAt;else delete row.titleSourceUpdatedAt;
     if(old.titleVerifiedForListUpdatedAt)row.titleVerifiedForListUpdatedAt=old.titleVerifiedForListUpdatedAt;else delete row.titleVerifiedForListUpdatedAt;
    }else if(old.title!==null&&row.title!==null&&!oldConfirmed&&!confirmed&&oldTitleVersion===newTitleVersion&&old.title!==row.title){valid=false;break}
   }
  }
  seen.set(id,row)
 }
 if(!valid)break;pages++;cursor=x.nextCursor;if(cursor===null)break;cursors.add(cursor)
}while(seen.size<=50&&pages<4);
const conv=[...seen.values()];if(conv.length>100)valid=false;
const catalog=valid?{conversations:conv,nextCursor:cursor}:null;
if(catalog&&op.kind==="catalog_recent"&&op.fullCatalogRescanVersion===1&&options.requiresFullRescan===true)catalog.requiresFullRescan=true;
return {args:{session_id:session,outcome:{operation:op,state:valid?"available":"unavailable",catalog,history:null}},
stats:{pages,count:conv.length,titles:conv.filter(c=>c.title).length,unverifiedTitles:conv.filter(c=>c.titleSourceUpdatedAt&&c.titleSourceUpdatedAt!==c.sourceUpdatedAt&&c.titleVerifiedForListUpdatedAt!==c.sourceUpdatedAt).length,projectNames:conv.filter(c=>c.projectName).length,latestTimes:conv.filter(c=>c.latestMessageAt).length,hasContinuation:!!cursor}}
})
