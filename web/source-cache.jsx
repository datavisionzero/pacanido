import React,{useEffect,useState} from 'react';
import {Badge,Button,Section,formatDate,onSubmit,ask} from './actions.jsx';

export const collections={people:'People',studios:'Studios',genres:'Genres',tags:'Tags',categories:'Categories',sources:'Video sources',videos:'Videos and versions',hashIndex:'Hash index'};

function LocalSearch({api,path,kind}){
  const [results,setResults]=useState(null),[error,setError]=useState(''),[busy,setBusy]=useState(false);
  async function search(query,field,offset=0){
    setBusy(true);setError('');
    try{
      const items=await api(path+'?'+new URLSearchParams({query,field,offset,limit:21}));
      setResults({query,field,offset,items});
    }catch(e){setError(e.message);}finally{setBusy(false);}
  }
  return <>
    <form onChange={()=>setResults(null)} onSubmit={onSubmit(form=>search(form.get('query'),form.get('field')))}>
      <label>Find by<select name="field" disabled={busy}>
        <option value="name">Name or title</option><option value="id">Source record ID or external ID</option>
        {['videos','hashIndex'].includes(kind)&&<option value="hash">OSHash or SHA-256</option>}
      </select></label>
      <label>Search local records<input type="search" name="query" maxLength={255} disabled={busy} placeholder="Leave the name empty to browse"/></label>
      <Button icon="search" label="Search locally" disabled={busy}/>
    </form>
    {error&&<p className="notice error">{error}</p>}
    {results&&<>
      {results.items.length?<ul className="cards">{results.items.slice(0,20).map(item=><li key={item.id}>
        {item.image&&<img loading="lazy" alt="" width="56" height="56" style={{objectFit:'cover'}} src={'/admin/'+path+'/images/'+item.image}/>}
        <div className="card-main"><strong>{item.name}</strong>{kind==='videos'&&!item.versions&&<Badge>No file version</Badge>}
          <small className="path">{[item.id,item.externalId1,item.externalId2].filter(Boolean).join(' · ')}</small></div>
      </li>)}</ul>:<p className="empty">No records found.</p>}
      <div className="actions">
        {results.offset>0&&<Button disabled={busy} icon="back" label="Previous page" onClick={()=>search(results.query,results.field,results.offset-20)}/>}
        {results.items.length>20&&<Button disabled={busy} icon="next" label="Next page" onClick={()=>search(results.query,results.field,results.offset+20)}/>}
      </div>
    </>}
  </>;
}

function bytes(value){
  if(value<1024)return value+' B';
  return value<1048576?(value/1024).toFixed(1)+' KiB':(value/1048576).toFixed(1)+' MiB';
}

function LibraryCache({api,run,path,plugin,info,mode}){
  const [jobs,setJobs]=useState(null),[error,setError]=useState(''),[selected,setSelected]=useState(''),[version,setVersion]=useState(0);
  useEffect(()=>{
    let active=true,timer;
    async function poll(){
      try{
        const data=await api(path);
        if(!active)return;
        setJobs(data);setError('');
        const running=data.some(j=>j.state==='syncing');
        if(plugin.enabled&&(running||data.some(j=>j.due)))timer=setTimeout(poll,running?1500:15000);
      }catch(e){if(active)setError(e.message);}
    }
    poll();
    return ()=>{active=false;clearTimeout(timer);};
  },[path,version,plugin.enabled]);
  const offered=info.capabilities.includes('sync')?(info.syncCollections||[]).filter(k=>Object.hasOwn(collections,k)):[];
  const options=Array.from(new Set([...(jobs||[]).map(j=>j.collection),...offered]));
  const required=mode==='offline'?'videos':mode==='index'?'hashIndex':null;
  const kind=options.includes(selected)?selected:options.includes(required)?required:options[0];
  const job=jobs?.find(j=>j.collection===kind);
  const target=path+'/'+kind;
  const change=(suffix,method,body,message)=>run(async()=>{
    await api(target+suffix,method,body);
    setVersion(v=>v+1);
  },message);
  if(error)return <><p className="notice error">{error}</p><Button icon="scan" label="Reload" onClick={()=>setVersion(v=>v+1)}/></>;
  if(!jobs)return <p>Loading local catalog …</p>;
  if(!kind)return <p className="empty">No collections available.</p>;
  return <>
    {required&&<p className="hint">File matching uses the last completed update of {collections[required]}. {mode==='offline'&&'Updates are manual. Sync People with portraits to include them in offline imports.'}</p>}
    <label>Collection<select value={kind} onChange={e=>setSelected(e.target.value)}>
      {options.map(k=><option key={k} value={k}>{collections[k]}{jobs.some(j=>j.collection===k)?' · '+jobs.find(j=>j.collection===k).state:''}</option>)}
    </select></label>
    {job&&<div aria-live="polite">
      <p><Badge tone={job.state==='failed'?'warn':'neutral'}>{job.state}</Badge> {job.records.toLocaleString()} local records · {bytes(job.bytes)} including pending data</p>
      <small>{job.processed.toLocaleString()} processed · {job.completedAt?'Last updated '+formatDate(job.completedAt):'No completed update yet'}
        {job.due&&job.state!=='syncing'?' · Next update '+formatDate(job.due):''}</small>
      {job.error&&<p className="callout">{job.error}{job.state==='syncing'&&' Retrying at '+formatDate(job.due)+'.'}</p>}
    </div>}
    {!plugin.enabled&&<p className="hint">Updates stop while the source is disabled.</p>}
    {!offered.includes(kind)?<p className="hint">This service no longer offers updates for this collection.</p>:
      job?.state!=='syncing'&&<form key={kind+':'+version} onSubmit={onSubmit(form=>change('','PUT',{
        intervalMinutes:Number(form.get('interval')),images:form.has('images'),rebuild:form.has('rebuild')
      },'Catalog update requested.'))}>
        {mode!=='offline'&&<label>Update schedule<select name="interval" defaultValue={job?.intervalMinutes||0}>
          <option value="0">Manual</option><option value="5">Every 5 minutes</option><option value="15">Every 15 minutes</option><option value="60">Hourly</option><option value="1440">Daily</option><option value="10080">Weekly</option>
          {job?.intervalMinutes>0&&![5,15,60,1440,10080].includes(job.intervalMinutes)&&<option value={job.intervalMinutes}>Every {job.intervalMinutes} minutes</option>}
        </select></label>}
        {info.capabilities.includes('artwork')&&['people','videos'].includes(kind)&&<label>
          <input type="checkbox" name="images" defaultChecked={!!job?.images}/><span>Include {kind==='people'?'portraits':'covers'}
          <small>Changing this setting downloads the collection again.</small></span></label>}
        {job&&<label><input type="checkbox" name="rebuild"/><span>Request a fresh snapshot</span></label>}
        <Button primary icon="scan" disabled={!plugin.enabled} label={job?.state==='paused'?'Resume sync':'Save and sync now'}/>
      </form>}
    {job&&<div className="actions">
      {job.state!=='paused'&&(job.state==='syncing'||!!job.due)&&<Button icon="power" label="Pause sync" onClick={()=>change('/pause','POST',undefined,'Sync paused.')}/>}
      <Button danger icon="trash" label="Clear collection…" onClick={async()=>{
        if(await ask({title:'Clear the local '+collections[kind]+' collection?',body:'Removes the local copy and its update schedule for this library.',confirm:'Clear collection',danger:true}))change('','DELETE',undefined,'Local collection cleared.');
      }}/>
    </div>}
  </>;
}

