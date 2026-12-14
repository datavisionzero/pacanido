import React,{useState} from 'react';
import {Button,formatDate,onSubmit,ask} from './actions.jsx';
import {collections} from './source-cache.jsx';

export function SourceTools({plugin,api,run,reload}){
  const [page,setPage]=useState(null);
  const {capabilities:info,verifiedAt}=plugin.connection;
  const supports=name=>info.capabilities.includes(name);
  const path='metadata-sources/'+encodeURIComponent(plugin.id);
  const browse=(selection,cursor)=>run(async()=>{
    const result=await api(path+'/preview','POST',{...selection,cursor,limit:20});
    setPage({selection,...result});
  },'');
  return <>
    <section className="group">
      <div className="heading"><h2>Connection</h2>
        <Button icon="scan" label="Verify and refresh" onClick={()=>run(async()=>{
          await api(path+'/refresh','POST',{});setPage(null);await reload();
        },'Connection verified and capabilities updated.')}/></div>
      <p>{info.name}{verifiedAt&&' · Last verified '+formatDate(verifiedAt)}</p>
      <p className="hint">Checks access and updates the service capabilities. If verification fails, the previous settings stay in use.</p>
      {supports('batchLookup')&&<p>Up to {info.maxBatchSize} files per request.</p>}
      {plugin.retryAt>Date.now()/1000&&<p className="callout">Lookup paused until {formatDate(plugin.retryAt)}. Completed items are kept.</p>}
      {Object.entries(info.profileRevisions||{}).map(([id,rev])=><p key={id}>Requires {id} revision {rev} or later.</p>)}
    </section>
    {(supports('catalog')||supports('search'))&&<section className="group"><h2>Catalog preview</h2>
      <p className="hint">Reads from the service without adding records to a library. Search terms are sent to the service.</p>
      <form onChange={()=>setPage(null)} onSubmit={onSubmit(form=>browse({collection:form.get('collection'),query:form.get('query')||null}))}>
        <label>Collection<select name="collection">{info.collections.filter(c=>c!=='hashIndex'&&Object.hasOwn(collections,c)).map(c=>
          <option value={c} key={c}>{collections[c]}</option>)}</select></label>
        {supports('search')&&<label>Search<input name="query" type="search" maxLength={200} required={!supports('catalog')}
          placeholder={supports('catalog')?'Leave empty to browse':'Enter a name'}/></label>}
        <Button primary icon="search" disabled={!plugin.enabled} label="Show records"/>
      </form>
      {page&&(page.items.length?<ul className="cards">{page.items.map(item=><li key={item.video?.id??item.id}>
        <div className="card-main"><strong>{item.video?.title??item.name}</strong><small className="path">{item.video?.id??item.id}</small></div></li>)}</ul>:
        <p className="empty">No records found.</p>)}
      {page?.nextCursor&&<Button icon="next" disabled={!plugin.enabled} label="Next page" onClick={()=>browse(page.selection,page.nextCursor)}/>}
    </section>}
  </>;
}

export function MigrateLookup({plugin,api,run}){
  const {endpoint,algorithm}=plugin.migration;
  return <section className="group"><h2>Switch to the built-in API client</h2>
    <p className="path">{endpoint} · {algorithm}</p>
    <p>Checks whether this service supports API v1. A successful switch transfers all library priorities, video ownership and pending handovers.
      The plugin is disabled with its original settings intact. The new connection starts in review mode.</p>
    {plugin.stats.suggested>0?<p className="callout">Review the remaining <a href="#plugins/suggestions">suggestions</a> before switching.</p>:
      <form onSubmit={onSubmit(async form=>{
        if(!await ask({title:'Switch to the built-in API client?',body:'All connected libraries switch to the API service at '+endpoint+'.',confirm:'Switch'}))return;
        run(async()=>{
          const result=await api('metadata-sources/migrate','POST',{endpoint,apiKey:form.get('apiKey')});
          location.hash='#plugins/'+encodeURIComponent(result.id);
        },'Switched to the built-in API client.');
      })}>
        <label>Service API key<input name="apiKey" type="password" maxLength={4000} autoComplete="off"/>
          <small>Leave blank for public access. The old credential is never copied.</small></label>
        <Button primary icon="next" label="Verify and switch…"/>
      </form>}
  </section>;
}
