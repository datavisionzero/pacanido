import React,{useEffect,useRef,useState} from 'react';
import {Action,Badge,Button,Glyph} from './actions.jsx';
import {LibraryFiles} from './files.jsx';
import {request,catalogHash,rememberList,saveScroll,takeScroll,kinds,count,plural,duration,resolution,size,directory} from './catalog-model.jsx';
import {Thumb} from './catalog-controls.jsx';
import {VideoView,FileView} from './catalog-video.jsx';
import {VideoEditor} from './catalog-editor.jsx';
import {RecordView,RecordEditor} from './catalog-records.jsx';

const filters=[['all','Everything','total'],['videos','Videos','videos'],['unassigned','Without video','unassigned'],['unavailable','Not playable','unavailable'],['locked','Locked','locked'],['unowned','No owner','unowned']];
const pageSize=50;

/**
 * The Catalog tab: the list of videos and files without a video, the technical file list, the shared records, and
 * the read and edit pages of each. Reading and editing are separate pages; editing starts from the read page.
 */
export function Catalog({lib,api,path,query,report,onChanged}){
  const [first,second,third]=path;
  if(first==='video'&&second)return third==='edit'?<VideoEditor key={'edit-'+second} lib={lib} id={second}/>:<VideoView key={second} lib={lib} id={second}/>;
  if(first==='video')return null;
  if(first==='file'&&second)return third==='new'?<VideoEditor key={'new-'+second} lib={lib} fileId={second}/>:<FileView key={second} lib={lib} id={second}/>;
  if(kinds[first]&&second)return second==='new'?<RecordEditor key="new" lib={lib} kind={first}/>:
    third==='edit'?<RecordEditor key={second} lib={lib} kind={first} id={second}/>:<RecordView key={second} lib={lib} kind={first} id={second}/>;
  return <section className="catalog" aria-label="Catalog">
    <CatalogNav lib={lib.id} current={first||''}/>
    {first==='files'?<LibraryFiles key={lib.id} lib={lib} api={api} onChanged={onChanged} report={report}/>:
      kinds[first]?<RecordList key={first+query} lib={lib.id} kind={first} query={query}/>:<EntryList key={query} lib={lib.id} query={query}/>}
  </section>;
}

function CatalogNav({lib,current}){
  const items=[['','Videos & files'],['files','All files'],...Object.entries(kinds).map(([kind,k])=>[kind,k.plural])];
  return <nav className="catalog-nav" aria-label="Catalog views">{items.map(([view,name])=>
    <a key={view} href={catalogHash(lib,...(view?[view]:[]))} aria-current={current===view?'page':undefined}>{name}</a>)}</nav>;
}

/** Search, filters and page of a list, kept in the address so that returning to the list restores them. */
function useListState(lib,view,query,defaults){
  const [state,setState]=useState(()=>{
    const params=new URLSearchParams(query);
    return Object.fromEntries(Object.entries(defaults).map(([key,value])=>[key,params.get(key)??value]));
  });
  const [search,setSearch]=useState(state.q);
  useEffect(()=>{if(search.trim()===state.q)return;const timer=setTimeout(()=>setState(s=>({...s,q:search.trim(),offset:'0'})),250);return ()=>clearTimeout(timer);},[search,state.q]);
  const params=new URLSearchParams(Object.entries(state).filter(([key,value])=>value!==defaults[key]));
  const text=params.toString(),hash=catalogHash(lib,...(view?[view]:[]))+(text?'?'+text:'');
  useEffect(()=>{
    if(location.hash!==hash)history.replaceState(history.state,'',hash);
    rememberList(lib,view,hash);
  },[hash]);
  const set=changes=>setState(s=>({...s,offset:'0',...changes}));
  return {state,set,search,setSearch,hash};
}

/** Loads a list and restores the scroll position the reader left it at. */
function useList(load,deps,hash){
  const [data,setData]=useState(null),[loading,setLoading]=useState(true),[error,setError]=useState(''),[revision,setRevision]=useState(0);
  const restore=useRef(takeScroll(hash));
  useEffect(()=>{
    let live=true;setLoading(true);setError('');
    load().then(result=>{if(!live)return;setData(result);
      if(restore.current!=null){const y=restore.current;restore.current=null;requestAnimationFrame(()=>window.scrollTo(0,y));}})
      .catch(e=>{if(live)setError(e.message);}).finally(()=>{if(live)setLoading(false);});
    return ()=>{live=false;};
  },[...deps,revision]);
  return {data,loading,error,reload:()=>setRevision(r=>r+1)};
}

function Pagination({total,offset,loading,onPage,noun}){
  const start=Number(offset);
  return <nav className="file-pagination" aria-label={noun+' pages'}><span>{total?count(start+1)+'–'+count(Math.min(start+pageSize,total))+' of '+count(total):'Nothing to show'}</span><div className="actions">
    <Button type="button" icon="back" label="Previous" disabled={loading||start===0} onClick={()=>{onPage(Math.max(0,start-pageSize));window.scrollTo(0,0);}}/>
    <Button type="button" icon="next" label="Next" disabled={loading||start+pageSize>=total} onClick={()=>{onPage(start+pageSize);window.scrollTo(0,0);}}/>
  </div></nav>;
}

