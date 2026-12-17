import React,{useEffect,useRef,useState} from 'react';
import {Action,Badge,Button,Glyph} from './actions.jsx';
import {LibraryFiles} from './files.jsx';
import {request,takeFlash,catalogHash,rememberList,saveScroll,takeScroll,kinds,count,plural,duration,resolution,size,directory} from './catalog-model.jsx';
import {Thumb} from './catalog-controls.jsx';
import {VideoView,FileView} from './catalog-video.jsx';
import {VideoEditor} from './catalog-editor.jsx';
import {RecordView,RecordEditor} from './catalog-records.jsx';
import {BulkVideoEditor,RecordMerge,RecordDelete} from './catalog-bulk.jsx';

const videoFilters=[['videos','All videos','videos'],['locked','Locked','locked'],['unowned','No owner','unowned'],['unplayable','Not playable','unplayable']];
const missingOptions=[['','Anything'],['studios','No studio'],['people','No people'],['tags','No tags'],['genres','No genre'],['categories','No category'],['source','No source']];
const pageSize=50;

/**
 * The Catalog page of a library: lists of videos, files without a video, every file and the shared records, and
 * the read and edit pages of each. Reading and editing are separate pages; editing starts from the read page.
 */
export function Catalog({lib,api,path,query,report,onChanged}){
  const [first,second,third]=path;
  if(first==='video'&&second)return third==='edit'?<VideoEditor key={'edit-'+second} lib={lib} id={second}/>:<VideoView key={second} lib={lib} id={second}/>;
  if(first==='video')return null;
  if(first==='file'&&second)return third==='new'?<VideoEditor key={'new-'+second} lib={lib} fileId={second}/>:<FileView key={second} lib={lib} id={second}/>;
  if(kinds[first]&&second)return second==='new'?<RecordEditor key="new" lib={lib} kind={first}/>:
    third==='edit'?<RecordEditor key={second} lib={lib} kind={first} id={second}/>:<RecordView key={second} lib={lib} kind={first} id={second}/>;
  const view=first||'';
  return <section className="catalog" aria-label="Catalog">
    {view==='files'?<LibraryFiles key={lib.id} lib={lib} api={api} onChanged={onChanged} report={report}/>:
      view==='unassigned'?<FileInbox key={lib.id+query} lib={lib.id} query={query}/>:
      view==='suggestions'?<SuggestionList key={lib.id} lib={lib.id}/>:
      kinds[view]?<RecordList key={lib.id+view+query} lib={lib.id} kind={view} query={query}/>:
      <VideoList key={lib.id+query} lib={lib.id} query={query}/>}
  </section>;
}

const navGroups=[
  ['Media',[['','Videos','video'],['unassigned','Without video','file'],['suggestions','Suggestions','hand'],['files','All files','folder']]],
  ['Metadata',Object.entries(kinds).map(([kind,k])=>[kind,k.plural,k.icon])]
];
/** Sent after a suggestion was accepted or dismissed, so that open counts update. */
export const suggestionsChanged='pacanido:suggestions';
export function CatalogNav({lib,path,onMain}){
  const [view='',id]=path;
  const current=view==='video'?'':view==='file'?'unassigned':view;
  const [open,setOpen]=useState(0);
  useEffect(()=>{
    let live=true;
    const load=()=>request('plugins/suggestions').then(items=>{if(live)setOpen(items.filter(s=>s.library===lib).length);}).catch(()=>{});
    load();
    window.addEventListener(suggestionsChanged,load);
    return ()=>{live=false;window.removeEventListener(suggestionsChanged,load);};
  },[lib]);
  return <nav className="catalog-nav" aria-label="Catalog lists">
    <button type="button" className="quiet" onClick={onMain}><Glyph icon="back"/>Main menu</button>
    {navGroups.map(([group,items])=><div key={group}>
      <h2>{group}</h2>
      <ul>{items.map(([view,name,icon])=><li key={view}><a href={catalogHash(lib,...(view?[view]:[]))} aria-current={current===view?(id?'location':'page'):undefined}
        aria-describedby={view==='suggestions'&&open>0?'catalog-open-suggestions':undefined}>
        <Glyph icon={icon}/>{name}{view==='suggestions'&&open>0&&<><span className="suggestion-count" aria-hidden="true">{open}</span>
          <span id="catalog-open-suggestions" hidden>{plural(open,'open suggestion','open suggestions')}</span></>}</a></li>)}</ul>
    </div>)}
  </nav>;
}

