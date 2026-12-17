import {Provenance} from './catalog-references.jsx';
import React,{useEffect,useState} from 'react';
import {Action,Badge,Button,Glyph,formatDate} from './actions.jsx';
import {request,flash,takeFlash,catalogHash,listHash,openedFrom,schemas,linkKinds,roles,kinds,label,roleLabel,codeTable,codeMeaning,documented,externalSource,
  duration,size,day,fileName,plural} from './catalog-model.jsx';
import {ConfirmDialog,Status,Thumb} from './catalog-controls.jsx';

/** A stored field value for reading; unset values say so instead of leaving a gap. */
export function Value({profile,kind,def,value}){
  if(value==null||value==='')return <span className="unset">Not set</span>;
  if(def.type==='aliases')return value.join(' · ');
  if(def.type==='boolean')return value?'Yes':'No';
  if(def.type==='integer'&&codeTable(profile,kind,def.key))return codeMeaning(profile,kind,def.key,value);
  if(def.type==='integer')return Number(value).toLocaleString();
  if(def.type==='date')return day(value);
  if(def.type==='url')return <a href={value} target="_blank" rel="noreferrer noopener">{value}</a>;
  if(def.type==='long')return <span className="prose">{value}</span>;
  return String(value);
}

/** Definition rows for the fields of one group. Custom fields appear when the profile describes them or they hold a value. */
export function FieldFacts({profile,kind,values,group,skip=[]}){
  const defs=schemas[kind].filter(def=>def.group===group&&!skip.includes(def.key)&&(!def.custom||documented(profile,kind,def.key)||values[def.key]!=null));
  if(!defs.length)return null;
  return <dl className="facts detail-facts">{defs.map(def=><div key={def.key}><dt>{label(profile,kind,def.key)}
    {def.custom&&!documented(profile,kind,def.key)&&<small>Not described by the profile</small>}</dt>
    <dd><Value profile={profile} kind={kind} def={def} value={values[def.key]}/></dd></div>)}</dl>;
}

/** Loads a detail document and reloads it after actions. */
function useDetail(path){
  const [data,setData]=useState(null),[error,setError]=useState(null),[revision,setRevision]=useState(0);
  useEffect(()=>{
    let live=true;
    request(path).then(result=>{if(live){setData(result);setError(null);}}).catch(e=>{if(live)setError(e);});
    return ()=>{live=false;};
  },[path,revision]);
  return {data,error,reload:()=>setRevision(r=>r+1)};
}

function useActions(reload){
  const [message,setMessage]=useState(()=>{const text=takeFlash();return text?{text}:null;}),[working,setWorking]=useState(false);
  async function act(work,done){
    setWorking(true);setMessage(null);
    try{await work();setMessage({text:done});reload();}
    catch(e){setMessage({text:e.message,tone:'error'});}
    finally{setWorking(false);}
  }
  return {message,setMessage,working,act};
}

export function Missing({error,back,noun}){
  return <div className="empty-page"><h2>{error.status===404?'This '+noun+' no longer exists':noun[0].toUpperCase()+noun.slice(1)+' could not be loaded'}</h2>
    <p>{error.status===404?'It may have been deleted or merged.':error.message} <a href={back}>Back to the catalog</a></p></div>;
}

