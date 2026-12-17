import React,{useEffect,useState} from 'react';
import {Badge,Button} from './actions.jsx';
import {request,kinds,roles,roleLabel,label,schemas,toInput} from './catalog-model.jsx';
import {collections} from './source-cache.jsx';

export function availability(state){
  const german=navigator.language.startsWith('de');
  if(state==='missing')return german?'Derzeit nicht verfügbar':'Currently unavailable';
  if(state==='archived')return german?'Archiviert':'Archived';
  return state;
}

export function Provenance({lib,kind,id}){
  const [links,setLinks]=useState([]);
  useEffect(()=>{
    let live=true;
    request('libraries/'+lib+'/references/links/'+kind+'/'+id).then(items=>{if(live)setLinks(items);}).catch(()=>setLinks([]));
    return ()=>{live=false;};
  },[lib,kind,id]);
  return links.map(link=><p className="hint path" key={JSON.stringify([link.plugin,link.remoteId])}>
    {link.sourceName} · {link.remoteId}{!link.connected&&' · disconnected'}
    {['missing','archived'].includes(link.state)&&<> · <strong>{availability(link.state)}</strong>
      <br/>Last successful read {link.lastSuccessfulAt?new Date(link.lastSuccessfulAt*1000).toLocaleString():'unknown'}
      {link.nextCheck!=null&&<> · Next library check {new Date(link.nextCheck*1000).toLocaleString()}</>}</>}
    {['source_authentication','read_unavailable'].includes(link.syncError)&&<> · Read access unavailable. Review the library connection.</>}</p>);
}

const identity=e=>JSON.stringify([e.plugin,e.kind,e.id]);
function picture(path,item){
  return item.image&&<img loading="lazy" alt="" width="56" height="64" src={'/admin/'+path+'/images/'+item.token}
    onError={e=>e.currentTarget.hidden=true}/>;
}

function RecordReview({item,choices,change,profile,path}){
  const {kind,fields,matches,linked}=item;
  const choice=choices[item.token]||{};
  const selected=matches.find(m=>m.id===choice.target);
  return <div className="reference-entry">
    <div className="heading">{picture(path,item)}<div className="card-main"><strong>{item.name}</strong>
      <Badge>{kinds[kind].singular}</Badge><small>{item.source} · {item.id}</small></div></div>
    {linked?<p className="hint">Linked to {selected?.name} · {linked}</p>:
      <label>Library record<select value={choice.target||''} onChange={e=>change(item,e.target.value)}>
        {matches.length>0&&<option value="">Choose how to handle possible matches</option>}
        <option value="new">Create a new {kinds[kind].singular}</option>
        {matches.map(m=><option key={m.id} value={m.id}>{m.name} · {[m.data.handle,m.data.externalId1,m.data.externalId2,m.id].filter(Boolean).join(' · ')}</option>)}
      </select></label>}
    {selected?<Differences profile={profile} kind={kind} fields={fields} current={selected.data} checked={choice.update}
      toggle={key=>change(item,selected.id,key)}/>:
      <dl className="facts">{Object.entries(fields).filter(([key])=>key!=='name').map(([key,v])=>
        <div key={key}><dt>{label(profile,kind,key)}</dt><dd>{toInput(v)}</dd></div>)}</dl>}
    {choice.target==='new'&&item.dependency&&<>
      <p className="hint">{kind==='categories'?'Parent category':'Studio owner'}</p>
      <RecordReview item={item.dependency} choices={choices} change={change} profile={profile} path={path}/>
    </>}
  </div>;
}

function Differences({profile,kind,fields,current,checked,toggle}){
  const keys=Object.keys(fields).filter(k=>fields[k]!=null&&toInput(current[k])!==toInput(fields[k]));
  if(!keys.length)return <p className="hint">All supplied fields match.</p>;
  return <fieldset className="options"><legend>{kind==='videos'?'Choose fields for this draft':'Optional changes to the shared library record'}</legend>
    {kind!=='videos'&&<small>Unchecked fields stay as they are. Changes affect every video using this record.</small>}
    {keys.map(k=><label key={k}><input type="checkbox" checked={checked.includes(k)} onChange={()=>toggle(k)}/>
      <span>{label(profile,kind,k)}<small>{toInput(current[k])||'Empty'} → {toInput(fields[k])}</small></span></label>)}
  </fieldset>;
}

