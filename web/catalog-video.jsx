import React,{useEffect,useState} from 'react';
import {Badge,Button,Glyph,formatDate} from './actions.jsx';
import {request,catalogHash,listHash,schemas,linkKinds,roles,kinds,label,roleLabel,codeTable,codeMeaning,documented,
  duration,size,day,fileName,plural} from './catalog-fields.jsx';

/** Thumbnail of a stored preview image, with a symbol when there is none or it cannot be loaded. */
export function Thumb({lib,image,icon='video',large=false}){
  const [failed,setFailed]=useState(false);
  useEffect(()=>{setFailed(false);},[image]);
  return <span className={'thumb'+(large?' large':'')}>{image&&!failed?
    <img src={'/admin/libraries/'+lib+'/previews/'+image+'?size='+(large?1280:320)} alt="" loading="lazy" onError={()=>setFailed(true)}/>:<Glyph icon={icon}/>}</span>;
}

const shareStates={current:'Up to date',incoming:'Waiting for the published record',dependency:'Waiting for a referenced record',blocked:'Could not be applied',
  ambiguous:'Ambiguous on the share',missing:'Currently unavailable on the share',archived:'Archived on the share'};
/** The record's ID on the library's share and how far the server got with it, when the server reports it. */
export function ShareLink({share}){
  if(!share)return null;
  return <p className="hint path">Share record {share.remoteId} · {shareStates[share.state]||share.state}
    {share.checkedAt?' · Last read '+formatDate(share.checkedAt):''}</p>;
}

/** Marks a video the file name plugin created and a match the source calls probable. */
export function MatchBadges({entry}){
  return <>{entry.generated&&<Badge tone="accent">Placeholder</Badge>}{entry.matchConfidence==='probable'&&<Badge tone="warn">Probable match</Badge>}</>;
}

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

/** Loads a detail document. */
function useDetail(path){
  const [data,setData]=useState(null),[error,setError]=useState(null);
  useEffect(()=>{
    let live=true;
    request(path).then(result=>{if(live){setData(result);setError(null);}}).catch(e=>{if(live)setError(e);});
    return ()=>{live=false;};
  },[path]);
  return {data,error};
}

export function Missing({error,back,noun}){
  return <div className="empty-page"><h2>{error.status===404?'This '+noun+' no longer exists':noun[0].toUpperCase()+noun.slice(1)+' could not be loaded'}</h2>
    <p>{error.status===404?'It may have been removed or merged.':error.message} <a href={back}>Back to the catalog</a></p></div>;
}