export function VideoView({lib,id}){
  const libId=lib.id,path='libraries/'+libId+'/videos/'+id;
  const {data:video,error,reload}=useDetail(path);
  const {message,setMessage,working,act}=useActions(reload);
  const [dialog,setDialog]=useState(null),[plugin,setPlugin]=useState('');
  useEffect(()=>{window.scrollTo(0,0);},[id]);
  const back=listHash(libId);
  if(error)return <Missing error={error} back={back} noun="video"/>;
  if(!video)return <p role="status" className="hint">Loading video …</p>;
  const {fields,profile}=video;
  const linked=kind=>video.associations.filter(a=>a.kind===kind);
  const cover=video.primaryPreviewImageId||video.previewImages[0]?.id;
  const playable=video.versions.filter(v=>v.available&&v.analysisStatus==='ready').length;
  const self=catalogHash(libId,'video',id);
  const decide=(s,accept)=>act(()=>request('plugins/suggestions/'+encodeURIComponent(s.plugin)+'/'+s.file,{method:'POST',body:{accept,matchGeneration:s.matchGeneration}}),accept?'Suggestion applied.':'Suggestion dismissed.');
  return <article className="detail" aria-labelledby="detail-title">
    <a className="back" href={back}><Glyph icon="back"/>Videos &amp; files</a>
    <header className="detail-hero">
      <Thumb lib={libId} image={cover} large/>
      <div className="hero-body">
        <p className="eyebrow">Video</p>
        <h2 id="detail-title">{fields.title}</h2>
        <Provenance lib={libId} kind="videos" id={id}/>
        <div className="detail-badges">
          <Badge tone={video.owner?'neutral':'warn'}>{video.owner?'Owner: '+video.owner.name+(video.owner.kind==='key'?' (API key)':''):'No owner'}</Badge>
          {video.locked&&<Badge tone="accent">Locked</Badge>}
          <Badge tone={playable?'ok':'warn'}>{playable?plural(playable,'playable version','playable versions'):'Not playable'}</Badge>
        </div>
        <div className="actions">
          <Button primary icon="edit" label="Edit metadata" href={self+'/edit'} onClick={()=>openedFrom(self)}/>
          <Button type="button" icon={video.locked?'unlock':'lock'} label={video.locked?'Unlock':'Lock'} disabled={working}
            onClick={()=>act(()=>request(path+'/lock',{method:'PUT',body:{locked:!video.locked}}),video.locked?'Video unlocked. Its owner can change it again.':'Video locked. Plugins and API keys leave it as it is.')}/>
        </div>
        <p className="hint">{video.locked?'Locked: plugins and API keys change this video only when they state the lock explicitly.':'Not locked: its owner may rewrite it. Editing locks it by default.'}</p>
      </div>
    </header>
    <Status message={message}/>
    {video.handover&&<p className="callout">{video.handover.state==='none'?
      <>Handed over to {video.handover.pluginName}, but the plugin did not recognize any of its files, so the video stays as it is. Hand it over to another plugin or edit it yourself.</>:
      <>Handed over to {video.handover.pluginName}: the plugin takes the video with its next result.</>}</p>}
    {video.suggestions.length>0&&<Suggestions items={video.suggestions} working={working} decide={decide} video/>}

    <section className="detail-section"><h3>Description</h3>
      {fields.description?<p className="prose">{fields.description}</p>:<p className="unset">No description.</p>}</section>

    <section className="detail-section"><h3>Details</h3>
      <dl className="facts detail-facts">
        {fields.alternativeTitles?.length>0&&<div><dt>Alternative titles</dt><dd>{fields.alternativeTitles.join(' · ')}</dd></div>}
        {['recordedOn','publishedOn'].map(key=><div key={key}><dt>{label(profile,'videos',key)}</dt><dd><Value profile={profile} kind="videos" def={{key,type:'date'}} value={fields[key]}/></dd></div>)}
        <div><dt>{label(profile,'videos','sourceId')}</dt><dd>{video.source?<a href={catalogHash(libId,'sources',video.source.id)}>{video.source.name}</a>:<span className="unset">Not set</span>}</dd></div>
        <div><dt>{label(profile,'videos','sourceUrl')}</dt><dd><Value def={{type:'url'}} value={fields.sourceUrl}/></dd></div>
        <div><dt>Added to the catalog</dt><dd>{new Date(video.createdAt).toLocaleString(undefined,{dateStyle:'medium',timeStyle:'short'})}</dd></div>
      </dl></section>

    <section className="detail-section"><h3>Classification</h3>
      <dl className="facts detail-facts">{linkKinds.map(kind=><div key={kind}><dt>{kinds[kind].plural}</dt><dd>{linked(kind).length?
        <ul className="chip-links">{linked(kind).map(a=><li key={a.recordId}><a href={catalogHash(libId,kind,a.recordId)}>{a.parentName?a.parentName+' › ':''}{a.name}</a></li>)}</ul>:
        <span className="unset">None</span>}</dd></div>)}</dl></section>

    <section className="detail-section"><h3>People</h3>
      <dl className="facts detail-facts">{roles.map(role=>{const people=video.associations.filter(a=>a.kind==='people'&&a.role===role);
        return <div key={role}><dt>{roleLabel(profile,role)}</dt><dd>{people.length?<ul className="chip-links">{people.map(a=><li key={a.recordId}>
          <a href={catalogHash(libId,'people',a.recordId)}>{a.name}</a></li>)}</ul>:<span className="unset">None</span>}</dd></div>;})}</dl></section>

    <ProfileSection profile={profile} kind="videos" values={fields}/>

    <section className="detail-section"><h3>Images</h3>
      {video.previewImages.length?<ul className="image-grid">{video.previewImages.map(image=><li key={image.id}>
        <Thumb lib={libId} image={image.id}/><span>{image.id===video.primaryPreviewImageId?<Badge tone="accent">Cover</Badge>:null}
          <small>{image.origin==='generated'?'Generated from a file':'Uploaded'} · {image.width}×{image.height}</small></span></li>)}</ul>:
        <p className="unset">No preview images yet. The server generates them when previews are enabled for the library.</p>}</section>

    <section className="detail-section"><h3>Versions <span className="count">{video.versions.length}</span></h3>
      {video.versions.length?<ul className="versions">{video.versions.map(file=><Version key={file.id} lib={libId} file={file}
        actions={<Button type="button" icon="close" label="Release version" disabled={working} onClick={()=>setDialog({release:file})}/>}/>)}</ul>:
        <p className="unset">This video has no file. Add a file from its own page with “Add to existing video”.</p>}</section>

    <section className="detail-section manage"><h3>Manage</h3>
      {video.plugins.length>0&&<div className="manage-row"><div><strong>Hand over to a plugin</strong><p className="hint">The plugin takes this video over with its next result for one of the versions. A locked video must be unlocked first.</p></div>
        <Button type="button" icon="hand" label="Hand over …" disabled={working||video.locked} onClick={()=>{setPlugin(video.plugins[0].id);setDialog({handover:true});}}/></div>}
      <div className="manage-row danger-zone"><div><strong>Delete video</strong><p className="hint">The files stay in the library without a video. Ratings, viewing history and playlist entries for this video are deleted for every user.</p></div>
        <Button type="button" danger icon="trash" label="Delete video …" disabled={working} onClick={()=>setDialog({remove:true})}/></div>
    </section>

    {dialog?.release&&<ConfirmDialog title="Release this version?" confirmLabel="Release version" onClose={()=>setDialog(null)}
      onConfirm={async()=>{await request('libraries/'+libId+'/files/'+dialog.release.id+'/video',{method:'DELETE'});setDialog(null);setMessage({text:'Version released. The plugins match the file again.'});reload();}}>
      <p><strong>{fileName(dialog.release.relativePath)}</strong> becomes a file without a video. The plugins of the library match it again, so it may end up in another video.</p></ConfirmDialog>}
    {dialog?.handover&&<ConfirmDialog title="Hand over to a plugin" confirmLabel="Hand over" onClose={()=>setDialog(null)}
      onConfirm={async()=>{await request('libraries/'+libId+'/handover',{method:'POST',body:{plugin,videos:[id]}});setDialog(null);setMessage({text:'Handed over. The plugin takes the video with its next result.'});reload();}}>
      <label>Plugin<select value={plugin} onChange={e=>setPlugin(e.target.value)}>{video.plugins.map(p=><option key={p.id} value={p.id}>{p.name}</option>)}</select></label>
      <p className="hint">The plugin replaces the metadata of “{fields.title}” with its own. If it finds nothing, the video stays as it is.</p></ConfirmDialog>}
    {dialog?.remove&&<ConfirmDialog title={'Delete “'+fields.title+'”?'} danger confirmLabel="Delete video" onClose={()=>setDialog(null)}
      onConfirm={async()=>{await request(path,{method:'DELETE',etag:video.revision});location.replace(back);}}>
      <p>{video.versions.length?plural(video.versions.length,'file stays','files stay')+' in the library without a video, so the plugins may match '+(video.versions.length===1?'it':'them')+' again.':'The video has no files.'}</p>
      <p>Ratings, favorites, viewing history and playlist entries for this video are deleted for every user. This cannot be undone.</p></ConfirmDialog>}
  </article>;
}

