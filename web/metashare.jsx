import React,{useEffect,useState} from 'react';
import {Button,Section} from './actions.jsx';
import {MatchObservations} from './library-sources.jsx';

const states={current:'up to date',incoming:'waiting for the published record',dependency:'waiting for a referenced record',blocked:'not applied',
  ambiguous:'ambiguous',missing:'currently unavailable',archived:'archived'};
// How this library's files are matched against the share, and what leaves the server for it.
const matching={
  index:'Local hash index: the server reads the share’s hash index and matches the files here. Matching sends no file hashes.',
  remote:'Remote lookup: the server sends the OSHashes of files that have no match yet to the share. Nothing else about a file leaves the server.',
  offline:'Offline copy: files are matched against the copy of the share stored on this server. Matching sends no file hashes.',
  off:'No file matching: this connection does not match files.'};

/** The share a library takes its metadata from. A library is bound to one share or to none. */
export function LibraryMode({lib,api,run,busy}){
  const path='libraries/'+lib.id+'/metashare';
  const [current,setCurrent]=useState(null),[sourceId,setSourceId]=useState('');
  const [review,setReview]=useState(null),[file,setFile]=useState(null),[error,setError]=useState('');
  function load(data){
    setCurrent(data);setSourceId(data.sourceId||'');setReview(null);setError('');setFile(null);
  }
  useEffect(()=>{
    let live=true;
    api(path).then(data=>{if(live)load(data);}).catch(e=>{if(live)setError(e.message);});
    return ()=>{live=false;};
  },[path,api]);
  const source=current?.sources.find(s=>s.id===sourceId), r=review?.review;
  async function preview(bind){
    setReview(null);
    const body={};
    if(bind){
      body.sourceId=sourceId;body.endpoint=source.endpoint;
      if(file)body.profileFile=JSON.parse(await file.text());
    }
    const result=await api(path+'/preview','POST',body);
    setReview({...result,body});
  }
  return <Section title="Metashare" hint="A library takes its metadata from one share or from none. The binding applies to every video, person, studio, genre, category, tag and source in this library.">
    {error&&<p className="notice error">{error}</p>}
    {current&&<>
      <p>{current.bound?<><strong>Bound to a share</strong> · {current.profile.name}</>:<><strong>Not bound</strong> · {current.profile.name}</>}</p>
      {current.bound?<>
        <p>{current.endpoint}<br/>Share <code>{current.shareId}</code></p>
        {current.error==='profile_pending'?<p className="notice">The share’s profile changed during the last check. Pacanido takes the new profile at the next check.</p>:
          current.error&&<p className="notice error">{['source_authentication','read_unavailable'].includes(current.error)?'Read access unavailable.':'Sync paused ('+current.error+').'} {current.nextCheck?'Pacanido will retry.':'Check the source and review the binding again.'}</p>}
        <p>Last check {current.checkedAt?new Date(current.checkedAt*1000).toLocaleString():'pending'}.{current.states.length>0&&' Linked records: '+current.states.map(s=>s.count+' '+(states[s.state]||s.state)).join(' · ')}</p>
        {current.nextCheck!=null&&<p>Next library check {new Date(current.nextCheck*1000).toLocaleString()}</p>}
        {current.requestsToday!=null&&<p>Requests sent to this service today (UTC): {Number(current.requestsToday).toLocaleString()}. The daily allowance is set by the share for each role. The default is 10,000 requests per member across all keys.</p>}
        {current.sources.some(s=>s.id===current.sourceId&&s.matchMode)&&<MatchObservations key={current.generation} lib={lib}
          source={{id:current.sourceId,endpoint:current.endpoint}} api={api} run={run} busy={busy}/>}
      </>:<p className="hint">Without a share the library shows placeholders from its file names, or what another metadata source supplies.</p>}
      <form key={current.generation||'unbound'} onSubmit={e=>{e.preventDefault();run(()=>preview(true),'');}} onChange={()=>setReview(null)}>
        <label>Server connection<select required value={sourceId} onChange={e=>{setSourceId(e.target.value);setFile(null);}}>
          <option value="">Select a verified API source</option>
          {current.sources.map(s=><option key={s.id} value={s.id}>{s.name} — {s.endpoint} ({s.id})</option>)}
        </select></label>
        <p>Preview uses the server key to check the share and account and download the published profile when available. You can review the changes before confirming.</p>
        <details key={sourceId}><summary>Import the profile file manually</summary>
          <label>Official pacanido profile export<input type="file" accept=".json,application/json" onChange={e=>setFile(e.target.files[0])}/>
            <small>Choose the share’s JSON export for a new or revised custom profile. Standard and matching installed profiles need no file.</small></label>
        </details>
        <p>After confirmation Pacanido matches this library’s files against the share by OSHash, sends linked IDs, revisions and change tokens and reads published records and artwork. The review says whether hashes leave the server. Published records replace local metadata and follow every later change on the share.</p>
        <p>Match observations require separate consent. Removing the binding stops reports for that share.</p>
        <div className="actions"><Button type="submit" label={current.bound?'Preview the binding again':'Preview binding'} disabled={!source}/>
          {current.bound&&<Button type="button" danger label="Remove binding…" onClick={()=>run(()=>preview(false),'')}/>}</div>
      </form>
      {r&&<div className="notice">
        <h3>{r.bound?'Review the binding':'Review removing the binding'}</h3>
        <p>{r.impact.videos} videos and {r.impact.records} shared records.{r.previousSourceId&&' '+r.impact.unresolved+' linked records of the previous connection are not up to date.'} {r.impact.observationGrants} existing observation grants.</p>
        {r.bound?<>
          <p>{r.endpoint}<br/>Share <code>{r.shareId}</code><br/>Server member <code>{r.serverMemberId}</code></p>
          <p>{r.enablesMatching?'This enables the following matching mode. ':'File matching stays as it is. '}{matching[r.matchMode]||r.matchMode||'It is not set for this connection.'}
            {r.matchMode==='index'&&' The index is read '+(r.enablesMatching?'now and then ':'')+'every '+r.indexIntervalMinutes+' minutes.'}</p>
          {r.observations&&(r.observations.enabled?<p>Match observations are already enabled for this connection.</p>:
            <label><input type="checkbox" checked={!!review.sendObservations} disabled={busy}
              onChange={e=>setReview({...review,sendObservations:e.target.checked})}/>
              <span>Send match observations to {r.endpoint}
                <small>Optional. Reports the OSHash and published video and version IDs of existing and future matches, including probable matches. Requires Read and Confirm. You can turn this off at any time.</small></span></label>)}
          <p>{r.impact.linked} links will be checked. Linked records take the published version and follow every later change.</p>
          <p>Profile {r.before.id} → {r.after.id} · Publisher {r.after.publisherRevision??'Standard'} · Local revision {r.after.revision}</p>
          <p>{r.after.name} · {{download:'Downloaded from the share',file:'Imported from the selected file',installed:'Already installed'}[r.profileSource]}</p>
          {r.profileDescription&&<p>{r.profileDescription}</p>}
          <ul>{r.affected.map(l=><li key={l.id}>{l.name} · {l.dependentRecords} records with profile values</li>)}</ul>
          <details><summary>Profile definitions before and after</summary><pre>{JSON.stringify([r.before.definition,r.after.definition],null,2)}</pre></details>
        </>:<p>Published records are no longer checked. Local metadata, the source and the current profile remain.</p>}
        {r.stopsMatching&&<p>File matching against the previous share stops. Its source stays in the library as a reference.</p>}
        <div className="actions"><Button primary={r.bound} danger={!r.bound} label={r.bound?'Confirm binding':'Remove binding'} onClick={()=>run(async()=>{
          load(await api(path,'PUT',{...review.body,confirmation:review.confirmation}));
          if(r.bound&&review.sendObservations){
            try{
              const consent=await api('libraries/'+lib.id+'/references/'+encodeURIComponent(r.sourceId)+'/match-observations',
                'PUT',{enabled:true,endpoint:r.endpoint});
              if(!consent.enabled)throw new Error('Permission: '+consent.permission.replaceAll('_',' ')+'.');
            }catch(e){throw new Error('Library bound. Check match observations. '+e.message);}
          }
        },r.bound?'Library bound to the share.':'Binding removed.')}/><Button label="Cancel" onClick={()=>setReview(null)}/></div>
      </div>}
    </>}
  </Section>;
}
