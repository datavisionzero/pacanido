import React,{useEffect,useRef,useState} from 'react';
import {Action,Badge,Button,Glyph,formatDate} from './actions.jsx';
import {MatchBadges} from './catalog-video.jsx';

const count=value=>Number(value||0).toLocaleString();
const plural=(value,one,many)=>count(value)+' '+(Number(value)===1?one:many);
// What is removed, such as "3 entries and 2 videos".
const removal=(entries,videos)=>[entries>0&&plural(entries,'entry','entries'),videos>0&&plural(videos,'video','videos')].filter(Boolean).join(' and ');
const statuses=[['all','All files'],['available','Available'],['unassigned','Without video'],['missing','Missing'],['errors','Processing errors']];
function size(bytes){
  if(bytes==null)return 'Unknown';
  const units=['B','KB','MB','GB','TB'];let n=Number(bytes),i=0;
  while(n>=1024&&i<units.length-1){n/=1024;i++;}
  return n.toLocaleString(undefined,{maximumFractionDigits:i?1:0})+' '+units[i];
}
function duration(ms){
  if(ms==null)return 'Not analyzed';
  const seconds=Math.floor(Number(ms)/1000),minutes=Math.floor(seconds/60),hours=Math.floor(minutes/60);
  return (hours?hours+':'+String(minutes%60).padStart(2,'0'):minutes)+':'+String(seconds%60).padStart(2,'0');
}
function Availability({file}){return <Badge tone={file.missing?'warn':file.available?'ok':'neutral'}>{file.missing?'Missing':file.available?'Available':'Folder unavailable'}</Badge>;}

function FileDrawer({title,close,busy=false,children}){
  const dialog=useRef(null),trigger=useRef(document.activeElement);
  useEffect(()=>{
    dialog.current?.showModal();
    return ()=>{if(trigger.current?.isConnected)trigger.current.focus({preventScroll:true});};
  },[]);
  return <dialog className="editor file-drawer" ref={dialog} aria-labelledby="file-drawer-title" onCancel={event=>{event.preventDefault();if(!busy)close();}}>
    <header className="drawer-heading"><h2 id="file-drawer-title">{title}</h2><Action type="button" icon="close" label="Close" disabled={busy} onClick={close}/></header>
    {children}
  </dialog>;
}