function Review({item,profile,path,form,setForm,file,videoId,done}){
  const video=item.kind==='videos';
  const [role,setRole]=useState(roles[0]);
  const parts=video?item.parts:[{entry:item,role:item.kind==='people'?role:null}];
  const unique=[...new Map(parts.map(p=>[p.entry.token,p.entry])).values()];
  const [choices,setChoices]=useState(()=>{
    const initial={};
    function add(e){
      initial[e.token]={target:e.linked||(e.matches.length?'':'new'),update:[]};
      if(e.dependency)add(e.dependency);
    }
    unique.forEach(add);
    return initial;
  });
  const [fields,setFields]=useState(()=>Object.keys(item.fields).filter(k=>!form.fields[k]?.length||file&&k==='title'));
  const [version,setVersion]=useState('');
  function change(entry,target,key){
    const old=choices[entry.token].update;
    const update=!key?[]:old.includes(key)?old.filter(k=>k!==key):[...old,key];
    setChoices({...choices,[entry.token]:{target,update}});
  }
  function ready(e){
    const target=choices[e.token].target;
    return target&&(target!=='new'||!e.dependency||ready(e.dependency));
  }
  function selection(e){
    const {target,update}=choices[e.token];
    return target==='new'?{token:e.token,create:true,dependency:e.dependency?selection(e.dependency):undefined}:
      {token:e.token,target,revision:e.matches.find(m=>m.id===target).revision,update};
  }
  function apply(){
    const next=structuredClone(form);
    if(video){
      next.videoReference=item.token;
      next.videoOrigin=item.source+' · '+item.id;
      for(const def of schemas.videos)if(fields.includes(def.key))next.fields[def.key]=def.type==='aliases'?item.fields[def.key]:toInput(item.fields[def.key]);
      if(file&&version)next.versions[file.id]=item.versions.find(v=>v.id===version).versionLabel||'';
    }
    for(const {entry:e,role:r} of [...parts].sort((a,b)=>(a.sortOrder??Infinity)-(b.sortOrder??Infinity))){
      const reference=selection(e),match=e.matches.find(m=>m.id===reference.target);
      const name=match&&!reference.update.includes('name')?match.name:e.name;
      const entry={id:match?.id,ref:identity(e),reference,name,detail:name+' · '+e.source+' · '+e.id};
      if(e.kind==='sources'){next.source=[entry];continue;}
      const list=r?next.credits[r]:next.links[e.kind];
      const index=list.findIndex(v=>v.ref===entry.ref||entry.id&&v.id===entry.id);
      if(index===-1)list.push(entry);else list[index]=entry;
      if(r)for(const other of roles)next.credits[other]=next.credits[other].map(v=>v.ref===entry.ref?entry:v);
    }
    setForm(next);done();
  }
  const alreadyLinked=video&&item.linked&&item.linked!==videoId;
  return <div className="reference-review">
    {video&&<>
      <div className="heading">{picture(path,item)}<strong>{item.name}</strong><small>{item.source} · {item.id}</small></div>
      {alreadyLinked&&<p className="notice error">This source video is already linked to a different library video. Assign the file as a version there.</p>}
      {item.matches.filter(m=>m.id!==videoId).map(m=><p className="hint" key={m.id}>Possible existing video · {m.name} · {m.id}</p>)}
      <Differences profile={profile} kind="videos" fields={item.fields} current={form.fields} checked={fields}
        toggle={key=>setFields(fields.includes(key)?fields.filter(k=>k!==key):[...fields,key])}/>
      {!item.versions.length&&<p className="hint">The source lists no file version for this video yet, so no file is matched to it automatically. You can still use its metadata. The video stays linked to this source entry, and a file that matches a later version joins it.</p>}
      {file&&item.versions.length>0&&<label>Version label<select value={version} onChange={e=>setVersion(e.target.value)}>
        <option value="">Keep draft label</option>
        {item.versions.map(v=><option value={v.id} key={v.id}>{v.versionLabel||v.id} · {Object.values(v.hashes).join(' · ')}</option>)}
      </select></label>}
      {parts.some(p=>p.entry.kind==='sources')&&<p className="hint">This selection replaces the draft’s video source.</p>}
      {parts.filter(p=>p.role).map((p,i)=><p key={i}>{roleLabel(profile,p.role)} · {p.entry.name}</p>)}
    </>}
    {item.kind==='people'&&<label>Credit as<select value={role} onChange={e=>setRole(e.target.value)}>
      {roles.map(r=><option key={r} value={r}>{roleLabel(profile,r)}</option>)}</select></label>}
    {unique.map(e=><RecordReview key={e.token} item={e} choices={choices} change={change} profile={profile} path={path}/>)}
    <p className="hint">Changes are applied when you save the video. Review selections expire after an hour or a server restart.</p>
    <Button type="button" icon="add" primary disabled={!!alreadyLinked||!unique.every(ready)} label="Use in draft" onClick={apply}/>
  </div>;
}

