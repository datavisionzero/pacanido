import React,{useState} from 'react';
import {Badge,Button,Section,formatDate,onSubmit} from './actions.jsx';
import {collections} from './source-cache.jsx';

/** The connection check of an API source: endpoint, authentication, last verification and lookup pauses. */
export function SourceConnection({source,api,run,reload}){
  const {capabilities:info,verifiedAt,endpoint}=source.connection;
  const path='metadata-sources/'+encodeURIComponent(source.id);
  const hashes=(info.hashAlgorithms||[]).filter(h=>['oshash','sha256'].includes(h));
  return <Section title="Connection" hint="Checks access and updates the service capabilities. If verification fails, the previous settings stay in use."
    actions={<Button icon="scan" label="Verify and refresh" onClick={()=>run(async()=>{
      await api(path+'/refresh','POST',{});await reload();
    },'Connection verified and capabilities updated.')}/>}>
    {source.retryAt>Date.now()/1000&&<p className="callout">Lookup paused until {formatDate(source.retryAt)}. Completed items are kept.</p>}
    <dl className="facts">
      <div><dt>Service</dt><dd>{info.name}</dd></div>
      <div><dt>Last verified</dt><dd>{verifiedAt?formatDate(verifiedAt):'–'}</dd></div>
      <div><dt>API endpoint</dt><dd className="path">{endpoint}</dd></div>
      <div><dt>Authentication</dt><dd>{info.authentication==='bearer'?'Bearer key':'Public'}</dd></div>
      {hashes.length>0&&<div><dt>Lookup hashes</dt><dd>{hashes.join(', ')}{info.capabilities.includes('batchLookup')&&' · up to '+info.maxBatchSize+' files per request'}</dd></div>}
    </dl>
    {Object.entries(info.profileRevisions||{}).map(([id,rev])=><p key={id}>Requires {id} revision {rev} or later.</p>)}
  </Section>;
}

/** Records read live from the service, without adding them to a library. */
export function CatalogPreview({source,api,run}){
  const [page,setPage]=useState(null);
  const info=source.connection.capabilities;
  const supports=name=>info.capabilities.includes(name);
  const path='metadata-sources/'+encodeURIComponent(source.id);
  const browse=(selection,cursor)=>run(async()=>{
    const result=await api(path+'/preview','POST',{...selection,cursor,limit:20});
    setPage({selection,...result});
  },'');
  return <Section title="Service catalog" hint={'Reads from '+info.name+' without adding records to a library. Your search term is sent to the service.'}>
    {!source.enabled&&<p className="hint">Enable the source to read its catalog.</p>}
    <form onChange={()=>setPage(null)} onSubmit={onSubmit(form=>browse({collection:form.get('collection'),query:form.get('query')||null}))}>
      <label>Collection<select name="collection">{info.collections.filter(c=>c!=='hashIndex'&&Object.hasOwn(collections,c)).map(c=>
        <option value={c} key={c}>{collections[c]}</option>)}</select></label>
      {supports('search')&&<label>Search the service<input name="query" type="search" maxLength={200} required={!supports('catalog')}
        placeholder={supports('catalog')?'Leave empty to browse':'Enter a name'}/></label>}
      <Button primary icon="search" disabled={!source.enabled} label="Show records"/>
    </form>
    {page&&(page.items.length?<ul className="cards">{page.items.map(item=><li key={item.video?.id??item.id}>
      <div className="card-main"><strong>{item.video?.title??item.name}</strong>{item.video&&!item.versions?.length&&<Badge>No file version</Badge>}
        <small className="path">{item.video?.id??item.id}</small></div></li>)}</ul>:
      <p className="empty">No records found.</p>)}
    {page?.nextCursor&&<Button icon="next" disabled={!source.enabled} label="Next page" onClick={()=>browse(page.selection,page.nextCursor)}/>}
  </Section>;
}