function FileDetails({file,library,close}){
  const [preview,setPreview]=useState(false),[message,setMessage]=useState(''),[mediaError,setMediaError]=useState(false);
  const fullPath=file.folderPath.replace(/\/$/,'')+'/'+file.relativePath;
  const filename=file.relativePath.split('/').pop();
  async function copy(value,label){
    try{await navigator.clipboard.writeText(value);setMessage(label+' copied.');}
    catch{setMessage('Copy is unavailable in this browser. You can select and copy the value below.');}
  }
  return <FileDrawer title="File details" close={close}>
    <div className="file-detail-title"><span className="file-symbol"><Glyph icon="file"/></span><h3>{filename}</h3></div>
    <div className="file-badges"><Availability file={file}/><Badge tone={file.videoId?'accent':'neutral'}>{file.videoId?'Has a video':'No video yet'}</Badge><MatchBadges entry={file}/>{file.matchConfidence==='exact'&&<Badge tone="ok">Exact match</Badge>}</div>
    <p className="notice" role="status">{message}</p>
    <section className="group file-preview"><h3>Preview</h3>
      {file.available&&file.analysisStatus==='ready'?<>
        {preview?<><video controls autoPlay playsInline preload="metadata" src={'/admin/libraries/'+library+'/files/'+file.id+'/content'} onError={()=>setMediaError(true)}/>
          {mediaError&&<p className="callout" role="alert">This file could not be played. Its format may not be supported by this browser, or the file may no longer be available.</p>}</>:
          <button type="button" className="file-preview-start" onClick={()=>setPreview(true)}><Glyph icon="play"/><span>Preview file</span><small>{duration(file.durationMs)} · {size(file.sizeBytes)}</small></button>}
        <p className="hint">Direct playback of the original file. Browser format support varies; preview does not save playback progress.</p>
      </>:<p className="callout">{file.missing?'The file is missing at its recorded path.':!file.available?'The media folder is unavailable.':'Preview will be available when file analysis finishes.'}</p>}
    </section>
    <dl className="facts file-facts">
      <div><dt>Video</dt><dd>{file.videoId?<a href={'#catalog/'+library+'/video/'+file.videoId}>{file.videoTitle||'Video'}</a>:'No video yet'}</dd></div>
      {file.videoId&&<div><dt>Owner</dt><dd>{file.videoOwner||'No owner'}</dd></div>}
      <div><dt>Size</dt><dd>{size(file.sizeBytes)}</dd></div>
      <div><dt>Duration</dt><dd>{duration(file.durationMs)}</dd></div>
      <div><dt>Analysis</dt><dd>{file.analysisStatus==='ready'?'Complete':file.analysisStatus==='error'?'Failed':'Pending'}</dd></div>
      {file.missingSince>0&&file.missing?<div><dt>Missing since</dt><dd>{formatDate(file.missingSince)}</dd></div>:null}
    </dl>
    <section className="group file-identifiers"><h3>Location &amp; identity</h3>
      {[['Recorded path',fullPath],['OSHash',file.oshash],['SHA-256',file.sha256],['File ID',file.id]].map(([label,value])=><div className="file-identifier" key={label}>
        <div><strong>{label}</strong>{value&&<Action type="button" icon="copy" label={'Copy '+label} onClick={()=>copy(value,label)}/>}</div>
        <code>{value||'Not calculated'}</code>
      </div>)}
      {file.missing&&<p className="hint">This is the recorded path under the current media folder. It may refer to an older folder configuration.</p>}
    </section>
    <section className="group"><h3>Matching</h3>
      <p className="hint">The file’s page in the catalog lists what each source of the library answered for it.</p>
      <div className="actions"><Button icon="next" label="Show source answers" href={'#catalog/'+library+'/file/'+file.id}/></div>
    </section>
    {[['Analysis',file.analysisError],['OSHash',file.hashError],['SHA-256',file.shaError]].filter(([,error])=>error).map(([label,error])=><p key={label} className="callout" role="alert"><strong>{label} error:</strong> {error}</p>)}
  </FileDrawer>;
}

function Cleanup({library,api,close,complete}){
  const [preview,setPreview]=useState(null),[loading,setLoading]=useState(true),[busy,setBusy]=useState(false),[error,setError]=useState(''),[confirmed,setConfirmed]=useState(false),[revision,setRevision]=useState(0);
  const request=useRef(0),working=useRef(false),alive=useRef(true);
  useEffect(()=>()=>{alive.current=false;},[]);
  useEffect(()=>{
    const seq=++request.current;setLoading(true);setError('');setPreview(null);setConfirmed(false);
    api('libraries/'+library+'/cleanup').then(result=>{if(alive.current&&seq===request.current)setPreview(result);})
      .catch(e=>{if(alive.current&&seq===request.current)setError(e.message);}).finally(()=>{if(alive.current&&seq===request.current)setLoading(false);});
  },[library,revision]);
  async function remove(event){
    event.preventDefault();if(!confirmed||!ready||working.current)return;
    working.current=true;setBusy(true);setError('');
    try{const result=await api('libraries/'+library+'/cleanup','POST',{token:preview.token,confirm:true});if(alive.current)complete(result);}
    catch(e){if(alive.current){setError(e.status===409?'The library changed after this preview. Refresh the preview and review the new counts before continuing.':e.message);setPreview(null);setConfirmed(false);}}
    finally{working.current=false;if(alive.current)setBusy(false);}
  }
  const ready=preview?.eligible>0||preview?.videos>0;
  return <FileDrawer title="Clean up missing files" close={close} busy={busy}>
    <p>Remove obsolete file entries and videos without a file from this library. Files on your NAS are never deleted.</p>
    {loading&&<p role="status" className="callout">Checking which entries can be removed …</p>}
    {error&&<p className="notice error" role="alert">{error}</p>}
    {preview&&<>
      <dl className="cleanup-counts">
        <div><dt>Ready to remove</dt><dd>{count(preview.eligible)}</dd></div>
        <div><dt>Videos without a file</dt><dd>{count(preview.videos)}</dd></div>
        <div><dt>Protected entries</dt><dd>{count(preview.protected)}</dd></div>
        <div><dt>Need verification</dt><dd>{count(preview.blocked)}</dd></div>
      </dl>
      <p className="hint">Only confirmed missing entries without a video, playback history or dependent artwork are ready to remove. A missing file of a video that still has another file is kept with its history. Unavailable folders and scans in progress need verification first.</p>
      {preview.videos>0&&<p className="callout">{plural(preview.videos,'video has','videos have')} no file left and {preview.videos===1?'is':'are'} hidden from viewers. Cleanup removes {preview.videos===1?'it':'them'} together with {preview.videos===1?'its':'their'} missing file entries. {preview.videos===1?'Its':'Their'} favorites, ratings, playlist entries and history go with {preview.videos===1?'it':'them'}.</p>}
      {ready?<form onSubmit={remove}>
        <label className="cleanup-confirm"><input type="checkbox" checked={confirmed} disabled={busy} onChange={event=>setConfirmed(event.target.checked)}/><span>Remove {removal(preview.eligible,preview.videos)} from the database{preview.videos>0?', including the viewer data of the videos':''}.</span></label>
        <div className="actions"><Button type="submit" danger icon="trash" label={busy?'Removing entries …':'Remove '+removal(preview.eligible,preview.videos)} disabled={!confirmed||busy}/><Button type="button" label="Cancel" disabled={busy} onClick={close}/></div>
      </form>:<p className="callout">There are no entries ready to remove.</p>}
    </>}
    {!loading&&!busy&&<Button type="button" icon="scan" label="Refresh preview" onClick={()=>setRevision(value=>value+1)}/>}
  </FileDrawer>;
}