const cachePath=(library,plugin)=>'libraries/'+library+'/metadata-sources/'+encodeURIComponent(plugin.id)+'/cache';

/** The local reference catalog of one library: collection, schedule, sync state, pause and clear. */
export function LibraryCatalog({plugin,library,api,run}){
  const mode=plugin.libraryModes[library.id];
  const path=cachePath(library.id,plugin);
  return <div className="library-catalog">
    <h3>Local reference catalog</h3>
    <p className="hint">A local copy of service collections for this library. It stays separate from library metadata and playback.</p>
    <LibraryCache key={path+mode} mode={mode} path={path} api={api} run={run} plugin={plugin} info={plugin.connection.capabilities}/>
  </div>;
}

/** Searches the local reference catalogs. Nothing is sent to the service. */
export function LocalRecords({plugin,libraries,api}){
  const available=libraries.filter(l=>plugin.libraries.includes(l.id));
  const [selected,setSelected]=useState(''),[chosen,setChosen]=useState(''),[jobs,setJobs]=useState(null),[error,setError]=useState('');
  const library=available.find(l=>l.id===selected)||available[0];
  const path=library&&cachePath(library.id,plugin);
  useEffect(()=>{
    if(!path)return;
    let live=true;setJobs(null);setError('');
    api(path).then(data=>{if(live)setJobs(data);},e=>{if(live)setError(e.message);});
    return ()=>{live=false;};
  },[path]);
  const done=(jobs||[]).filter(j=>j.completedAt);
  const job=done.find(j=>j.collection===chosen)||done[0];
  return <Section title="Local records" hint="Searches the last completed update of the local reference catalog. Your search stays on this server.">
    {!library?<p className="empty">Enable this source for a library to keep a local reference catalog.</p>:<>
      {available.length>1&&<label>Library<select value={library.id} onChange={e=>{setSelected(e.target.value);setChosen('');}}>
        {available.map(l=><option key={l.id} value={l.id}>{l.name}</option>)}</select></label>}
      {error?<p className="notice error">{error}</p>:!jobs?<p>Loading local catalog …</p>:!job?
        <p className="empty">No local records{available.length>1?' for '+library.name:''} yet. Sync a collection under <a href={'#plugins/'+encodeURIComponent(plugin.id)+'/libraries'}>Libraries</a>.</p>:<>
        {done.length>1&&<label>Collection<select value={job.collection} onChange={e=>setChosen(e.target.value)}>
          {done.map(j=><option key={j.collection} value={j.collection}>{collections[j.collection]}</option>)}</select></label>}
        <LocalSearch key={path+job.collection+job.completedAt} api={api} path={path+'/'+job.collection} kind={job.collection}/>
      </>}
    </>}
  </Section>;
}
