import {MatchingMode} from './matching-mode.jsx';
import {LibraryCatalog,LocalRecords} from './source-cache.jsx';
import {SourceConnection,CatalogPreview} from './source-tools.jsx';
import React,{useEffect,useState} from 'react';
import {Badge,Button,Drawer,Glyph,Notice,Section,Tabs,formatDate,onSubmit,ask} from './actions.jsx';

/** The tabs of a source's page. The overview has the address of the source itself. */
export const sourceTabs={overview:'Overview',libraries:'Libraries',browse:'Browse',settings:'Settings'};
const statusLabels={running:['ok','Running'],disabled:['neutral','Disabled'],stopped:['warn','Stopped after errors']};
function Status({source}){
  const [tone,label]=statusLabels[source.status]||['neutral',source.status];
  return <Badge tone={tone}>{label}</Badge>;
}
const sourceGuide='https://github.com/datavisionzero/pacanido/blob/main/contracts/metadata-source-v1.md';
function useSources(api,report){
  const [data,setData]=useState(null);
  async function load(){try{setData(await api('metadata-sources'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[]);
  return [data,load];
}

function SourceFields(){
  return (
    <div>
      <label>API endpoint<input type="url" name="endpoint" placeholder="https://metadata.example/api/" required maxLength={2000}/>
        <small>Use HTTPS or a local loopback address without credentials.</small></label>
      <label>API key<input type="password" autoComplete="off" name="apiKey" maxLength={4000}/>
        <small>Leave blank for public services. A key is sent to this endpoint during setup.</small></label>
      <label>Display name<input name="name" maxLength={100} placeholder="Use the service name"/></label>
    </div>
  );
}

function ConnectSource({state,api,run,done}){
  return <>
    <p>Connect a service that supports the <a href={sourceGuide} target="_blank" rel="noreferrer">Metadata Source API v1</a>. The server checks its capabilities before saving.</p>
    <form className="connect-source" onSubmit={onSubmit(form=>run(async()=>{
      await api('metadata-sources','POST',{endpoint:form.get('endpoint'),name:form.get('name'),apiKey:form.get('apiKey'),
        libraries:form.getAll('libraries'),matchMode:form.get('matchMode')});
      await done();
    },'Metadata source connected.'))}>
      <SourceFields/>
      <div>
        {state.libraries.length>0&&<>
          <fieldset className="options"><legend>Libraries</legend>
            {state.libraries.map(l=><label key={l.id}><input type="checkbox" name="libraries" value={l.id}/><span>{l.name}</span></label>)}
          </fieldset>
          <MatchingMode label="Matching for selected libraries"/>
        </>}
        <p className="hint">Every match is imported and can replace metadata from lower-priority sources. A probable match is marked until the service confirms it.</p>
      </div>
      <Button primary icon="add" label="Connect source"/>
    </form>
  </>;
}

function Sources({state,data,api,run,reload,report,busy,notice}){
  const [adding,setAdding]=useState(false);
  async function done(){setAdding(false);await reload();}
  const names=new Map(state.libraries.map(l=>[l.id,l.name]));
  return <Section title="Sources" hint="Connect Metashare or another API service. Choose the sources and their priority on each library's Metadata tab."
    actions={<Button primary icon="add" label="Add source" onClick={()=>{report('');setAdding(true);}}/>}>
    <ul className="cards source-list">{data.sources.map(p=>{
      const used=p.libraries.map(id=>names.get(id)).filter(Boolean);
      return <li key={p.id}>
        <div className="card-main"><strong>{p.name}</strong><Badge>{p.builtin?'Built in':'API source'}</Badge><Status source={p}/>
          <small className="path">{p.connection?.endpoint||'Creates a playable placeholder for each file without a match.'}</small>
          <small>{used.length?'Used by '+used.join(', '):'Not used by a library'}{!p.matches&&' · Reference only'}{p.stats.outranked>0&&' · '+p.stats.outranked+' outranked'}{p.stats.failed>0&&' · '+p.stats.failed+' failed'}</small>
        </div>
        <Button icon="settings" label="Manage" href={'#sources/'+encodeURIComponent(p.id)}/>
      </li>;
    })}</ul>
    {adding&&<Drawer wide title="Add an API source" busy={busy} notice={notice} close={()=>setAdding(false)}>
      <ConnectSource state={state} api={api} run={run} done={done}/>
    </Drawer>}
  </Section>;
}

function availableTabs(source){
  const capabilities=source.connection?.capabilities.capabilities||[];
  return {
    overview:true,
    libraries:true,
    browse:source.hasCache||capabilities.some(name=>['catalog','search','sync'].includes(name)),
    settings:!!source.connection
  };
}

function Overview({source,state,api,run,reload,change}){
  const path='metadata-sources/'+encodeURIComponent(source.id);
  const names=new Map(state.libraries.map(l=>[l.id,l.name]));
  const used=source.libraries.map(id=>names.get(id)).filter(Boolean);
  return <>
    {source.disabledReason&&<p className="notice error">{source.disabledReason}</p>}
    <Section title="Operation" hint={used.length?'Used by '+used.join(', ')+'.':'Not used by a library yet. Enable it under Libraries.'}
      actions={source.builtin?<Badge>Built in</Badge>:source.enabled?<Button icon="power" label="Disable" onClick={()=>change({enabled:false},'Source disabled.')}/>:
        <Button primary icon="power" label="Enable" onClick={()=>change({enabled:true},'Source enabled.')}/>}>
      {source.matches?<>
        <dl className="stats source-stats">
          <div><dt>Imported</dt><dd>{source.stats.applied.toLocaleString()}</dd></div>
          <div><dt>Without match</dt><dd>{source.stats.none.toLocaleString()}</dd></div>
          <div><dt>Outranked</dt><dd>{source.stats.outranked.toLocaleString()}</dd></div>
          <div><dt>Failed</dt><dd>{source.stats.failed.toLocaleString()}</dd></div>
        </dl>
        {source.stats.outranked>0&&<p className="hint">An outranked match is one for a video that a source of the same or a higher priority holds. It is tried again when the order of a library changes.</p>}
        <div className="actions"><Button icon="scan" label="Check unmatched files again" onClick={()=>run(async()=>{await api(path+'/recheck','POST');await reload();},'Unmatched files are checked again.')}/></div>
      </>:<p>This source provides reference records only. No file hashes are sent.</p>}
    </Section>
    {source.connection&&<SourceConnection source={source} api={api} run={run} reload={reload}/>}
    {source.recentErrors.length>0&&<Section title="Recent errors">
      <ul className="cards">{source.recentErrors.map(e=><li key={e.file}><div className="card-main"><strong className="path">{e.fileName}</strong><small>{e.error}</small><small>{formatDate(e.at)}</small></div></li>)}</ul>
    </Section>}
    {source.connection&&<Section title="Service details">
      <dl className="facts">
        <div><dt>Source ID</dt><dd className="path">{source.id}</dd></div>
        <div><dt>API version</dt><dd>{source.connection.capabilities.apiVersion}</dd></div>
        <div><dt>Profiles</dt><dd>{source.connection.capabilities.profiles.includes('*')?'All profiles':source.connection.capabilities.profiles.join(', ')}</dd></div>
      </dl>
    </Section>}
  </>;
}

function Libraries({source,state,api,run,reload}){
  const path='metadata-sources/'+encodeURIComponent(source.id);
  const offers=name=>!!source.connection?.capabilities.capabilities.includes(name);
  const cache=!!source.connection&&(offers('sync')||source.hasCache);
  if(!state.libraries.length)return <p className="empty">No libraries yet. <a href="#libraries/new">Add a library</a> first.</p>;
  return <>
    <p className="hint">This source runs in the libraries where it is enabled. Change its priority on each library's Metadata tab.</p>
    {state.libraries.map(l=>{
      const enabled=source.libraries.includes(l.id);
      return <Section key={l.id} title={l.name} className="source-library"
        actions={<Button icon="settings" label="Library sources" href={'#libraries/'+l.id+'/metadata'}/>}>
        {source.connection?<MatchingMode label="Matching" available={source.matchingModes} value={source.libraryModes[l.id]||''} disable onChange={async mode=>{
          if(!mode&&!await ask({title:'Disable this source for '+l.name+'?',body:'Its local reference catalog for this library is cleared.',confirm:'Disable',danger:true}))return;
          run(async()=>{await api(path+'/libraries/'+l.id,'PUT',{enabled:!!mode,matchMode:mode||null});await reload();},'Library saved.');
        }}/>:<label><input type="checkbox" checked disabled/>
          <span>Enabled in {l.name}<small>Folder and file names is part of every library.</small></span></label>}
        {cache&&enabled&&<LibraryCatalog source={source} library={l} api={api} run={run}/>}
      </Section>;
    })}
  </>;
}

function Browse({source,state,api,run}){
  const offers=name=>source.connection.capabilities.capabilities.includes(name);
  return <>
    {(offers('catalog')||offers('search'))&&<CatalogPreview source={source} api={api} run={run}/>}
    {(offers('sync')||source.hasCache)&&<LocalRecords source={source} libraries={state.libraries} api={api}/>}
  </>;
}

function Settings({source,api,run,reload}){
  const path='metadata-sources/'+encodeURIComponent(source.id);
  const recheck=source.matchingModes.includes('remote');
  const bearer=source.connection.capabilities.authentication==='bearer';
  return <>
    {(bearer||recheck)&&<Section title="Settings">
      <form key={source.recheckDays} onSubmit={onSubmit((form,element)=>{
        const apiKey=form.get('apiKey');
        run(async()=>{
          if(apiKey)await api(path+'/refresh','POST',{apiKey});
          if(recheck)await api(path,'PATCH',{recheckDays:Number(form.get('recheckDays'))});
          if(apiKey)element.elements.apiKey.value='';
          await reload();
        },apiKey?'New API key verified and saved.':'Settings saved.');
      })}>
        {bearer&&<label>API key<input type="password" autoComplete="off" name="apiKey" maxLength={4000}/>
          <small>Leave blank to keep the current key. A new key is verified before it is saved.</small></label>}
        {recheck&&<label>Check files without a match again
          <select name="recheckDays" defaultValue={source.recheckDays}><option value="0">Never</option><option value="7">Every week</option><option value="30">Every month</option></select>
          <small>For libraries that use Remote lookup. The source may learn a file’s hash after the file was checked. A local hash index and an offline copy notice that with each synchronization.</small></label>}
        <Button primary icon="save" label="Save settings"/>
      </form>
    </Section>}
    {source.connection&&<Section danger title="Remove source" hint="Removing this connection erases its key and local reference catalogs. Imported videos keep their metadata and lose their owner.">
      <div><Button danger icon="trash" label="Remove source…" onClick={async()=>{
        if(await ask({title:'Remove '+source.name+'?',body:'Erases its key and local reference catalogs. Imported videos keep their metadata and lose their owner.',confirm:'Remove source',danger:true}))run(async()=>{await api(path,'DELETE');location.hash='#sources';},'Source removed.');
      }}/></div></Section>}
  </>;
}

function Detail({id,tab,state,api,run,data,reload,report,busy,notice}){
  const source=data.sources.find(p=>p.id===id);
  const base='#sources/'+encodeURIComponent(id);
  const tabs=source?availableTabs(source):{overview:true};
  useEffect(()=>{if(source&&!tabs[tab])location.replace(base);},[source&&tabs[tab]]);
  if(!source)return <div className="empty-page"><h1>Source not found</h1><p><a href="#sources">Back to metadata sources</a></p></div>;
  const current=tabs[tab]?tab:'overview';
  const path='metadata-sources/'+encodeURIComponent(id);
  const change=(body,message)=>run(async()=>{await api(path,'PATCH',body);await reload();},message);
  const props={source,data,state,api,run,reload,report,busy,notice,change};
  const items=Object.entries(sourceTabs).filter(([key])=>tabs[key]).map(([key,label])=>[key==='overview'?base:base+'/'+key,label,key]);
  return <>
    <header className="page-heading"><a className="back" href="#sources"><Glyph icon="back"/>Metadata sources</a>
      <div className="heading"><h1>{source.name}</h1><Status source={source}/></div></header>
    {items.length>1&&<Tabs label={source.name+' sections'} current={current} items={items}/>}
    <Notice notice={notice}/>
    <div className="stack">{current==='libraries'?<Libraries {...props}/>:current==='browse'?<Browse {...props}/>:
      current==='settings'?<Settings {...props}/>:<Overview {...props}/>}</div>
  </>;
}

export function MetadataSources({id,sourceTab,state,api,run,report,busy,notice}){
  const [data,reload]=useSources(api,report);
  const props={state,api,run,report,data,reload,busy,notice};
  if(id)return data?<Detail id={id} tab={sourceTab} {...props}/>:<p>Loading source …</p>;
  return <>
    <header className="page-heading"><h1>Metadata sources</h1></header>
    <Notice notice={notice}/>
    <div className="stack">{data?<Sources {...props}/>:<p>Loading metadata sources …</p>}</div>
  </>;
}
