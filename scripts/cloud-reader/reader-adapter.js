(async function runCloudReader(event, io, cfg) {
  const uuid = x => typeof x === "string" && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(x);
  const json = r => { if (!r || r.isError) return null; try { return r.structuredContent ?? JSON.parse(r.content[0].text); } catch { return null; } };
  const readJson = async (path, fallback) => { try { const x=await io.read(path); return x===null?fallback:JSON.parse(x); } catch { return fallback; } };
  const save = (path, value) => io.write(path, JSON.stringify(value));
  const mergeTitles=(dest,src)=>{for(const [id,t] of Object.entries(src??{}))if(uuid(id)&&typeof t?.title==="string"&&t.title.trim()&&Number.isFinite(t.update_time)){
    const prior=dest[id];
    if(!prior||prior.update_time<t.update_time)dest[id]=t;
    else if(prior.update_time===t.update_time&&prior.title===t.title&&!prior.verifiedForListRevision)dest[id]=t;
  }};
  const retryable=r=>r?.isError===true&&(/timed out|network|temporar/i.test(r.structuredContent?.error??""));
  const parseTime=x=>typeof x==="string"&&Number.isFinite(Date.parse(x));
  const timeNow=()=>io.now();
  const epochSeconds=x=>{const v=Date.parse(x);const f=x.match(/\.(\d+)Z$/i)?.[1];return f ? Math.floor(v/1000)+Number("0."+f) : v/1000;};
  const revisionIso=t=>{if(!Number.isFinite(t))return null;const m=Math.round(t*1e6),sec=Math.floor(m/1e6);return new Date(sec*1000).toISOString().slice(0,19)+"."+String(m-sec*1e6).padStart(6,"0")+"Z";};
  const d=event?.data;
  if(event?.name!=="cloud.read.requested"||d?.channel_id!=="hagoromo-cloud-reader"||!uuid(d.session_id)||!uuid(d.operation_id)||event.eventId!=="cloud_read_"+d.operation_id)return {status:"ignored"};
  const request={session_id:d.session_id,operation_id:d.operation_id};
  const receiptPath="receipts/"+d.operation_id+".json";
  const prior=await readJson(receiptPath,null);
  if(prior?.accepted===true&&prior.session_id===d.session_id)return {status:"already_accepted",...prior};
  let pending=await io.getPending(request);
  if(retryable(pending))pending=await io.getPending(request);
  const op=json(pending)?.operation;
  if(!op||op.requestId!==d.operation_id||op.provider!=="chatgpt"||op.accountScope!==cfg.accountScope||!parseTime(op.expiresAt)||Date.parse(op.expiresAt)<=timeNow()||!(op.cursor===null||typeof op.cursor==="string")||!["catalog","catalog_recent","history"].includes(op.kind))return {status:"unconfirmed_operation"};
  if(op.kind!=="history"&&op.identity!==null)return {status:"scope_mismatch"};
  if(op.kind==="history"&&(!uuid(op.identity?.conversationId)||op.identity.provider!==op.provider||op.identity.accountScope!==op.accountScope))return {status:"scope_mismatch"};
  let outcome={operation:op,state:"unavailable",catalog:null,history:null};
  let stats={},cursorRecord=null,queueState=null,metadata=null,rescanMarker=null;
  if(op.kind!=="history"){
    metadata=await readJson("full-catalog-metadata.json",null);
    if(metadata){
      const scan=await readJson("metadata-only-title-scan.json",null);
      mergeTitles(metadata.titles??={},scan?.titles);
      queueState=await readJson("fixed-metadata-queue.json",{pending:{},revision:0,lastFullRescanRevision:0,scanAppliedKey:null});
      queueState.pending??={};
      // Full rescan only when an actual metadata enrichment changed records,
      // not as a heuristic about missing titles. Once per revision.
      const completedScan = scan && scan.ok>=cfg.initialCount;
      const scanKey=completedScan ? scan.checked_at : null;
      const needRescan=op.kind==="catalog_recent"&&op.cursor===null&&op.fullCatalogRescanVersion===1&&
        ((scanKey!==null&&queueState.scanAppliedKey!==scanKey)||(queueState.revision>queueState.lastFullRescanRevision&&(op.titleEvidenceVersion===1||Object.keys(queueState.pending).length===0||timeNow()-(queueState.lastFullRescanAt??0)>=3600000)));
      const built=await io.catalog(op,d.session_id,metadata,{requiresFullRescan:needRescan});
      outcome=built.args.outcome;stats=built.stats;
      if(outcome.state==="available"){
        for(const row of outcome.catalog.conversations){
          const id=row.identity.conversationId, revision=epochSeconds(row.sourceUpdatedAt);
          if(!row.title||(row.titleSourceUpdatedAt&&row.titleSourceUpdatedAt!==row.sourceUpdatedAt&&row.titleVerifiedForListUpdatedAt!==row.sourceUpdatedAt))
            { const previous=queueState.pending[id]; queueState.pending[id]=previous&&previous.requiredRevision===revision&&previous.kind===row.kind?previous:{id,kind:row.kind,requiredRevision:revision}; }
          else delete queueState.pending[id];
        }
        const scanInProgress=scan&&scan.active!==false&&scan.attempted<cfg.initialCount&&timeNow()-Date.parse(scan.checked_at)<600000;
        if(!scanInProgress&&(io.readTitle||io.searchTitle)&&Object.keys(queueState.pending).length>0&&timeNow()+90000<Date.parse(op.expiresAt)&&timeNow()>=(queueState.nextTitleAttemptAt??0)){
          // Tightly bounded and revision-checked; never fetch bodies. New
          // rows enter the same pending queue, not hand-picked searches.
          // The provider restores one read per minute. Preserve unused credit, capped
          // at five, so a five-minute recent scan can use the accrued budget
          // without requesting more than the replenishment rate.
          let nextCredit=Math.max(queueState.nextTitleAttemptAt??timeNow(),timeNow()-4*60000);
          const credits=Math.min(5,Math.max(0,1+Math.floor((timeNow()-nextCredit)/60000)));
          const candidates=Object.values(queueState.pending).filter(item=>(item.nextTryAt??0)<=timeNow()||op.titleMatchVersion===1&&item.lastFailureCategory==="source_revision_ahead"&&item.titleMatchAttempted!==1).sort((a,b)=>Number(!!metadata.titles[a.id])-Number(!!metadata.titles[b.id])||(a.lastAttemptAt??0)-(b.lastAttemptAt??0)||b.requiredRevision-a.requiredRevision||a.id.localeCompare(b.id)).slice(0,credits);
          for(const item of candidates){
            if(timeNow()+60000>=Date.parse(op.expiresAt))break;
            const cached=metadata.titles[item.id];
            if(cached&&revisionIso(cached.update_time)===revisionIso(item.requiredRevision)){delete queueState.pending[item.id];continue;}
            if(cached&&cached.update_time>item.requiredRevision&&item.lastAttemptAt&&timeNow()-item.lastAttemptAt<3600000&&!(op.titleMatchVersion===1&&item.titleMatchAttempted!==1)){
              // A newer independent title is usable with a mark, but the
              // list still owns its own revision. Wait for it to catch up.
              item.lastFailureCategory="source_revision_ahead";
              item.lastObservedRevision=cached.update_time;
              item.nextTryAt=timeNow()+600000;continue;
            }
            let sourceRevision, sourceTitle, titleSource;
            if(!io.readTitle){
              // Cloud-only title verification: use only a previously acquired
              // genuine title as the query. Search may not find renamed/new
              // conversations; leave those pending rather than inventing a name.
              if(!io.searchTitle||typeof cached?.title!=="string"||!cached.title.trim()||
                 /[\u0000-\u001f\u007f-\u009f]/.test(cached.title.trim())){
                item.lastFailureCategory="cloud_title_query_unavailable";
                item.nextTryAt=timeNow()+3600000;continue;
              }
              const query=[...cached.title.trim()].slice(0,120).join("");
              let cursor=null, hit=null, failed=null;
              for(let n=0;n<2;n++){
                if(timeNow()+60000>=Date.parse(op.expiresAt))break;
                const raw=await io.searchTitle({query,sources:["conversation"],...(cursor?{cursor}:{})});
                const result=json(raw);
                if(!result||!Array.isArray(result.results)){
                  const errorText=JSON.stringify(raw?.structuredContent??raw?.content??null);
                  failed=/rate.?limit|too many|retry.after|429/i.test(errorText)?"rate_limited":"provider_unavailable";break;
                }
                const matches=result.results.filter(h=>h.kind==="conversation"&&h.match_kind==="title"&&h.conversation_id===item.id&&h.is_archived===false&&h.is_work===(item.kind==="work")&&Number.isFinite(h.update_time)&&h.update_time>=item.requiredRevision&&typeof h.title==="string"&&!!h.title.trim()&&!/[\u0000-\u001f\u007f-\u009f]/.test(h.title.trim()));
                if(matches.length===1){hit=matches[0];break;}
                if(matches.length>1){failed="cloud_title_ambiguous";break;}
                if(typeof result.next_cursor!=="string"||!result.next_cursor||result.next_cursor===cursor)break;
                cursor=result.next_cursor;
              }
              nextCredit+=60000;queueState.nextTitleAttemptAt=nextCredit;
              item.lastAttemptAt=timeNow();item.nextTryAt=timeNow()+600000;
              if(op.titleMatchVersion===1)item.titleMatchAttempted=1;
              if(!hit){
                item.lastFailureCategory=failed??"cloud_title_no_current_hit";
                delete item.lastCloudTitleEvidence;
                if(failed==="rate_limited"){queueState.nextTitleAttemptAt=timeNow()+300000;break;}
                continue;
              }
              sourceRevision=hit.update_time;sourceTitle=hit.title;titleSource="global_search_title_hit";
              // Record evidence, not names. Never treat equality of strings
              // as proof that the list's revision has been verified.
              item.lastCloudTitleEvidence={titleRevision:sourceRevision,requiredRevision:item.requiredRevision,sameCachedTitle:cached.title.trim()===sourceTitle.trim()};
              const counter=stats.cloudTitleEvidence??={sameCachedTitle:0,differentCachedTitle:0,exactVersion:0,aheadVersion:0};
              counter[item.lastCloudTitleEvidence.sameCachedTitle?"sameCachedTitle":"differentCachedTitle"]++;
              counter[revisionIso(sourceRevision)===revisionIso(item.requiredRevision)?"exactVersion":"aheadVersion"]++;
            }else{
            const raw=await io.readTitle({threadId:item.id,includeTurns:false,includeOutputs:false,maxOutputCharsPerItem:0});
            nextCredit+=60000; queueState.nextTitleAttemptAt=nextCredit;
            item.lastAttemptAt=timeNow(); item.nextTryAt=timeNow()+600000;
            const t=json(raw);
            if(!t?.thread){
              const errorText=JSON.stringify(raw?.structuredContent??raw?.content??null);
              item.lastFailureCategory=/rate.?limit|too many|retry.after|429/i.test(errorText)?"rate_limited":"provider_unavailable";
              if(item.lastFailureCategory==="rate_limited"){queueState.nextTitleAttemptAt=timeNow()+300000;break;}
              continue;
            }
            if(t.thread.id!==item.id||t.thread.kind!=="chatgpt"||t.thread.isWork!==(item.kind==="work")){item.lastFailureCategory="identity_or_kind_mismatch";continue;}
            if(!Array.isArray(t.turns)||t.turns.length!==0){item.lastFailureCategory="metadata_only_contract_failed";continue;}
            sourceRevision=t.thread.updatedAt; sourceTitle=t.thread.title; titleSource="desktop_read_thread_metadata_only";
            if(!Number.isFinite(sourceRevision)||sourceRevision<item.requiredRevision){
              item.lastFailureCategory="source_revision_stale";
              item.lastObservedRevision=Number.isFinite(sourceRevision)?sourceRevision:null;
              item.lastObservedTitlePresent=typeof sourceTitle==="string"&&!!sourceTitle.trim();
              // A separately indexed title hit can attest the actual required revision.
              // Never infer equivalence from a timestamp tolerance or content hit.
              if(io.searchTitle&&item.lastObservedTitlePresent&&!/[\u0000-\u001f\u007f-\u009f]/.test(sourceTitle.trim())&&timeNow()+60000<Date.parse(op.expiresAt)){
                const query=[...sourceTitle.trim()].slice(0,120).join("");
                let cursor=null, hit=null;
                const inspected=[];
                for(let page=0;page<2;page++){
                  const result=json(await io.searchTitle({query,sources:["conversation"],...(cursor?{cursor}:{})}));
                  if(!result||!Array.isArray(result.results))break;
                  for(const h of result.results.filter(h=>h.kind==="conversation"&&h.conversation_id===item.id).slice(0,4))inspected.push({matchKind:h.match_kind??null,archived:h.is_archived??null,isWork:h.is_work??null,revision:Number.isFinite(h.update_time)?h.update_time:null,titlePresent:typeof h.title==="string"&&!!h.title.trim()});
                  const matches=result.results.filter(h=>h.kind==="conversation"&&h.match_kind==="title"&&h.conversation_id===item.id&&h.is_archived===false&&h.is_work===(item.kind==="work")&&Number.isFinite(h.update_time)&&h.update_time>=item.requiredRevision&&typeof h.title==="string"&&!!h.title.trim()&&!/[\u0000-\u001f\u007f-\u009f]/.test(h.title.trim()));
                  if(matches.length===1){hit=matches[0];break;}
                  if(matches.length>1||typeof result.next_cursor!=="string"||!result.next_cursor||result.next_cursor===cursor)break;
                  cursor=result.next_cursor;
                }
                item.lastTitleFallback=hit?"verified_title_hit":"no_verified_current_title_hit";
                item.lastTitleFallbackEvidence=inspected.slice(0,8);
                if(hit){sourceRevision=hit.update_time;sourceTitle=hit.title;titleSource="global_search_title_hit";}
              }
              if(!Number.isFinite(sourceRevision))continue;
              // With explicit support on the receiving relay, preserve the
              // real title even when freshness cannot be confirmed. An
              // older relay cannot represent this mark, so do not send it.
            }
            }
            if(typeof sourceTitle!=="string"||!sourceTitle.trim()){item.lastFailureCategory="title_absent";continue;}
            const name=sourceTitle.trim();
            if(/[\u0000-\u001f\u007f-\u009f]/.test(name)){item.lastFailureCategory="title_invalid";continue;}
            const exact=revisionIso(sourceRevision)===revisionIso(item.requiredRevision);
            if(!exact&&op.titleEvidenceVersion!==1)continue;
            // Never replace a more recent title in the cache; unchanged
            // evidence does not advance the rescan revision.
            const priorTitle=metadata.titles[item.id];
            if(!priorTitle||sourceRevision>priorTitle.update_time||
               (sourceRevision===priorTitle.update_time&&name===priorTitle.title&&priorTitle.source!==titleSource)){
              const changed=!priorTitle||priorTitle.title!==name||priorTitle.update_time!==sourceRevision;
              metadata.titles[item.id]={title:name,update_time:sourceRevision,source:titleSource};
              if(changed)queueState.revision++;
            }
            const selected=metadata.titles[item.id];
            // Only an independently re-observed exact-ID title with the
            // same cached text and actual title source revision can attest
            // this particular list revision. No version substitution.
            const proof=op.titleMatchVersion===1&&!io.readTitle&&item.lastCloudTitleEvidence?.sameCachedTitle===true&&
              item.lastCloudTitleEvidence.requiredRevision===item.requiredRevision&&
              item.lastCloudTitleEvidence.titleRevision===selected.update_time&&
              sourceRevision===selected.update_time&&selected.title===sourceTitle.trim()&&
              sourceRevision>=item.requiredRevision&&
              revisionIso(sourceRevision)!==revisionIso(item.requiredRevision);
            if(proof&&selected.verifiedForListRevision!==item.requiredRevision){
              selected.verifiedForListRevision=item.requiredRevision;queueState.revision++;
            }
            if(proof||revisionIso(selected.update_time)===revisionIso(item.requiredRevision))delete queueState.pending[item.id];
            else {
              item.lastFailureCategory=selected.update_time<item.requiredRevision?"source_revision_stale":"source_revision_ahead";
              item.lastObservedRevision=selected.update_time;
              item.lastObservedTitlePresent=true;
            }
            const row=outcome.catalog.conversations.find(x=>x.identity.conversationId===item.id);
            if(row&&(op.titleEvidenceVersion===1||revisionIso(selected.update_time)===row.sourceUpdatedAt)){
              row.title=selected.title;
              if(op.titleEvidenceVersion===1&&revisionIso(selected.update_time)!==row.sourceUpdatedAt)
                row.titleSourceUpdatedAt=revisionIso(selected.update_time);
              else delete row.titleSourceUpdatedAt;
              if(op.titleMatchVersion===1&&row.titleSourceUpdatedAt&&
                 revisionIso(selected.verifiedForListRevision)===row.sourceUpdatedAt&&selected.update_time>=epochSeconds(row.sourceUpdatedAt))
                row.titleVerifiedForListUpdatedAt=row.sourceUpdatedAt;
              else delete row.titleVerifiedForListUpdatedAt;
            }
          }
          stats.titles=outcome.catalog.conversations.filter(c=>c.title).length;
          stats.unverifiedTitles=outcome.catalog.conversations.filter(c=>c.titleSourceUpdatedAt&&c.titleSourceUpdatedAt!==c.sourceUpdatedAt&&c.titleVerifiedForListUpdatedAt!==c.sourceUpdatedAt).length;
        }
        if(needRescan){rescanMarker={scanKey,revision:queueState.revision};}
      }
    }
  }else if(op.historyEvidenceVersion===2){
    let before=10;
    const pagePath="history-cursor-"+d.session_id+"-"+op.identity.conversationId+".json";
    const cursorPath=cursor=>io.encode?"history-cursor-v2/"+d.session_id+"/"+op.identity.conversationId+"/"+io.encode.sha256(io.encode.utf8(cursor))+".json":null;
    const validBefore=n=>[0,2,10].includes(n);
    const binding=async cursor=>{
      const path=cursorPath(cursor);
      if(path){
        try{const raw=await io.read(path);if(raw!==null){const entry=JSON.parse(raw);return entry?.cursor===cursor&&validBefore(entry.before)?{before:entry.before,source:"immutable"}:null;}}
        catch{return null;}
      }
      const legacy=await readJson(pagePath,{});
      return Object.hasOwn(legacy,cursor)&&validBefore(legacy[cursor])?{before:legacy[cursor],source:"legacy"}:null;
    };
    const bound=op.cursor===null?null:await binding(op.cursor);
    const phase=op.cursor===null?"latest":"older";
    if(bound)before=bound.before;
    let page=null, rawHistory=null;
    // Diagnostics contain only a fixed reason code per rejected row. Never
    // persist raw IDs, offsets, timestamps, previews or conversation contents.
    const rowInvalidReason=x=>{
      if(!x||typeof x.message_id!=="string"||x.message_id.length===0||x.message_id.length>512||
          x.message_id!==x.message_id.trim()||/[\u0000-\u001f\u007f-\u009f]/.test(x.message_id))return "invalid_message_id";
      if(!["user","assistant"].includes(x.role))return "invalid_role";
      if(typeof x.text!=="string")return "invalid_body_type";
      if(x.text.length>1048576)return "body_limit_exceeded";
      if(typeof x.content_omitted!=="boolean")return "missing_omission_flag";
      if(!parseTime(x.created_at)||!parseTime(x.updated_at??x.created_at))return "invalid_timestamp";
      if(Date.parse(x.updated_at??x.created_at)<Date.parse(x.created_at))return "timestamp_order_invalid";
      if((x.start_offset??0)!==0||(x.end_offset??[...x.text].length)!==[...x.text].length)return "partial_text_offsets";
      return null;
    };
    const validRow=x=>rowInvalidReason(x)===null;
    const validCursor=c=>typeof c==="string"&&c.length>=1&&c.length<=8192;
    const validRowsEnvelope=p=>p?.conversation_id===op.identity.conversationId&&Array.isArray(p.messages)&&p.messages.length<=100;
    const validCompleteEnvelope=p=>validRowsEnvelope(p)&&(op.cursor!==null||p.next_cursor===null)&&
      (p.previous_cursor===null||validCursor(p.previous_cursor));
    // A partial response cannot attest page boundaries. A missing or
    // unusable continuation must not prevent storing authenticated rows,
    // and it never implies exhaustion while the gap flag remains set.
    const eligiblePartial=p=>op.historyGapVersion===1&&p?.truncated===true&&validRowsEnvelope(p);
    const partialEvidence=p=>{
      const counts=new Map(),rows=[],rejected={},recovered={};
      let offsetRecoveredRows=0;
      for(const x of p.messages)if(typeof x?.message_id==="string")counts.set(x.message_id,(counts.get(x.message_id)??0)+1);
      // Do not choose between duplicate IDs or accept invalid identity,
      // role, timestamp or body metadata. On an explicitly truncated page
      // only, otherwise verified identity can survive a body-offset issue.
      // BodyPreview is prefix evidence: never put a middle/tail fragment
      // there. Preserve a genuine offset-zero prefix only, not a whole body.
      for(const x of p.messages){
        let reason=rowInvalidReason(x);
        if((reason===null||reason==="partial_text_offsets")&&counts.get(x.message_id)!==1)reason="duplicate_message_id";
        if(reason===null){rows.push(x);continue;}
        if(reason==="partial_text_offsets"){
          const start=x.start_offset??0,end=x.end_offset,chars=[...x.text].length;
          const prefix=start===0&&Number.isSafeInteger(end)&&end>=chars&&chars>0;
          const mode=prefix?"known_prefix":"identity_only";
          recovered[mode]=(recovered[mode]??0)+1;
          offsetRecoveredRows++;
          rows.push({...x,content_omitted:true,text:prefix?x.text:""});
          continue;
        }
        rejected[reason]=(rejected[reason]??0)+1;
      }
      return {rows,rejected,recovered,offsetRecoveredRows};
    };
    const partialCursor=p=>validCursor(p.previous_cursor)&&p.previous_cursor!==op.cursor?p.previous_cursor:null;
    const validComplete=p=>validCompleteEnvelope(p)&&p.truncated===false&&
      new Set(p.messages.map(x=>x?.message_id)).size===p.messages.length&&p.messages.every(validRow);
    let emptyGap=null;
    for(const n of op.cursor===null?[10,2,0]:bound?[before]:[]){
      before=n;
      rawHistory=await io.history({conversation_id:op.identity.conversationId,before_turns:n,after_turns:0,...(op.cursor===null?{}:{cursor:op.cursor})});
      page=json(rawHistory);
      // Keep any individually valid row or usable actual continuation
      // immediately. Only an empty, cursorless latest partial can benefit
      // from the existing smaller requests; never change a bound older range.
      if(eligiblePartial(page)){
        if(op.cursor!==null||partialEvidence(page).rows.length>0||partialCursor(page)!==null||n===0)break;
        emptyGap={page,before,rawHistory};
        continue;
      }
      if(!page||page.truncated===false)break;
    }
    // A subsequent unavailable or invalid response cannot erase the earlier
    // authenticated gap observation, and supplies no rows or cursor of its own.
    if(emptyGap&&!eligiblePartial(page)&&!validComplete(page)){
      ({page,before,rawHistory}=emptyGap);
    }
    // A truncated latest page sometimes reflects the provider's response
    // budget, not missing source text. Probe narrower *latest* ranges only
    // while the same operation still has time. Never rebind an older cursor.
    // The anchor and exact per-row revisions must agree before a narrower
    // page can upgrade existing evidence. A narrower complete page can
    // stand on its own only when it covers every original row and retains
    // a real older cursor when the original page indicated older history.
    let narrowedAttempts=0,narrowedBodyUpgrades=0,narrowedOutcomes={};
    const noteProbe=k=>{narrowedOutcomes[k]=(narrowedOutcomes[k]??0)+1;};
    let upgradedPartial=null;
    if(op.cursor===null&&eligiblePartial(page)&&before===10){
      const initial=partialEvidence(page);
      const knownAnchor=typeof page.anchor_message_id==="string"&&page.anchor_message_id.length>0;
      if(initial.rows.length>0&&(knownAnchor||initial.rows.some(x=>x.content_omitted))){
        const matches=(old,fresh)=>old.message_id===fresh.message_id&&old.role===fresh.role&&
          old.created_at===fresh.created_at&&(old.updated_at??old.created_at)===(fresh.updated_at??fresh.created_at)&&
          fresh.content_omitted===false&&(old.content_omitted?fresh.text.startsWith(old.text):old.text===fresh.text);
        const replacements=new Map();
        for(const n of [2,0]){
          if(timeNow()+60000>=Date.parse(op.expiresAt)){noteProbe("deadline");break;}
          const probe=await io.history({conversation_id:op.identity.conversationId,before_turns:n,after_turns:0});
          narrowedAttempts++;
          const candidate=json(probe);
          if(!validComplete(candidate)){noteProbe(!candidate?"provider_unavailable":candidate.truncated===true?"provider_truncated":"invalid_complete_page");continue;}
          const candidateAnchor=typeof candidate.anchor_message_id==="string"&&candidate.anchor_message_id.length>0&&candidate.messages.some(x=>x.message_id===candidate.anchor_message_id);
          if(!candidateAnchor||knownAnchor&&candidate.anchor_message_id!==page.anchor_message_id){noteProbe("anchor_unconfirmed");continue;}
          const byId=new Map(candidate.messages.map(x=>[x.message_id,x]));
          const compatible=initial.rows.filter(x=>byId.has(x.message_id)&&matches(x,byId.get(x.message_id)));
          // Conflicting overlapping evidence may be a concurrent edit or a
          // different provider snapshot. Do not import any of that page.
          if(initial.rows.some(x=>byId.has(x.message_id)&&!matches(x,byId.get(x.message_id)))){noteProbe("overlap_conflict");continue;}
          if(knownAnchor&&Object.keys(initial.rejected).length===0&&compatible.length===initial.rows.length&&
             (partialCursor(page)===null||candidate.previous_cursor!==null)){
            page=candidate;before=n;rawHistory=probe;
            narrowedBodyUpgrades=compatible.filter(x=>x.content_omitted).length;
            upgradedPartial=null;
            noteProbe("complete_narrow_range");
            break;
          }
          const priorCount=replacements.size;
          for(const row of compatible)if(row.content_omitted)replacements.set(row.message_id,byId.get(row.message_id));
          noteProbe(replacements.size>priorCount?"exact_body_upgrade":"no_additional_verified_rows");
          if(replacements.size){
            upgradedPartial=initial.rows.map(x=>replacements.get(x.message_id)??x);
            narrowedBodyUpgrades=replacements.size;
          }
        }
      }else noteProbe(initial.rows.length===0?"no_identified_rows":"anchor_absent_no_incomplete_body");
    }
    // An incomplete body may belong to a turn outside the narrower
    // latest window. Re-read only already identified rows from this
    // authenticated latest operation, at their exact provider message ID.
    // Use neither the probe's cursor nor its unrelated rows; even success
    // can repair a body only and cannot certify the original page range.
    let targetedAttempts=0,targetedBodyUpgrades=0,targetedOutcomes={};
    const noteTarget=k=>{targetedOutcomes[k]=(targetedOutcomes[k]??0)+1;};
    if(op.cursor===null&&eligiblePartial(page)&&typeof page.anchor_message_id==="string"&&page.anchor_message_id.length>0){
      const observed=upgradedPartial??partialEvidence(page).rows;
      const replacements=new Map();
      for(const old of observed.filter(x=>x.content_omitted).slice(0,2)){
        if(timeNow()+60000>=Date.parse(op.expiresAt)){noteTarget("deadline");break;}
        const raw=await io.history({conversation_id:op.identity.conversationId,message_id:old.message_id,before_turns:0,after_turns:0});
        targetedAttempts++;
        const candidate=json(raw);
        if(!validRowsEnvelope(candidate)||typeof candidate.truncated!=="boolean"||candidate.anchor_message_id!==old.message_id){
          noteTarget(!candidate?"provider_unavailable":"identity_unconfirmed");continue;
        }
        const exact=candidate.messages.filter(x=>x?.message_id===old.message_id);
        if(exact.length!==1){noteTarget(exact.length===0?"message_not_returned":"duplicate_message_id");continue;}
        const fresh=exact[0];
        if(!validRow(fresh)||fresh.content_omitted!==false){noteTarget(fresh.content_omitted===true?"body_omitted":"body_invalid");continue;}
        if(fresh.role!==old.role||fresh.created_at!==old.created_at||
          (fresh.updated_at??fresh.created_at)!==(old.updated_at??old.created_at)||!fresh.text.startsWith(old.text)){
          noteTarget("revision_or_prefix_conflict");continue;
        }
        replacements.set(old.message_id,fresh);
        noteTarget("exact_body_upgrade");
      }
      if(replacements.size){
        upgradedPartial=observed.map(x=>replacements.get(x.message_id)??x);
        targetedBodyUpgrades=replacements.size;
      }
    }
    const m=page?.messages;
    const partial=eligiblePartial(page);
    const valid=partial||validComplete(page);
    if(valid){
      const evidence=partial?partialEvidence(page):null;
      const rows=evidence?(upgradedPartial??evidence.rows):m;
      const older=partial?partialCursor(page):page.previous_cursor;
      // The provider cursor defines the returned page. The local chronological view
      // uses genuine createdAt timestamps, not necessarily the provider array order.
      // Do not change cursors, invent a global sequence, or weaken cross-page checks.
      const ordered=rows.map((x,i)=>({x,i})).sort((a,b)=>Date.parse(a.x.created_at)-Date.parse(b.x.created_at)||a.i-b.i).map(v=>v.x);
      outcome={operation:op,state:"available",catalog:null,history:{identity:op.identity,requestedCursor:op.cursor,entries:ordered.map(x=>({sourceMessageId:x.message_id,role:x.role,text:x.content_omitted?"":x.text,createdAt:x.created_at,sourceUpdatedAt:x.updated_at??x.created_at,sourceOrder:null,bodyComplete:!x.content_omitted,finalAssistantAnswer:false,finalityKnown:x.role==="assistant"?false:null,bodyPreview:x.content_omitted&&x.text?x.text:null})),nextOlderCursor:older,...(partial?{mayHaveGaps:true}:{})}};
      stats={rows:rows.length,completeBodies:rows.filter(x=>!x.content_omitted).length,unknownFinality:rows.filter(x=>x.role==="assistant").length,hasOlder:older!==null,before_turns:before,historyOrderNormalized:ordered.some((x,i)=>x!==rows[i]),...(partial?{historyMayHaveGaps:true,providerTruncated:true,providerReturnedRows:m.length,rejectedRows:m.length-rows.length,rejectedRowReasons:evidence.rejected,offsetRecoveredRows:evidence.offsetRecoveredRows,offsetRecoveryReasons:evidence.recovered,continuationUnconfirmed:older===null}: {})};
      if(older!==null){
        const path=cursorPath(older);
        if(path)cursorRecord={path,value:{cursor:older,before},legacy:false};
        else cursorRecord={path:pagePath,value:{[older]:before},legacy:true};
      }
    }else{
      const code=String(rawHistory?.structuredContent?.error_code??"").toUpperCase();
      const category=op.cursor!==null&&!bound?"cursor_settings_unavailable":!page?(/^(FORBIDDEN|PERMISSION_DENIED|UNAUTHORIZED|ACCESS_DENIED)$/.test(code)?"provider_access_denied":/^(RATE_LIMITED|RESOURCE_EXHAUSTED|TOO_MANY_REQUESTS)$/.test(code)?"provider_rate_limited":/^(NOT_FOUND)$/.test(code)?"provider_not_found":"provider_unavailable"):page.conversation_id!==op.identity.conversationId?"provider_identity_mismatch":page.truncated===true?"provider_page_truncated":"provider_page_contract_invalid";
      let detail=null;
      if(category==="provider_page_contract_invalid"){
        if(page.truncated!==false)detail="missing_complete_page_flag";
        else if(op.cursor===null&&page.next_cursor!==null)detail="latest_page_has_newer_cursor";
        else if(!(page.previous_cursor===null||typeof page.previous_cursor==="string"))detail="invalid_older_cursor";
        else if(!Array.isArray(m))detail="messages_missing";
        else if(m.length>100)detail="row_limit_exceeded";
        else if(new Set(m.map(x=>x?.message_id)).size!==m.length)detail="duplicate_message_id";
        else if(m.some(x=>!x||typeof x.message_id!=="string"||!x.message_id.length||!["user","assistant"].includes(x.role)||typeof x.text!=="string"||typeof x.content_omitted!=="boolean"))detail="invalid_row_shape";
        else if(m.some(x=>(x.start_offset??0)!==0||(x.end_offset??[...x.text].length)!==[...x.text].length))detail="partial_text_offsets";
        else if(m.some(x=>!parseTime(x.created_at)||!parseTime(x.updated_at??x.created_at)))detail="invalid_timestamp";
        else if(m.some((x,i)=>i&&Date.parse(m[i-1].created_at)>Date.parse(x.created_at)))detail="nonmonotonic_order";
        else detail="other_contract_mismatch";
      }
      stats={historyFailureCategory:category,historyFailureDetail:detail,before_turns:before};
    }
    if(narrowedAttempts||Object.keys(narrowedOutcomes).length){stats.narrowedAttempts=narrowedAttempts;stats.narrowedBodyUpgrades=narrowedBodyUpgrades;stats.narrowedOutcomes=narrowedOutcomes;}
    if(targetedAttempts||Object.keys(targetedOutcomes).length){stats.targetedAttempts=targetedAttempts;stats.targetedBodyUpgrades=targetedBodyUpgrades;stats.targetedOutcomes=targetedOutcomes;}
    stats.historyPhase=phase;
    stats.cursorSettingsSource=bound?.source??(phase==="latest"?"not_required":"missing");
    if(io.encode)stats.historyTargetDigest=io.encode.sha256(io.encode.utf8(op.identity.conversationId));
  }else if(op.kind==="history"){
    stats={historyFailureCategory:"unsupported_history_evidence_version"};
    if(io.encode)stats.historyTargetDigest=io.encode.sha256(io.encode.utf8(op.identity.conversationId));
  }
  if(timeNow()>=Date.parse(op.expiresAt))return {status:"expired",kind:op.kind};
  // A next cursor may be requested as soon as completion is published.
  // Persist the exact validated options first, without mutating an existing binding.
  // Per-cursor keys avoid lost updates between distinct concurrent cursor writes.
  if(cursorRecord){
    try{
      if(cursorRecord.legacy)throw Error("cursor encoder unavailable");
      const existing=await io.read(cursorRecord.path);
      // A legacy binding was already published and cannot be reinterpreted.
      const legacyRaw=await io.read("history-cursor-"+d.session_id+"-"+op.identity.conversationId+".json");
      if(legacyRaw!==null){
        const legacy=JSON.parse(legacyRaw);
        if(Object.hasOwn(legacy,cursorRecord.value.cursor)&&legacy[cursorRecord.value.cursor]!==cursorRecord.value.before)throw Error("legacy cursor options conflict");
      }
      if(existing!==null&&JSON.stringify(JSON.parse(existing))!==JSON.stringify(cursorRecord.value))throw Error("cursor options conflict");
      if(existing===null)await save(cursorRecord.path,cursorRecord.value);
      const saved=await io.read(cursorRecord.path);
      if(saved===null||JSON.stringify(JSON.parse(saved))!==JSON.stringify(cursorRecord.value))throw Error("cursor options unconfirmed");
    }catch{
      outcome={operation:op,state:"unavailable",catalog:null,history:null};
      stats={historyFailureCategory:"cursor_settings_persistence_failed",historyFailureDetail:null,before_turns:stats.before_turns,historyPhase:stats.historyPhase,cursorSettingsSource:stats.cursorSettingsSource,historyTargetDigest:stats.historyTargetDigest};
    }
  }
  if(timeNow()>=Date.parse(op.expiresAt))return {status:"expired",kind:op.kind};
  // The bound below uses the conservative escaped JSON size, not guessed
  // message lengths. The large-result path uses exact bytes and digest.
  const args={session_id:d.session_id,outcome};
  const large=JSON.stringify(args).replace(/[^\x00-\x7F]/g,"xxxxxx").length>=250000;
  let response=null;
  if(large&&outcome.state==="available"&&op.resultChunkVersion===1&&io.stage&&io.encode){
    const bytes=io.encode.utf8(JSON.stringify(outcome));
    if(bytes.length<=8*1024*1024){
      const digest=io.encode.sha256(bytes);
      for(let offset=0;offset<bytes.length;offset+=144*1024){
        const fragment={session_id:d.session_id,operation_id:d.operation_id,total_bytes:bytes.length,sha256:digest,offset,data_base64url:io.encode.base64url(bytes.slice(offset,offset+144*1024))};
        let r=await io.stage(fragment);if(retryable(r))r=await io.stage(fragment);
        const x=json(r);if(!x||x.total_bytes!==bytes.length||x.received_bytes!==Math.min(bytes.length,offset+144*1024))return {status:"chunk_unconfirmed",kind:op.kind};
        if(x.completed===true)response={accepted:true,first_completion:x.first_completion};
      }
    }
  }
  if(!response){
    if(large){args.outcome={operation:op,state:"unavailable",catalog:null,history:null};if(op.kind==="history")stats.historyFailureCategory="result_size_or_chunk_transport_unavailable";}
    let r=await io.complete(args);if(retryable(r))r=await io.complete(args);
    response=json(r);
  }
  const result={operation_id:d.operation_id,session_id:d.session_id,kind:op.kind,state:args.outcome.state,accepted:response?.accepted===true,first_completion:response?.first_completion===true,...stats,checked_at:new Date(timeNow()).toISOString()};
  if(result.accepted){
    if(queueState&&metadata){
      if(rescanMarker){queueState.scanAppliedKey=rescanMarker.scanKey;queueState.lastFullRescanRevision=rescanMarker.revision;queueState.lastFullRescanAt=timeNow();}
      await save("full-catalog-metadata.json",metadata);
      await save("fixed-metadata-queue.json",queueState);
    }
    if(args.outcome.catalog)result.ids=args.outcome.catalog.conversations.map(x=>x.identity.conversationId);
    await save(receiptPath,result);
  }
  return {status:result.accepted?"accepted":"unconfirmed_completion",...result};
})