export function VideoView({lib,id}){
  const libId=lib.id,path='libraries/'+libId+'/videos/'+id;
  const {data:video,error}=useDetail(path);
  useEffect(()=>{window.scrollTo(0,0);},[id]);
  const back=listHash(libId);
  if(error)return <Missing error={error} back={back} noun="video"/>;
  if(!video)return <p role="status" className="hint">Loading video …</p>;
  const {fields,profile}=video;
  const linked=kind=>video.associations.filter(a=>a.kind===kind);
  const cover=video.primaryPreviewImageId||video.previewImages[0]?.id;
  const playable=video.versions.filter(v=>v.available&&v.analysisStatus==='ready').length;
  return <article className="detail" aria-labelledby="detail-title">
    <a className="back" href={back}><Glyph icon="back"/>Videos &amp; files</a>
    <header className="detail-hero">
      <Thumb lib={libId} image={cover} large/>
      <div className="hero-body">
        <p className="eyebrow">Video</p>
        <h2 id="detail-title">{fields.title}</h2>
        <ShareLink share={video.share}/>
        <div className="detail-badges">
          <Badge tone={video.owner?'neutral':'warn'}>{video.owner?'Owner: '+video.owner.name+(video.owner.kind==='key'?' (API key)':''):'No owner'}</Badge>
          <MatchBadges entry={video}/>
          {video.matchConfidence==='exact'&&<Badge tone="ok">Exact match</Badge>}
          <Badge tone={playable?'ok':'warn'}>{playable?plural(playable,'playable version','playable versions'):'Not playable'}</Badge>
        </div>
        <p className="hint">{video.generated?'A placeholder: no source has recognized this file yet, so the title comes from its name. A later match replaces the metadata and keeps favorites, ratings, playlists and history. See under Versions what each source answered.':
          video.matchConfidence==='probable'?'The source calls this match probable. It is marked until the source confirms it as exact.':
          'Metadata comes from the owner and is not edited here.'}</p>
      </div>
    </header>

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
      {video.versions.length?<ul className="versions">{video.versions.map(file=><Version key={file.id} lib={libId} file={file}/>)}</ul>:
        <p className="unset">This video has no file.</p>}</section>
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

const matchStates={applied:'Matched',none:'No match',failed:'Failed',outranked:'Outranked'};
const matchTones={applied:'ok',failed:'warn',outranked:'accent'};
const hashErrors={file_too_small:'The file is smaller than 131,072 bytes, so it has no OSHash. Sources that match by hash cannot recognize it.'};

/** What each source of the library answered for a file, in the library's order. It shows why a file is still a placeholder. */
export function Matches({file}){
  const matches=file.matches||[];
  return <div className="version-matches">
    <h4>Sources</h4>
    {file.hashError&&<p className="callout">{hashErrors[file.hashError]||'No OSHash: '+file.hashError}</p>}
    {!file.oshash&&!file.hashError&&<p className="hint">The OSHash is not calculated yet. Sources that match by hash answer after that.</p>}
    {matches.length?<ul className="plain-list">{matches.map(m=><li key={m.plugin}>
      <strong>{m.pluginName}</strong> <Badge tone={matchTones[m.state]||'neutral'}>{matchStates[m.state]||m.state}{m.state==='applied'&&m.confidence?' · '+m.confidence:''}</Badge>
      {m.state==='outranked'&&<small> A source of the same or a higher priority holds the video. Tried again when the order changes.</small>}
      {m.error&&<small> {m.error}</small>}
      {m.at>0&&<small> · {formatDate(m.at)}</small>}</li>)}</ul>:
      <p className="hint">No source has answered for this file yet.</p>}
  </div>;
}

function track(stream){return [stream.language||'Unknown language',stream.codec,stream.title,stream.isDefault&&'default',stream.forced&&'forced'].filter(Boolean).join(' · ');}

/** One file: what it is, where it lies and whether it plays, with a preview and its technical details. */
function Version({lib,file,open=false}){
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
    </div>
    <Matches file={file}/>
    <details className="version-details" open={open}><summary>Technical details</summary>
      <dl className="facts detail-facts">{facts.map(([name,value])=><div key={name}><dt>{name}</dt><dd>{value?<span className="prose mono">{value}</span>:<span className="unset">Not available</span>}</dd></div>)}
        {file.missing&&file.missingSince>0&&<div><dt>Missing since</dt><dd>{formatDate(file.missingSince)}</dd></div>}</dl>
      {[['Analysis',file.analysisError],['OSHash',file.hashError],['SHA-256',file.shaError]].filter(([,e])=>e).map(([name,e])=><p key={name} className="callout"><strong>{name} error:</strong> {e}</p>)}
    </details>
  </li>;
}

export function FileView({lib,id}){
  const libId=lib.id,{data,error}=useDetail('libraries/'+libId+'/files/'+id);
  useEffect(()=>{window.scrollTo(0,0);},[id]);
  const back=listHash(libId);
  if(error)return <Missing error={error} back={back} noun="file"/>;
  if(!data)return <p role="status" className="hint">Loading file …</p>;
  const {file,video}=data;
  return <article className="detail" aria-labelledby="detail-title">
    <a className="back" href={back}><Glyph icon="back"/>Videos &amp; files</a>
    <header className="detail-hero file-hero">
      <span className="thumb file large"><Glyph icon="file"/></span>
      <div className="hero-body">
        <p className="eyebrow">File</p>
        <h2 id="detail-title">{fileName(file.relativePath)}</h2>
        <div className="detail-badges">{video?<Badge tone="accent">Version of a video</Badge>:<Badge>No video</Badge>}</div>
        {video?<p>This file is {file.versionLabel?<>the version “{file.versionLabel}” </>:'a version '}of <a href={catalogHash(libId,'video',video.id)}>{video.title}</a>.</p>:
          <p className="hint">This file has no video yet. The file name plugin creates one once every other source of the library has answered. See below what each source answered.</p>}
      </div>
    </header>
    <section className="detail-section"><h3>File</h3>
      <ul className="versions"><Version lib={libId} file={file} open/></ul></section>
  </article>;
}
