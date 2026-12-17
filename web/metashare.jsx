import React,{useEffect,useState} from 'react';
import {availability} from './catalog-references.jsx';
import {Button,Section} from './actions.jsx';

export function LibraryMode({lib,api,run}){
  const path='libraries/'+lib.id+'/metashare';
  const [current,setCurrent]=useState(null),[mode,setMode]=useState('personal'),[plugin,setPlugin]=useState('');
  const [review,setReview]=useState(null),[file,setFile]=useState(null),[error,setError]=useState('');
  function load(data){
    setCurrent(data);setMode(data.mode);setPlugin(data.plugin||'');setReview(null);setError('');setFile(null);
  }
  useEffect(()=>{
    let live=true;
    api(path).then(data=>{if(live)load(data);}).catch(e=>{if(live)setError(e.message);});
    return ()=>{live=false;};
  },[path,api]);
  const source=current?.sources.find(s=>s.id===plugin), r=review?.review;
  async function preview(){
    setReview(null);
    const body={mode};
    if(mode==='metashare'){
      body.plugin=plugin;body.endpoint=source.endpoint;
      if(file)body.profileFile=JSON.parse(await file.text());
    }
    const result=await api(path+'/preview','POST',body);
    setReview({...result,body});
  }
  return <Section title="Library mode" hint="One choice applies to every video, person, studio, genre, category, tag and source in this library.">
    {error&&<p className="notice error">{error}</p>}
    {current&&<>
      <p>Current mode <strong>{current.mode==='personal'?'Personal':'Metashare'}</strong> · {current.profile.name}</p>
      {current.plugin&&<>
        <p>{current.endpoint}<br/>Share <code>{current.shareId}</code></p>
        {current.error&&<p className="notice error">{['source_authentication','read_unavailable'].includes(current.error)?'Read access unavailable.':'Sync paused ('+current.error+').'} {current.nextCheck?'Pacanido will retry.':'Check the source and review the mode again.'}</p>}
        <p>Last check {current.checkedAt?new Date(current.checkedAt*1000).toLocaleString():'pending'}. {current.states.map(s=>s.count+' '+availability(s.state)).join(' · ')}</p>
        {current.nextCheck!=null&&<p>Next library check {new Date(current.nextCheck*1000).toLocaleString()}</p>}
        <small>Open the native editor to review differences and submission decisions.</small>
      </>}
      <form key={current.generation||'personal'} onSubmit={e=>{e.preventDefault();run(preview,'');}} onChange={()=>setReview(null)}>
        <label>Mode<select value={mode} onChange={e=>setMode(e.target.value)}>
          <option value="personal">Personal</option><option value="metashare">Metashare</option>
        </select></label>
        {mode==='metashare'?<>
          <label>Server connection<select required value={plugin} onChange={e=>{setPlugin(e.target.value);setFile(null);}}>
            <option value="">Select a verified API source</option>
            {current.sources.map(s=><option key={s.id} value={s.id}>{s.name} — {s.endpoint} ({s.id})</option>)}
          </select></label>
          <p>Preview uses the server key to check the share and account and download the published profile when available. You can review the changes before installing it.</p>
          <details key={plugin}><summary>Import a file from an older share</summary>
            <label>Official pacanido profile export<input type="file" accept=".json,application/json" onChange={e=>setFile(e.target.files[0])}/>
              <small>Choose the share’s JSON export for a new or revised custom profile. Standard and matching installed profiles need no file.</small></label>
          </details>
          <p>After confirmation Pacanido sends linked IDs, revisions and change tokens and reads published records and artwork. It never submits your edits.</p>
        </>:<p>Personal mode stops published record checks. Local metadata, source settings, saved comparisons and the current profile remain. Review pending submissions separately in the editor.</p>}
        <p>Lookup and automatic OSHash feedback have separate settings. This change leaves those permissions intact.</p>
        <Button type="submit" label="Preview changes" disabled={mode==='metashare'&&!source}/>
      </form>
      {r&&<div className="notice">
        <h3>Review {r.mode==='personal'?'Personal':'Metashare'} mode</h3>
        <p>{r.impact.videos} videos and {r.impact.records} shared records. {r.impact.pending} pending decisions and {r.impact.unresolved} comparisons needing attention on the previous connection. {r.impact.observationGrants} feedback grants remain.</p>
        {r.shareId&&<>
          <p>{r.endpoint}<br/>Share <code>{r.shareId}</code><br/>Server member <code>{r.serverMemberId}</code></p>
          {r.addReferenceOnlyGrant&&<p>This adds reference-only access for the selected source.</p>}
          <p>{r.impact.linked} links will be checked. Matching records receive future published updates automatically. Differences require review.</p>
          <p>Profile {r.before.id} → {r.after.id} · Publisher {r.after.publisherRevision??'Standard'} · Local revision {r.after.revision}</p>
          <p>{r.after.name} · {{download:'Downloaded from the share',file:'Imported from the selected file',installed:'Already installed'}[r.profileSource]}</p>
          {r.profileDescription&&<p>{r.profileDescription}</p>}
          <ul>{r.affected.map(l=><li key={l.id}>{l.name} · {l.dependentRecords} records with profile values {l.willPause&&'· Sync will pause for review'}</li>)}</ul>
          <details><summary>Profile definitions before and after</summary><pre>{JSON.stringify([r.before.definition,r.after.definition],null,2)}</pre></details>
          <details><summary>Additional submission requirements</summary><ul>{r.recordTypes.map(t=><li key={t.type}>{t.type} · {t.fields.filter(f=>f.requiredBy==='share').map(f=>f.name).join(', ')||'None'}</li>)}</ul></details>
        </>}
        <div className="actions"><Button primary label="Confirm library mode" onClick={()=>run(async()=>{
          load(await api(path,'PUT',{...review.body,confirmation:review.confirmation}));
        },'Library mode saved.')}/><Button label="Cancel" onClick={()=>setReview(null)}/></div>
      </div>}
    </>}
  </Section>;
}