function EntryList({lib,query}){
  const {state,set,search,setSearch,hash}=useListState(lib,'',query,{q:'',filter:'all',folder:'',owner:'',record:'',sort:'title',offset:'0'});
  const {data,loading,error,reload}=useList(()=>request('libraries/'+lib+'/catalog?'+new URLSearchParams({...state,limit:String(pageSize)})),[lib,JSON.stringify(state)],hash);
  const summary=data?.summary;
  const filtered=state.q||state.folder||state.owner||state.record||state.filter!=='all';
  return <>
    <div className="catalog-filters" role="group" aria-label="Show">{filters.map(([value,name,key])=>
      <button key={value} type="button" className="filter-pill" aria-pressed={state.filter===value} onClick={()=>set({filter:value})}>
        <span>{name}</span><strong>{summary?count(summary[key]):'—'}</strong></button>)}</div>
    <div className="file-toolbar catalog-toolbar">
      <label className="file-search">Search<div><Glyph icon="search"/><input type="search" placeholder="Title, file name, path or hash" value={search} onChange={e=>setSearch(e.target.value)}/></div></label>
      <label>Media folder<select value={state.folder} onChange={e=>set({folder:e.target.value})}><option value="">All media folders</option>
        {data?.folders.map(f=><option key={f.id} value={f.id}>{f.path}</option>)}</select></label>
      <label>Owner<select value={state.owner} onChange={e=>set({owner:e.target.value})}><option value="">Any owner</option><option value="none">No owner</option>
        {data?.owners.map(o=><option key={o.id} value={o.id}>{o.owner.name}{o.owner.kind==='key'?' (API key)':''}</option>)}</select></label>
      <label>Sort<select value={state.sort} onChange={e=>set({sort:e.target.value})}><option value="title">Title A–Z</option><option value="recent">Recently added</option></select></label>
      <Action type="button" icon="scan" label="Refresh" disabled={loading} onClick={reload}/>
    </div>
    {data?.record&&<p className="filter-chip"><span>{kinds[data.record.kind]?.singular||'Record'}: <strong>{data.record.name}</strong></span>
      <a href={catalogHash(lib,data.record.kind,data.record.id)}>Open</a><Action type="button" icon="close" label="Remove this filter" onClick={()=>set({record:''})}/></p>}
    <div className="file-results-heading"><p role="status">{loading&&!data?'Loading catalog …':error?'The catalog could not be loaded.':plural(data?.total,'entry','entries')+(state.q?' matching “'+state.q+'”':'')}</p>
      {data?.profile&&<span>Profile: {data.profile.name}</span>}</div>
    {error?<div className="callout"><p role="alert">{error}</p><Button type="button" icon="scan" label="Try again" onClick={reload}/></div>:
      data&&data.items.length===0?<div className="file-empty"><Glyph icon="video"/><h3>{summary?.total?'Nothing matches these filters':'No videos or files yet'}</h3>
        <p>{summary?.total?'Try a different search, filter or media folder.':'Scan a media folder. Its files appear here right away, before any plugin creates videos for them.'}</p>
        {filtered&&summary?.total>0&&<Button type="button" label="Clear filters" onClick={()=>{setSearch('');set({q:'',filter:'all',folder:'',owner:'',record:''});}}/>}</div>:
      <ul className="entry-list" aria-busy={loading}>{data?.items.map(entry=>entry.kind==='video'?<VideoEntry key={entry.id} lib={lib} entry={entry}/>:<FileEntry key={entry.id} lib={lib} entry={entry}/>)}</ul>}
    {data&&data.total>0&&<Pagination total={data.total} offset={state.offset} loading={loading} noun="Catalog" onPage={offset=>set({offset:String(offset)})}/>}
  </>;
}

function VideoEntry({lib,entry}){
  const [open,setOpen]=useState(false);
  const heights=[...new Set(entry.versions.map(v=>v.height).filter(Boolean))].sort((a,b)=>b-a);
  const facts=[duration(entry.durationMs),heights.length?heights.map(resolution).join(' · '):null].filter(Boolean);
  return <li className="entry">
    <a className="entry-main" href={catalogHash(lib,'video',entry.id)} onClick={saveScroll}>
      <Thumb lib={lib} image={entry.coverId}/>
      <span className="entry-text"><strong>{entry.title}</strong><small>{[plural(entry.versions.length,'version','versions'),...facts].join(' · ')}</small></span>
    </a>
    <div className="entry-side">
      <span className="entry-owner">{entry.owner?entry.owner.name:<span className="hint">No owner</span>}</span>
      <span className="entry-badges">{entry.locked&&<Badge tone="accent">Locked</Badge>}{entry.availableVersions===0&&<Badge tone="warn">Not playable</Badge>}</span>
      {entry.versions.length>0&&<button type="button" className="entry-toggle quiet" aria-expanded={open} onClick={()=>setOpen(!open)}>
        <Glyph icon={open?'up':'down'}/><span className="visually-hidden">{open?'Hide':'Show'} versions of {entry.title}</span></button>}
    </div>
    {open&&<ul className="entry-versions">{entry.versions.map(v=><li key={v.id}>
      <a href={catalogHash(lib,'file',v.id)} onClick={saveScroll}><Glyph icon="file"/><span><strong>{v.versionLabel||'Unlabelled version'}</strong><small>{v.relativePath}</small></span></a>
      <span>{[resolution(v.height),duration(v.durationMs)].filter(Boolean).join(' · ')}</span>
      {v.missing?<Badge tone="warn">Missing</Badge>:!v.available?<Badge>Folder unavailable</Badge>:null}
    </li>)}</ul>}
  </li>;
}