/** Matches from metadata sources in this library that wait for a decision. */
function SuggestionList({lib}){
  const [all,setAll]=useState(null),[error,setError]=useState(''),[message,setMessage]=useState(null),[working,setWorking]=useState(false);
  const items=all?.filter(s=>s.library===lib);
  // Libraries with open suggestions, offered when this one has none.
  const elsewhere=[...new Map((all||[]).filter(s=>s.library!==lib).map(s=>[s.library,s.libraryName])).entries()];
  async function load(){
    try{setAll(await request('plugins/suggestions'));setError('');}
    catch(e){setError(e.message);}
  }
  useEffect(()=>{load();},[lib]);
  async function decide(s,accept){
    setWorking(true);setMessage(null);
    try{
      await request('plugins/suggestions/'+encodeURIComponent(s.plugin)+'/'+s.file,{method:'POST',body:{accept,matchGeneration:s.matchGeneration}});
      setMessage({text:accept?'Match imported.':'Suggestion dismissed.'});
      await load();
      window.dispatchEvent(new Event(suggestionsChanged));
    }catch(e){setMessage({text:e.message,tone:'error'});}
    finally{setWorking(false);}
  }
  return <>
    <div className="heading record-heading"><div><h2>Suggestions</h2><p className="hint">Matches from metadata sources that wait for your decision. Accepting one imports its metadata.</p></div>
      <Action type="button" icon="scan" label="Refresh" disabled={working} onClick={()=>{setMessage(null);load();}}/></div>
    <Message message={message}/>
    {error?<ListError error={error} reload={load}/>:!items?<p role="status">Loading suggestions …</p>:
      !items.length?<div className="file-empty"><Glyph icon="hand"/><h3>No suggestions</h3>
        <p>Matches that need a decision appear here, for example when a metadata source does not import exact matches automatically or finds only a probable match.</p>
        {elsewhere.length>0&&<p>Open suggestions in {elsewhere.map(([id,name],i)=><React.Fragment key={id}>{i>0&&', '}<a href={catalogHash(id,'suggestions')}>{name}</a></React.Fragment>)}.</p>}</div>:
      <ul className="cards catalog-suggestions" aria-busy={working}>{items.map(s=><li key={s.plugin+s.file}>
        <div className="card-main"><strong>{s.title||'Untitled'}</strong>{s.confidence==='exact'?<Badge tone="ok">Exact</Badge>:<Badge tone="accent">Probable</Badge>}
          <small className="path">{s.fileName}</small>
          {s.description&&<small>{s.description}</small>}
          {(s.people.length>0||s.studios.length>0)&&<small>{[...s.studios,...s.people].join(' · ')}</small>}
          <small>{s.pluginName}{s.note&&' · '+s.note}</small>
          {s.video&&<small>Replaces the video “{s.videoTitle}” and takes it over with all its versions</small>}
          {s.error&&<small className="notice error">{s.error}</small>}</div>
        <div className="actions"><Button type="button" primary icon="save" label="Accept" disabled={working} onClick={()=>decide(s,true)}/>
          <Button type="button" icon="close" label="Dismiss" disabled={working} onClick={()=>decide(s,false)}/></div>
      </li>)}</ul>}
  </>;
}