/** Custom fields of the profile and the external IDs. */
export function ProfileSection({profile,kind,values}){
  const custom=<FieldFacts profile={profile} kind={kind} values={values} group="profile"/>;
  const ids=<FieldFacts profile={profile} kind={kind} values={values} group="identifiers"/>;
  if(!schemas[kind].some(d=>d.group==='profile'||d.group==='identifiers'))return null;
  return <section className="detail-section"><h3>Profile fields &amp; identifiers</h3>
    <p className="hint">Defined by the profile “{profile.name}”.{schemas[kind].some(d=>d.custom&&!documented(profile,kind,d.key)&&values[d.key]==null)?' Fields the profile does not describe are hidden while they are empty.':''}</p>
    {custom}{ids}</section>;
}

function Suggestions({items,working,decide,video=false}){
  return <section className="detail-section suggestions"><h3>Plugin suggestions <span className="count">{items.length}</span></h3>
    <p className="hint">{video?'A plugin recognized a version of this video but may not change it on its own. Applying a suggestion lets the plugin take over the whole video with its metadata.':
      'A plugin recognized this file but waits for your decision. Applying creates the video from the plugin’s metadata.'}</p>
    <ul className="suggestion-list">{items.map(s=><li key={s.plugin+s.file}>
      <div><p className="eyebrow">{s.pluginName}{s.confidence&&' · '+s.confidence+' confidence'}</p><strong>{s.title||'Untitled'}</strong>
        {s.description&&<p className="hint clamp">{s.description}</p>}
        {(s.people.length>0||s.studios.length>0)&&<small>{[...s.studios,...s.people].join(', ')}</small>}
        {s.note&&<small>{s.note}</small>}</div>
      <div className="actions"><Button type="button" primary icon="save" label="Apply" disabled={working} onClick={()=>decide(s,true)}/>
        <Button type="button" label="Dismiss" disabled={working} onClick={()=>decide(s,false)}/></div>
    </li>)}</ul></section>;
}