export function ReferencePanel({lib,...props}){
  const path='libraries/'+lib+'/references';
  const [sources,setSources]=useState([]),[error,setError]=useState(''),[busy,setBusy]=useState(false);
  const [mode,setMode]=useState(''),[kind,setKind]=useState(''),[query,setQuery]=useState(''),[page,setPage]=useState(null),[selected,setSelected]=useState(null);
  useEffect(()=>{
    let active=true;
    request(path).then(rows=>{if(active)setSources(rows);}).catch(e=>{if(active)setError(e.message);});
    return ()=>{active=false;};
  },[path]);
  const options=sources.flatMap(s=>['local','remote'].filter(m=>s[m].length).map(m=>({source:s,live:m==='remote',value:s.id+'/'+m,available:s[m]})));
  const current=options.find(o=>o.value===mode)||options[0];
  if(!current)return error?<p className="notice error">{error}</p>:null;
  const {source,live,available}=current;
  const collection=available.includes(kind)?kind:available[0];
  const enabled=!busy&&(!live||(query.trim()?source.search:source.browse));
  function reset(){setPage(null);setSelected(null);setError('');}
  async function search(cursor){
    if(!enabled)return;
    setBusy(true);reset();
    try{
      setPage(await request(path+'/'+encodeURIComponent(source.id)+'?live='+live,{method:'POST',body:{collection,query,cursor,limit:8}}));
    }catch(e){setError(e.message);}finally{setBusy(false);}
  }
  return <details className="edit-section reference-panel">
    <summary>Find metadata in a source</summary>
    <div className="field-grid">
      <label>Catalog<select value={current.value} disabled={busy} onChange={e=>{setMode(e.target.value);setQuery('');reset();}}>
        {options.map(o=><option key={o.value} value={o.value}>{o.source.name} · {o.live?'Live service':'Local copy'}</option>)}
      </select></label>
      <label>Collection<select value={collection} disabled={busy} onChange={e=>{setKind(e.target.value);reset();}}>
        {available.map(k=><option key={k} value={k}>{collections[k]}</option>)}
      </select></label>
    </div>
    <p className="hint">{live?'Searching contacts the service and may download portraits and covers.':'Search stays on this server.'}</p>
    {(!live||source.search)&&<label>{live?'Search term':'Name, ID or file hash'}
      <input type="search" maxLength={200} disabled={busy} value={query} onChange={e=>{setQuery(e.target.value);reset();}}
        onKeyDown={e=>{if(e.key==='Enter'){e.preventDefault();search();}}}/></label>}
    <Button type="button" icon="search" label={busy?'Searching…':live?'Query service':'Search locally'} disabled={!enabled} onClick={()=>search()}/>
    {error&&<p className="notice error">{error}</p>}
    {page&&!page.items.length&&<p className="empty">No records found.</p>}
    {page&&<ul className="cards">{page.items.map(item=><li key={item.token}>
      {picture(path,item)}
      <div className="card-main"><strong>{item.name}</strong>
        {item.linked?<Badge>Linked</Badge>:item.matches.length>0&&<Badge tone="warn">Possible match</Badge>}
        {item.kind==='videos'&&!item.versions.length&&<Badge>No file version</Badge>}
        <small>{[source.name,item.id,toInput(item.fields.handle),item.fields.externalId1,item.fields.externalId2].filter(Boolean).join(' · ')}</small>
      </div>
      <Button type="button" icon="next" label="Review" onClick={()=>setSelected(item)}/>
    </li>)}</ul>}
    {page?.nextCursor&&<Button type="button" icon="next" label="Next page" onClick={()=>search(page.nextCursor)}/>}
    {selected&&<Review key={selected.token} path={path} item={selected} {...props} done={reset}/>}
  </details>;
}