function FileEntry({lib,entry}){
  const facts=[duration(entry.durationMs),resolution(entry.height),size(entry.sizeBytes)].filter(Boolean);
  return <li className="entry file-entry">
    <a className="entry-main" href={catalogHash(lib,'file',entry.id)} onClick={saveScroll}>
      <span className="thumb file"><Glyph icon="file"/></span>
      <span className="entry-text"><strong>{entry.title}</strong><small>{[directory(entry.relativePath)||entry.folderPath,...facts].join(' · ')}</small></span>
    </a>
    <div className="entry-side">
      <span className="entry-owner hint">No video</span>
      <span className="entry-badges">{entry.suggestions>0&&<Badge tone="accent">{plural(entry.suggestions,'suggestion','suggestions')}</Badge>}
        {entry.missing?<Badge tone="warn">Missing</Badge>:!entry.available?<Badge>Folder unavailable</Badge>:entry.analysisStatus==='error'?<Badge tone="warn">Analysis failed</Badge>:null}</span>
    </div>
  </li>;
}

function RecordList({lib,kind,query}){
  const {state,set,search,setSearch,hash}=useListState(lib,kind,query,{q:'',offset:'0'});
  const {data,loading,error,reload}=useList(()=>request('libraries/'+lib+'/records/'+kind+'?'+new URLSearchParams({...state,limit:String(pageSize)})),[lib,kind,JSON.stringify(state)],hash);
  const k=kinds[kind];
  const detail=record=>kind==='categories'?record.relatedName&&'in '+record.relatedName:kind==='studios'?record.relatedName&&'Owner: '+record.relatedName:record.handle&&'@'+record.handle;
  return <>
    <div className="heading record-heading"><div><h2>{k.plural}</h2><p className="hint">{{people:'People credited in videos, shared across the library.',studios:'Studios and channels that produced videos.',
      categories:'Main categories and their subcategories.',genres:'Genres that classify videos.',tags:'Labels that group videos across categories.',sources:'Where videos come from, such as a platform or a camera.'}[kind]}</p></div>
      <Button icon="add" label={'New '+k.singular} href={catalogHash(lib,kind,'new')}/></div>
    <div className="file-toolbar record-toolbar">
      <label className="file-search">Search {k.plural.toLowerCase()}<div><Glyph icon="search"/><input type="search" placeholder={kind==='people'||kind==='studios'?'Name or handle':'Name'} value={search} onChange={e=>setSearch(e.target.value)}/></div></label>
      <Action type="button" icon="scan" label="Refresh" disabled={loading} onClick={reload}/>
    </div>
    <div className="file-results-heading"><p role="status">{loading&&!data?'Loading …':error?'The list could not be loaded.':plural(data?.total,k.singular,kind==='people'?'people':k.plural.toLowerCase())+(state.q?' matching “'+state.q+'”':'')}</p></div>
    {error?<div className="callout"><p role="alert">{error}</p><Button type="button" icon="scan" label="Try again" onClick={reload}/></div>:
      data&&data.items.length===0?<div className="file-empty"><Glyph icon={k.icon}/><h3>{state.q?'No match':'No '+k.plural.toLowerCase()+' yet'}</h3>
        <p>{state.q?'Try a different search.':'Plugins add them with their metadata. You can also add one yourself.'}</p></div>:
      <ul className="record-list" aria-busy={loading}>{data?.items.map(record=><li key={record.id}>
        <a href={catalogHash(lib,kind,record.id)} onClick={saveScroll}>
          {kind==='people'?<Thumb lib={lib} image={record.portraitId} icon="person"/>:<span className="thumb small"><Glyph icon={k.icon}/></span>}
          <span className="entry-text"><strong>{record.name}</strong>{detail(record)&&<small>{detail(record)}</small>}</span>
          <span className="record-count">{plural(record.videoCount,'video','videos')}</span>
        </a></li>)}</ul>}
    {data&&data.total>0&&<Pagination total={data.total} offset={state.offset} loading={loading} noun={k.plural} onPage={offset=>set({offset:String(offset)})}/>}
  </>;
}