function track(stream){return [stream.language||'Unknown language',stream.codec,stream.title,stream.isDefault&&'default',stream.forced&&'forced'].filter(Boolean).join(' · ');}

/** One file: what it is, where it lies and whether it plays, with a preview and its technical details. */
function Version({lib,file,actions,open=false}){
  const [preview,setPreview]=useState(false),[failed,setFailed]=useState(false);
  const streams=file.analysis?.streams||[],video=streams.find(s=>s.type==='video');
  const audio=streams.filter(s=>s.type==='audio'),subtitles=streams.filter(s=>s.type==='subtitle');
  const full=file.folderPath.replace(/\/$/,'')+'/'+file.relativePath;
  const state=file.missing?<Badge tone="warn">Missing</Badge>:!file.available?<Badge tone="warn">Folder unavailable</Badge>:
    file.analysisStatus==='ready'?<Badge tone="ok">Playable</Badge>:file.analysisStatus==='error'?<Badge tone="warn">Analysis failed</Badge>:<Badge>Analyzing</Badge>;
  const facts=[['Duration',duration(file.analysis?.durationMs)],['Resolution',video?.width&&video.width+' × '+video.height],['Container',file.analysis?.container],
    ['Video',video?.codec],['Audio',audio.length?audio.map(track).join('\n'):null],
    ['Subtitles',[...subtitles.map(track),...file.subtitles.map(s=>[s.language||'Unknown language',s.format.toUpperCase(),'external',s.forced&&'forced',!s.valid&&'invalid'].filter(Boolean).join(' · '))].join('\n')||null],
    ['Size',size(file.sizeBytes)],['OSHash',file.oshash],['SHA-256',file.sha256],['File ID',file.id]];
  return <li className="version">
    <div className="version-head"><div><strong>{file.versionLabel||fileName(file.relativePath)}</strong><code>{full}</code></div><div className="detail-badges">{state}</div></div>
    {file.available&&file.analysisStatus==='ready'&&(preview?<div className="version-player"><video controls autoPlay playsInline preload="metadata"
      src={'/admin/libraries/'+lib+'/files/'+file.id+'/content'} onError={()=>setFailed(true)}/>
      {failed&&<p className="callout" role="alert">This browser cannot play the file, or the file is no longer available.</p>}</div>:null)}
    <div className="actions">
      {file.available&&file.analysisStatus==='ready'&&<Button type="button" icon={preview?'close':'play'} label={preview?'Close preview':'Preview'} onClick={()=>{setPreview(!preview);setFailed(false);}}/>}
      {actions}
    </div>
    <details className="version-details" open={open}><summary>Technical details</summary>
      <dl className="facts detail-facts">{facts.map(([name,value])=><div key={name}><dt>{name}</dt><dd>{value?<span className="prose mono">{value}</span>:<span className="unset">Not available</span>}</dd></div>)}
        {file.missing&&file.missingSince>0&&<div><dt>Missing since</dt><dd>{formatDate(file.missingSince)}</dd></div>}</dl>
      {[['Analysis',file.analysisError],['OSHash',file.hashError],['SHA-256',file.shaError]].filter(([,e])=>e).map(([name,e])=><p key={name} className="callout"><strong>{name} error:</strong> {e}</p>)}
    </details>
  </li>;
}