/** Search, filters and page of a list, kept in the address so that returning to the list restores them. */
function useListState(lib,view,query,defaults,allowed={}){
  // Values a list does not offer, such as filters of older addresses, fall back to the default.
  const parse=text=>{
    const params=new URLSearchParams(text);
    return Object.fromEntries(Object.entries(defaults).map(([key,value])=>{const given=params.get(key)??value;return [key,allowed[key]&&!allowed[key].includes(given)?value:given];}));
  };
  const [state,setState]=useState(()=>parse(query));
  const [search,setSearch]=useState(state.q);
  useEffect(()=>{if(search.trim()===state.q)return;const timer=setTimeout(()=>setState(s=>({...s,q:search.trim(),offset:'0'})),250);return ()=>clearTimeout(timer);},[search,state.q]);
  const base=catalogHash(lib,...(view?[view]:[]));
  const params=new URLSearchParams(Object.entries(state).filter(([key,value])=>value!==defaults[key]));
  const text=params.toString(),hash=base+(text?'?'+text:'');
  useEffect(()=>{
    if(location.hash!==hash)history.replaceState(history.state,'',hash);
    rememberList(lib,view,hash);
  },[hash]);
  // Filter changes replace the address without a hashchange, so the console's route keeps the address the list was
  // opened with. Following a link to this list, such as its entry in the catalog nav, then changes nothing there:
  // take the search, filters and page from the new address here.
  useEffect(()=>{
    const sync=()=>{
      const [path,text='']=location.hash.split('?');
      if(path!==base)return;
      const next=parse(text);
      setState(s=>JSON.stringify(s)===JSON.stringify(next)?s:next);setSearch(next.q);
    };
    window.addEventListener('hashchange',sync);
    return ()=>window.removeEventListener('hashchange',sync);
  },[base]);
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

/**
 * Moves to the last page that still has rows when a page comes back empty, such as after a bulk change or delete
 * removed every row of the last page.
 */
function useOffsetClamp(data,state,set){
  useEffect(()=>{
    if(data&&!data.items.length&&data.total>0&&Number(state.offset)>0)set({offset:String(Math.floor((data.total-1)/pageSize)*pageSize)});
  },[data]);
}

/** A message the previous page left for this list, such as after deleting a record. */
const flashed=()=>{const text=takeFlash();return text?{text}:null;};

/** Selected rows of a list, kept across pages and filters until cleared. Values are the rows, or true when only the ID is known. */
function useSelection(){
  const [selected,setSelected]=useState(()=>new Map());
  const toggle=(id,row)=>setSelected(s=>{const next=new Map(s);if(next.has(id))next.delete(id);else next.set(id,row??true);return next;});
  const setMany=(rows,on)=>setSelected(s=>{const next=new Map(s);for(const [id,row] of rows){if(on)next.set(id,next.get(id)===true||!next.has(id)?row:next.get(id));else next.delete(id);}return next;});
  return {selected,toggle,setMany,clear:()=>setSelected(new Map())};
}

function PageCheckbox({rows,selection,label}){
  const ref=useRef(null);
  const chosen=rows.filter(([id])=>selection.selected.has(id)).length,all=rows.length>0&&chosen===rows.length;
  useEffect(()=>{if(ref.current)ref.current.indeterminate=chosen>0&&!all;},[chosen,all]);
  return <input ref={ref} type="checkbox" className="row-check" aria-label={label} checked={all} disabled={!rows.length} onChange={()=>selection.setMany(rows,!all)}/>;
}

/** The bar at the bottom of a list while rows are selected: how many, select every match, and the actions. */
function BulkBar({selection,noun,total,onSelectAll,selectingAll,children}){
  const n=selection.selected.size;
  if(!n)return null;
  return <div className="bulk-bar" role="region" aria-label="Selection">
    <p><strong>{plural(n,noun[0],noun[1])} selected</strong>
      {onSelectAll&&total>n&&<button type="button" className="link-button" disabled={selectingAll} onClick={onSelectAll}>{selectingAll?'Selecting …':'Select all '+count(total)+' matching'}</button>}
      <button type="button" className="link-button" onClick={selection.clear}>Clear selection</button></p>
    <div className="actions">{children}</div>
  </div>;
}

function Pagination({total,offset,loading,onPage,noun}){
  const start=Number(offset);
  return <nav className="file-pagination" aria-label={noun+' pages'}><span>{total?count(start+1)+'–'+count(Math.min(start+pageSize,total))+' of '+count(total):'Nothing to show'}</span><div className="actions">
    <Button type="button" icon="back" label="Previous" disabled={loading||start===0} onClick={()=>{onPage(Math.max(0,start-pageSize));window.scrollTo(0,0);}}/>
    <Button type="button" icon="next" label="Next" disabled={loading||start+pageSize>=total} onClick={()=>{onPage(start+pageSize);window.scrollTo(0,0);}}/>
  </div></nav>;
}

function ListError({error,reload}){return <div className="callout"><p role="alert">{error}</p><Button type="button" icon="scan" label="Try again" onClick={reload}/></div>;}
function Message({message}){return message?<p className={'notice'+(message.tone==='error'?' error':'')} role="status">{message.text}</p>:<p className="notice" role="status"/>;}

const linkNames=(entry,kind,role)=>(entry.links||[]).filter(l=>l.kind===kind&&(!role||l.role===role));
function Names({items,max=3,empty='—'}){
  if(!items.length)return <span className="hint">{empty}</span>;
  const unique=[...new Map(items.map(i=>[i.id,i])).values()];
  return <>{unique.slice(0,max).map(i=>i.name).join(', ')}{unique.length>max&&<span className="hint"> +{unique.length-max}</span>}</>;
}

function VideoList({lib,query}){
  const {state,set,search,setSearch,hash}=useListState(lib,'',query,{q:'',filter:'videos',missing:'',folder:'',owner:'',record:'',sort:'title',offset:'0'},
    {filter:videoFilters.map(([value])=>value),missing:missingOptions.map(([value])=>value)});
  const {data,loading,error,reload}=useList(()=>request('libraries/'+lib+'/catalog?'+new URLSearchParams({...state,limit:String(pageSize)})),[lib,JSON.stringify(state)],hash);
  const selection=useSelection(),[dialog,setDialog]=useState(null),[message,setMessage]=useState(flashed),[selectingAll,setSelectingAll]=useState(false),[working,setWorking]=useState(false);
  useOffsetClamp(data,state,set);
  const summary=data?.summary,items=data?.items||[];
  const rows=items.map(entry=>[entry.id,true]);
  const filtered=state.q||state.folder||state.owner||state.record||state.missing||state.filter!=='videos';
  async function selectAll(){
    setSelectingAll(true);
    try{const result=await request('libraries/'+lib+'/catalog?'+new URLSearchParams({...state,ids:'true'}));selection.setMany(result.ids.map(id=>[id,true]),true);}
    catch(e){setMessage({text:e.message,tone:'error'});}finally{setSelectingAll(false);}
  }
  async function bulk(body,done){
    await request('libraries/'+lib+'/videos/bulk',{method:'POST',body:{videoIds:[...selection.selected.keys()],...body}});
    setMessage({text:done});selection.clear();setDialog(null);reload();
  }
  async function lock(locked){
    setWorking(true);setMessage(null);
    const n=selection.selected.size;
    try{await bulk({locked},plural(n,'video','videos')+(locked?' locked.':' unlocked.'));}
    catch(e){setMessage({text:e.message,tone:'error'});}finally{setWorking(false);}
  }
  return <>
    <div className="heading record-heading"><div><h2>Videos</h2><p className="hint">Select videos to add studios, people, tags and more to all of them at once.</p></div></div>
    <div className="catalog-filters" role="group" aria-label="Show">{videoFilters.map(([value,name,key])=>
      <button key={value} type="button" className="filter-pill" aria-pressed={state.filter===value} onClick={()=>set({filter:value})}>
        <span>{name}</span><strong>{summary?count(summary[key]):'—'}</strong></button>)}</div>
    <div className="file-toolbar catalog-toolbar video-toolbar">
      <label className="file-search">Search<div><Glyph icon="search"/><input type="search" placeholder="Title, alternative title, file name, path or hash" value={search} onChange={e=>setSearch(e.target.value)}/></div></label>
      <label>Missing<select value={state.missing} onChange={e=>set({missing:e.target.value})}>{missingOptions.map(([value,name])=><option key={value} value={value}>{name}</option>)}</select></label>
      <label>Media folder<select value={state.folder} onChange={e=>set({folder:e.target.value})}><option value="">All media folders</option>
        {data?.folders.map(f=><option key={f.id} value={f.id}>{f.path}</option>)}</select></label>
      <label>Owner<select value={state.owner} onChange={e=>set({owner:e.target.value})}><option value="">Any owner</option><option value="none">No owner</option>
        {data?.owners.map(o=><option key={o.id} value={o.id}>{o.owner.name}{o.owner.kind==='key'?' (API key)':''}</option>)}</select></label>
      <label>Sort<select value={state.sort} onChange={e=>set({sort:e.target.value})}><option value="title">Title A–Z</option><option value="recent">Recently added</option></select></label>
      <Action type="button" icon="scan" label="Refresh" disabled={loading} onClick={reload}/>
    </div>
    {data?.record&&<p className="filter-chip"><span>{kinds[data.record.kind]?.singular||'Record'}: <strong>{data.record.name}</strong></span>
      <a href={catalogHash(lib,data.record.kind,data.record.id)}>Open</a><Action type="button" icon="close" label="Remove this filter" onClick={()=>set({record:''})}/></p>}
    <Message message={message}/>
    <div className="file-results-heading"><p role="status">{loading&&!data?'Loading videos …':error?'The videos could not be loaded.':plural(data?.total,'video','videos')+(state.q?' matching “'+state.q+'”':'')}</p>
      {data?.profile&&<span>Profile: {data.profile.name}</span>}</div>
    {error?<ListError error={error} reload={reload}/>:
      data&&items.length===0?<div className="file-empty"><Glyph icon="video"/><h3>{summary?.videos?'Nothing matches these filters':'No videos yet'}</h3>
        <p>{summary?.videos?'Try a different search, filter or media folder.':'Plugins create videos from the scanned files. You can also create one from a file under Without video.'}</p>
        {filtered&&summary?.videos>0&&<Button type="button" label="Clear filters" onClick={()=>{setSearch('');set({q:'',filter:'videos',missing:'',folder:'',owner:'',record:''});}}/>}</div>:
      data&&<div className="table-wrap" aria-busy={loading}><table className="list-table video-table">
        <thead><tr><th scope="col" className="check-cell"><PageCheckbox rows={rows} selection={selection} label="Select all videos on this page"/></th>
          <th scope="col">Video</th><th scope="col">Studio</th><th scope="col">People</th><th scope="col">Tags &amp; genres</th><th scope="col">Owner</th></tr></thead>
        <tbody>{items.map(entry=><VideoRow key={entry.id} lib={lib} entry={entry} selected={selection.selected.has(entry.id)} toggle={()=>selection.toggle(entry.id)}/>)}</tbody>
      </table></div>}
    {data&&data.total>0&&<Pagination total={data.total} offset={state.offset} loading={loading} noun="Video" onPage={offset=>set({offset:String(offset)})}/>}
    <BulkBar selection={selection} noun={['video','videos']} total={data?.total||0} onSelectAll={selectAll} selectingAll={selectingAll}>
      <Button type="button" primary icon="edit" label="Edit metadata" onClick={()=>{setMessage(null);setDialog('edit');}}/>
      <Button type="button" icon="lock" label="Lock" disabled={working} onClick={()=>lock(true)}/>
      <Button type="button" icon="unlock" label="Unlock" disabled={working} onClick={()=>lock(false)}/>
    </BulkBar>
    {dialog==='edit'&&<BulkVideoEditor lib={lib} profile={data?.profile} count={selection.selected.size} onClose={()=>setDialog(null)}
      onSave={(body,done)=>bulk(body,done)}/>}
  </>;
}

function VideoRow({lib,entry,selected,toggle}){
  const heights=[...new Set(entry.versions.map(v=>v.height).filter(Boolean))].sort((a,b)=>b-a);
  const facts=[plural(entry.versions.length,'version','versions'),duration(entry.durationMs),heights.length?heights.map(resolution).join(' · '):null].filter(Boolean);
  const labels=[...linkNames(entry,'tags'),...linkNames(entry,'genres'),...linkNames(entry,'categories')];
  return <tr className={selected?'selected':undefined}>
    <td className="check-cell"><input type="checkbox" className="row-check" checked={selected} onChange={toggle} aria-label={'Select '+entry.title}/></td>
    <th scope="row"><a className="row-link" href={catalogHash(lib,'video',entry.id)} onClick={saveScroll}>
      <Thumb lib={lib} image={entry.coverId}/>
      <span className="entry-text"><strong>{entry.title}</strong>{entry.alternativeTitles?.length>0&&<small>{entry.alternativeTitles.join(' · ')}</small>}<small>{facts.join(' · ')}</small>
        {(entry.locked||entry.playableVersions===0)&&<span className="entry-badges">{entry.locked&&<Badge tone="accent">Locked</Badge>}{entry.playableVersions===0&&<Badge tone="warn">Not playable</Badge>}</span>}</span>
    </a></th>
    <td data-label="Studio"><Names items={linkNames(entry,'studios')} max={2}/></td>
    <td data-label="People"><Names items={linkNames(entry,'people')}/></td>
    <td data-label="Tags & genres">{labels.length?<span className="mini-chips">{labels.slice(0,4).map(l=><span key={l.kind+l.id}>{l.name}</span>)}{labels.length>4&&<span className="hint">+{labels.length-4}</span>}</span>:<span className="hint">—</span>}</td>
    <td data-label="Owner">{entry.owner?entry.owner.name:<span className="hint">No owner</span>}</td>
  </tr>;
}

/** Files that no plugin or administrator turned into a video yet. */
function FileInbox({lib,query}){
  const {state,set,search,setSearch,hash}=useListState(lib,'unassigned',query,{q:'',folder:'',sort:'title',offset:'0'});
  const {data,loading,error,reload}=useList(()=>request('libraries/'+lib+'/catalog?'+new URLSearchParams({...state,filter:'unassigned',limit:String(pageSize)})),[lib,JSON.stringify(state)],hash);
  useOffsetClamp(data,state,set);
  return <>
    <div className="heading record-heading"><div><h2>Without video</h2><p className="hint">Files no plugin recognized yet. Open one to create a video for it or add it to an existing video as a version.</p></div></div>
    <div className="file-toolbar catalog-toolbar inbox-toolbar">
      <label className="file-search">Search<div><Glyph icon="search"/><input type="search" placeholder="File name, path or hash" value={search} onChange={e=>setSearch(e.target.value)}/></div></label>
      <label>Media folder<select value={state.folder} onChange={e=>set({folder:e.target.value})}><option value="">All media folders</option>
        {data?.folders.map(f=><option key={f.id} value={f.id}>{f.path}</option>)}</select></label>
      <label>Sort<select value={state.sort} onChange={e=>set({sort:e.target.value})}><option value="title">Name A–Z</option><option value="recent">Recently found</option></select></label>
      <Action type="button" icon="scan" label="Refresh" disabled={loading} onClick={reload}/>
    </div>
    <div className="file-results-heading"><p role="status">{loading&&!data?'Loading files …':error?'The files could not be loaded.':plural(data?.total,'file','files')+(state.q?' matching “'+state.q+'”':'')}</p></div>
    {error?<ListError error={error} reload={reload}/>:
      data&&data.items.length===0?<div className="file-empty"><Glyph icon="file"/><h3>{state.q||state.folder?'No match':'Every file belongs to a video'}</h3>
        <p>{state.q||state.folder?'Try a different search or media folder.':'New files appear here after a scan until a plugin or you create a video for them.'}</p></div>:
      <ul className="entry-list" aria-busy={loading}>{data?.items.map(entry=><FileEntry key={entry.id} lib={lib} entry={entry}/>)}</ul>}
    {data&&data.total>0&&<Pagination total={data.total} offset={state.offset} loading={loading} noun="File" onPage={offset=>set({offset:String(offset)})}/>}
  </>;
}

function FileEntry({lib,entry}){
  const facts=[duration(entry.durationMs),resolution(entry.height),size(entry.sizeBytes)].filter(Boolean);
  return <li className="entry file-entry">
    <a className="entry-main" href={catalogHash(lib,'file',entry.id)} onClick={saveScroll}>
      <span className="thumb file"><Glyph icon="file"/></span>
      <span className="entry-text"><strong>{entry.title}</strong><small>{[directory(entry.relativePath)||entry.folderPath,...facts].join(' · ')}</small></span>
    </a>
    <div className="entry-side">
      <span className="entry-badges">{entry.suggestions>0&&<Badge tone="accent">{plural(entry.suggestions,'suggestion','suggestions')}</Badge>}
        {entry.missing?<Badge tone="warn">Missing</Badge>:!entry.available?<Badge>Folder unavailable</Badge>:entry.analysisStatus==='error'?<Badge tone="warn">Analysis failed</Badge>:null}</span>
    </div>
  </li>;
}

const recordHints={people:'People credited in videos, shared across the library.',studios:'Studios and channels that produced videos.',
  categories:'Main categories and their subcategories.',genres:'Genres that classify videos.',tags:'Labels that group videos across categories.',sources:'Where videos come from, such as a platform or a camera.'};

function RecordList({lib,kind,query}){
  const {state,set,search,setSearch,hash}=useListState(lib,kind,query,{q:'',offset:'0'});
  const {data,loading,error,reload}=useList(()=>request('libraries/'+lib+'/records/'+kind+'?'+new URLSearchParams({...state,limit:String(pageSize)})),[lib,kind,JSON.stringify(state)],hash);
  const selection=useSelection(),[dialog,setDialog]=useState(null),[message,setMessage]=useState(flashed);
  useOffsetClamp(data,state,set);
  const k=kinds[kind],many=kind==='people'?'people':k.plural.toLowerCase();
  const detail=record=>kind==='categories'?record.relatedName&&'in '+record.relatedName:kind==='studios'?record.relatedName&&'Owner: '+record.relatedName:record.handle&&'@'+record.handle;
  const rows=(data?.items||[]).map(record=>[record.id,record]);
  async function bulk(body,done){
    await request('libraries/'+lib+'/records/'+kind+'/bulk',{method:'POST',body:{ids:[...selection.selected.keys()],...body}});
    setMessage({text:done});selection.clear();setDialog(null);reload();
  }
  const chosen=[...selection.selected.values()];
  return <>
    <div className="heading record-heading"><div><h2>{k.plural}</h2><p className="hint">{recordHints[kind]}</p></div>
      <Button icon="add" label={'New '+k.singular} href={catalogHash(lib,kind,'new')}/></div>
    <div className="file-toolbar record-toolbar">
      <label className="file-search">Search {many}<div><Glyph icon="search"/><input type="search" placeholder={kind==='people'||kind==='studios'?'Name, alternative name or handle':'Name'} value={search} onChange={e=>setSearch(e.target.value)}/></div></label>
      <Action type="button" icon="scan" label="Refresh" disabled={loading} onClick={reload}/>
    </div>
    <Message message={message}/>
    <div className="file-results-heading"><p role="status">{loading&&!data?'Loading …':error?'The list could not be loaded.':plural(data?.total,k.singular,many)+(state.q?' matching “'+state.q+'”':'')}</p></div>
    {error?<ListError error={error} reload={reload}/>:
      data&&data.items.length===0?<div className="file-empty"><Glyph icon={k.icon}/><h3>{state.q?'No match':'No '+many+' yet'}</h3>
        <p>{state.q?'Try a different search.':'Plugins add them with their metadata. You can also add one yourself.'}</p></div>:
      data&&<div className="table-wrap" aria-busy={loading}><table className="list-table record-table">
        <thead><tr><th scope="col" className="check-cell"><PageCheckbox rows={rows} selection={selection} label={'Select all '+many+' on this page'}/></th>
          <th scope="col">Name</th><th scope="col" className="number-cell">Videos</th></tr></thead>
        <tbody>{data.items.map(record=>{const selected=selection.selected.has(record.id);return <tr key={record.id} className={selected?'selected':undefined}>
          <td className="check-cell"><input type="checkbox" className="row-check" checked={selected} onChange={()=>selection.toggle(record.id,record)} aria-label={'Select '+record.name}/></td>
          <th scope="row"><a className="row-link" href={catalogHash(lib,kind,record.id)} onClick={saveScroll}>
            {(kind==='people'||kind==='studios')?<Thumb lib={lib} image={record.logoId||record.portraitId} icon={k.icon}/>:<span className="thumb small"><Glyph icon={k.icon}/></span>}
            <span className="entry-text"><strong>{record.name}</strong>{record.alternativeNames?.length>0&&<small>{record.alternativeNames.join(' · ')}</small>}{detail(record)&&<small>{detail(record)}</small>}</span>
          </a></th>
          <td className="number-cell" data-label="Videos"><a href={catalogHash(lib)+'?record='+encodeURIComponent(record.id)} title={'Show the videos with '+record.name}>{count(record.videoCount)}</a></td>
        </tr>;})}</tbody>
      </table></div>}
    {data&&data.total>0&&<Pagination total={data.total} offset={state.offset} loading={loading} noun={k.plural} onPage={offset=>set({offset:String(offset)})}/>}
    <BulkBar selection={selection} noun={[k.singular,many]}>
      <Button type="button" icon="link" label="Merge" disabled={selection.selected.size<2} onClick={()=>{setMessage(null);setDialog('merge');}}/>
      <Button type="button" danger icon="trash" label="Delete" onClick={()=>{setMessage(null);setDialog('delete');}}/>
    </BulkBar>
    {dialog==='merge'&&<RecordMerge kind={kind} records={chosen} onClose={()=>setDialog(null)}
      onMerge={target=>bulk({action:'merge',targetId:target.id},plural(chosen.length-1,k.singular,many)+' merged into '+target.name+'.')}/>}
    {dialog==='delete'&&<RecordDelete kind={kind} records={chosen} onClose={()=>setDialog(null)}
      onDelete={()=>bulk({action:'delete'},plural(chosen.length,k.singular,many)+' deleted.')}/>}
  </>;
}
