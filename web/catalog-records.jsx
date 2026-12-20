import React,{useEffect,useState} from 'react';
import {Badge,Glyph} from './actions.jsx';
import {request,catalogHash,listHash,schemas,kinds,roleLabel,label,plural,duration} from './catalog-fields.jsx';
import {FieldFacts,ProfileSection,Missing,ShareLink,Thumb} from './catalog-video.jsx';

/** A shared record: its fields, what refers to it, and the videos it belongs to. */
export function RecordView({lib,kind,id}){
  const libId=lib.id,k=kinds[kind],path='libraries/'+libId+'/records/'+kind+'/'+id;
  const [data,setData]=useState(null),[error,setError]=useState(null),[videos,setVideos]=useState(null);
  useEffect(()=>{
    let live=true;window.scrollTo(0,0);
    request(path).then(result=>{if(live)setData(result);}).catch(e=>{if(live)setError(e);});
    request('libraries/'+libId+'/catalog?'+new URLSearchParams({record:id,filter:'videos',limit:'12'})).then(result=>{if(live)setVideos(result);}).catch(()=>{if(live)setVideos({items:[],total:0});});
    return ()=>{live=false;};
  },[path]);
  const back=listHash(libId,kind);
  if(error)return <Missing error={error} back={back} noun={k.singular}/>;
  if(!data)return <p role="status" className="hint">Loading {k.singular} …</p>;
  const {record,profile}=data;
  const link=(target,targetKind)=>target?<a href={catalogHash(libId,targetKind,target.id)}>{target.name}</a>:<span className="unset">Not set</span>;
  return <article className="detail" aria-labelledby="detail-title">
    <a className="back" href={back}><Glyph icon="back"/>{k.plural}</a>
    <header className="detail-hero record-hero">
      {(kind==='people'||kind==='studios')?<Thumb lib={libId} image={record.logoId||record.portraitId} icon={k.icon} large/>:<span className="thumb large symbol"><Glyph icon={k.icon}/></span>}
      <div className="hero-body">
        <p className="eyebrow">{k.singular[0].toUpperCase()+k.singular.slice(1)}{data.parent?' in '+data.parent.name:''}</p>
        <h2 id="detail-title">{record.name}</h2>
        <ShareLink share={data.share}/>
        {record.handle&&<p className="hint">@{record.handle}</p>}
        <div className="detail-badges"><Badge tone={data.videoCount?'accent':'neutral'}>{plural(data.videoCount,'video','videos')}</Badge>
          {data.credits.map(c=><Badge key={c.role}>{roleLabel(profile,c.role)} · {c.count}</Badge>)}</div>
      </div>
    </header>
    {record.description&&<section className="detail-section"><h3>Description</h3><p className="prose">{record.description}</p></section>}
    {schemas[kind].some(d=>d.group==='basics'&&!['name','description'].includes(d.key))&&<section className="detail-section"><h3>Details</h3>
      <FieldFacts profile={profile} kind={kind} values={record} group="basics" skip={['name','description','ownerPersonId','parentId']}/>
      {kind==='studios'&&<dl className="facts detail-facts"><div><dt>{label(profile,kind,'ownerPersonId')}</dt><dd>{link(data.owner,'people')}</dd></div></dl>}
      {kind==='categories'&&<dl className="facts detail-facts"><div><dt>{label(profile,kind,'parentId')}</dt><dd>{data.parent?link(data.parent,'categories'):<span className="unset">None – this is a main category</span>}</dd></div>
        {!data.parent&&<div><dt>Subcategories</dt><dd>{data.children.length?<ul className="chip-links">{data.children.map(c=><li key={c.id}><a href={catalogHash(libId,'categories',c.id)}>{c.name}</a></li>)}</ul>:<span className="unset">None</span>}</dd></div>}</dl>}
      {kind==='people'&&<dl className="facts detail-facts"><div><dt>Owns studios</dt><dd>{data.studios.length?<ul className="chip-links">{data.studios.map(s=><li key={s.id}><a href={catalogHash(libId,'studios',s.id)}>{s.name}</a></li>)}</ul>:<span className="unset">None</span>}</dd></div></dl>}
    </section>}
    {schemas[kind].some(d=>d.group==='links')&&<section className="detail-section"><h3>Links</h3><FieldFacts profile={profile} kind={kind} values={record} group="links"/></section>}
    <ProfileSection profile={profile} kind={kind} values={record}/>
    <section className="detail-section"><h3>Videos <span className="count">{videos?videos.total:''}</span></h3>
      {!videos?<p className="hint">Loading …</p>:videos.items.length?<>
        <ul className="mini-videos">{videos.items.map(v=><li key={v.id}><a href={catalogHash(libId,'video',v.id)}><Thumb lib={libId} image={v.coverId}/>
          <span className="entry-text"><strong>{v.title}</strong><small>{[plural(v.versions.length,'version','versions'),duration(v.durationMs)].filter(Boolean).join(' · ')}</small></span></a></li>)}</ul>
        {videos.total>videos.items.length&&<p><a href={catalogHash(libId)+'?'+new URLSearchParams({record:id})}>Show all {videos.total} videos in the catalog</a></p>}</>:
        <p className="unset">No video refers to this {k.singular}.</p>}</section>
  </article>;
}