export function LibraryFiles({lib,api,onChanged,report}){
  const [search,setSearch]=useState(''),[query,setQuery]=useState(''),[status,setStatus]=useState('all'),[folder,setFolder]=useState(''),[offset,setOffset]=useState(0);
  const [data,setData]=useState(null),[loading,setLoading]=useState(true),[error,setError]=useState(''),[revision,setRevision]=useState(0),[selected,setSelected]=useState(null),[cleanup,setCleanup]=useState(false);
  const generation=useRef(0),limit=50;
  useEffect(()=>{if(search.trim()===query)return;const timer=setTimeout(()=>{setQuery(search.trim());setOffset(0);},250);return ()=>clearTimeout(timer);},[search,query]);
  useEffect(()=>{
    let active=true;const seq=++generation.current;setLoading(true);setError('');
    const params=new URLSearchParams({q:query,status,folder,offset:String(offset),limit:String(limit)});
    api('libraries/'+lib.id+'/files?'+params).then(result=>{
      if(!active||seq!==generation.current)return;
      if(offset>0&&offset>=result.total){setOffset(Math.max(0,Math.floor((result.total-1)/limit)*limit));return;}
      setData(result);
    }).catch(e=>{if(active&&seq===generation.current)setError(e.message);}).finally(()=>{if(active&&seq===generation.current)setLoading(false);});
    return ()=>{active=false;};
  },[lib.id,query,status,folder,offset,revision]);
  function filter(next){setStatus(next);setOffset(0);}
  async function cleaned({removed,removedVideos}){
    setCleanup(false);setSelected(null);setOffset(0);setRevision(value=>value+1);
    report([removed>0&&plural(removed,'obsolete file entry','obsolete file entries'),
      removedVideos>0&&plural(removedVideos,'video','videos')+' without a file, with '+(removedVideos===1?'its':'their')+' file entries and viewer data,'].filter(Boolean).join(' and ')+' removed. NAS files were unchanged.');
    try{await onChanged();}catch(e){report('Cleanup completed, but library statistics could not be refreshed: '+e.message,'error');}
  }
  const summary=data?.summary;
  return <section className="file-browser" aria-label="Library files">
    <div className="heading file-browser-heading"><div><h2>Every file, in one place</h2><p className="hint">Inspect your media and hashes, including files that have no video yet.</p></div>
      <Button type="button" icon="trash" label="Clean up missing files" onClick={()=>setCleanup(true)}/></div>
    <div className="file-summary" aria-label="File counts">{[['all','Total files','total'],['available','Available','available'],['unassigned','Without video','unassigned'],['missing','Missing','missing']].map(([value,label,key])=>
      <button key={key} type="button" className={'file-summary-item'+(status===value?' selected':'')} aria-pressed={status===value} onClick={()=>filter(value)}>
        <span>{label}</span><strong>{summary?count(summary[key]):'—'}</strong>
      </button>)}</div>
    <div className="file-toolbar">
      <label className="file-search">Search files<div><Glyph icon="search"/><input type="search" placeholder="Name, path or hash" value={search} onChange={event=>setSearch(event.target.value)}/></div></label>
      <label>Status<select value={status} onChange={event=>filter(event.target.value)}>{statuses.map(([value,label])=><option key={value} value={value}>{label}</option>)}</select></label>
      <label>Media folder<select value={folder} onChange={event=>{setFolder(event.target.value);setOffset(0);}}><option value="">All media folders</option>{data?.folders.map(item=><option value={item.id} key={item.id}>{item.path}</option>)}</select></label>
      <Action type="button" icon="scan" label="Refresh files" disabled={loading} onClick={()=>setRevision(value=>value+1)}/>
    </div>
    <div className="file-results-heading"><p role="status">{loading?'Loading files …':error?'Files could not be loaded.':count(data?.total)+' '+(data?.total===1?'file':'files')+(query?' matching “'+query+'”':'')}</p>{summary&&<span>{count(summary.hashed)} with OSHash</span>}</div>
    {error?<div className="callout"><p role="alert">{error}</p><Button type="button" icon="scan" label="Try again" onClick={()=>setRevision(value=>value+1)}/></div>:
      !loading&&data?.items.length===0?<div className="file-empty"><Glyph icon="file"/><h3>{summary?.total?'No files match these filters':'No files discovered yet'}</h3><p>{summary?.total?'Try a different search, status or media folder.':'Scan a media folder to see its files here, even before a source has matched them.'}</p>{summary?.total>0&&<Button type="button" label="Clear filters" onClick={()=>{setSearch('');setQuery('');setFolder('');filter('all');}}/>}</div>:
      <div className="file-table-wrap" aria-busy={loading}><table className="file-table"><thead><tr><th scope="col">File</th><th scope="col">Status</th><th scope="col">Video</th><th scope="col">Size / duration</th><th scope="col">Hash</th></tr></thead>
        <tbody>{data?.items.map(file=><tr key={file.id}>
          <th scope="row"><button type="button" className="file-name" disabled={loading} onClick={()=>setSelected(file)} aria-label={'Inspect '+file.relativePath}><span className="file-symbol"><Glyph icon="file"/></span><span><strong>{file.relativePath.split('/').pop()}</strong><small>{file.relativePath.includes('/')?file.relativePath.slice(0,file.relativePath.lastIndexOf('/')):file.folderPath}</small></span><Glyph icon="next"/></button></th>
          <td data-label="Status"><Availability file={file}/>{file.analysisStatus==='error'&&<small className="file-error">Analysis failed</small>}</td>
          <td data-label="Video"><span className={file.videoId?'':'hint'}>{file.videoId?file.videoTitle||'Video':'No video yet'}</span>{file.generated?<small>Placeholder</small>:file.matchConfidence==='probable'&&<small>Probable match</small>}</td>
          <td data-label="Size / duration"><span>{size(file.sizeBytes)}</span><small>{duration(file.durationMs)}</small></td>
          <td data-label="Hash"><span className={'file-hash-state '+(file.oshash?'complete':'')}>{file.oshash?<><Glyph icon="save"/>OSHash</>:file.hashError?'Hash failed':'Pending'}</span>{file.sha256&&<small>SHA-256</small>}</td>
        </tr>)}</tbody></table></div>}
    <nav className="file-pagination" aria-label="File pages"><span>{data?.total?count(offset+1)+'–'+count(Math.min(offset+limit,data.total))+' of '+count(data.total):'0 files'}</span><div className="actions">
      <Button type="button" icon="back" label="Previous" disabled={loading||offset===0} onClick={()=>setOffset(value=>Math.max(0,value-limit))}/><Button type="button" icon="next" label="Next" disabled={loading||!data||offset+limit>=data.total} onClick={()=>setOffset(value=>value+limit)}/>
    </div></nav>
    {selected&&<FileDetails file={selected} library={lib.id} close={()=>setSelected(null)}/>}
    {cleanup&&<Cleanup library={lib.id} api={api} close={()=>setCleanup(false)} complete={cleaned}/>}
  </section>;
}