export function FileView({lib,id}){
  const libId=lib.id,{data,error,reload}=useDetail('libraries/'+libId+'/files/'+id);
  const {message,setMessage,working,act}=useActions(reload);
  const [assign,setAssign]=useState(false);
  useEffect(()=>{window.scrollTo(0,0);},[id]);
  const back=listHash(libId);
  if(error)return <Missing error={error} back={back} noun="file"/>;
  if(!data)return <p role="status" className="hint">Loading file …</p>;
  const {file,video}=data,self=catalogHash(libId,'file',id);
  const decide=(s,accept)=>act(()=>request('plugins/suggestions/'+encodeURIComponent(s.plugin)+'/'+s.file,{method:'POST',body:{accept,matchGeneration:s.matchGeneration}}),accept?'Suggestion applied.':'Suggestion dismissed.');
  return <article className="detail" aria-labelledby="detail-title">
    <a className="back" href={back}><Glyph icon="back"/>Videos &amp; files</a>
    <header className="detail-hero file-hero">
      <span className="thumb file large"><Glyph icon="file"/></span>
      <div className="hero-body">
        <p className="eyebrow">File</p>
        <h2 id="detail-title">{fileName(file.relativePath)}</h2>
        <div className="detail-badges">{video?<Badge tone="accent">Version of a video</Badge>:<Badge>No video</Badge>}</div>
        {video?<p>This file is {file.versionLabel?<>the version “{file.versionLabel}” </>:'a version '}of <a href={catalogHash(libId,'video',video.id)}>{video.title}</a>.</p>:
          <><p className="hint">No plugin has created a video for this file yet. You can create one yourself or add the file to an existing video.</p>
          <div className="actions"><Button primary icon="add" label="Create video" href={self+'/new'} onClick={()=>openedFrom(self)}/>
            <Button type="button" icon="video" label="Add to existing video …" onClick={()=>setAssign(true)}/></div></>}
      </div>
    </header>
    <Status message={message}/>
    {data.suggestions.length>0&&<Suggestions items={data.suggestions} working={working} decide={decide} video={!!video}/>}
    <section className="detail-section"><h3>File</h3>
      <ul className="versions"><Version lib={libId} file={file} open/></ul></section>
    {assign&&<AssignDialog lib={libId} file={file} draft={data.draft} onClose={()=>setAssign(false)} onDone={videoId=>{flash('The file is now a version of this video.');location.hash=catalogHash(libId,'video',videoId);}}/>}
  </article>;
}

function AssignDialog({lib,file,draft,onClose,onDone}){
  const [query,setQuery]=useState(draft.title||''),[results,setResults]=useState(null),[selected,setSelected]=useState(''),[labelText,setLabel]=useState(draft.versionLabel||'');
  useEffect(()=>{
    let live=true;
    const timer=setTimeout(()=>request('libraries/'+lib+'/catalog?'+new URLSearchParams({filter:'videos',q:query.trim(),limit:'8'}))
      .then(r=>{if(live)setResults(r.items);}).catch(()=>{if(live)setResults([]);}),200);
    return ()=>{live=false;clearTimeout(timer);};
  },[query]);
  return <ConfirmDialog title="Add to an existing video" wide confirmLabel="Add as version" disabled={!selected} onClose={onClose}
    onConfirm={async()=>{await request('libraries/'+lib+'/files/'+file.id+'/video',{method:'PUT',body:{videoId:selected,versionLabel:labelText.trim()||null}});onDone(selected);}}>
    <p className="hint">{fileName(file.relativePath)} becomes another version of the video you choose. The video keeps its metadata.</p>
    <label className="file-search">Find video<div><Glyph icon="search"/><input type="search" autoFocus value={query} onChange={e=>setQuery(e.target.value)} placeholder="Title or file name"/></div></label>
    <fieldset className="assign-results"><legend className="visually-hidden">Videos</legend>
      {results==null?<p className="hint">Searching …</p>:results.length===0?<p className="hint">No video matches.</p>:results.map(v=>
        <label key={v.id} className={'assign-option'+(selected===v.id?' selected':'')}><input type="radio" name="assign-video" value={v.id} checked={selected===v.id} onChange={()=>setSelected(v.id)}/>
          <Thumb lib={lib} image={v.coverId}/><span><strong>{v.title}</strong><small>{plural(v.versions.length,'version','versions')}{v.locked?' · Locked':''}</small></span></label>)}
    </fieldset>
    <label>Version label<input value={labelText} maxLength={255} onChange={e=>setLabel(e.target.value)} placeholder="For example 1080p or Director’s cut"/></label>
  </ConfirmDialog>;
}
