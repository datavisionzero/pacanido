import {Provenance} from './catalog-references.jsx';
import React,{useEffect,useRef,useState} from 'react';
import {Badge,Button,Glyph,ask} from './actions.jsx';
import {request,flash,takeFlash,catalogHash,listHash,openedFrom,leaveEditor,schemas,kinds,roleLabel,documented,label,toInput,fromInput,plural,duration} from './catalog-model.jsx';
import {Field,RecordPicker,ConfirmDialog,Status,Thumb,useLeaveGuard} from './catalog-controls.jsx';
import {FieldFacts,ProfileSection,Missing} from './catalog-video.jsx';
import {Section} from './catalog-editor.jsx';

const describe={
  people:'Removing the person also removes their credits and clears them as owner of studios. The videos stay.',
  studios:'The videos stay; they just no longer name this studio.',
  categories:'The videos stay in the library. Subcategories must be moved or deleted first.',
  sources:'The videos stay; their source is cleared.',
  genres:'The videos stay; they just lose this genre.',
  tags:'The videos stay; they just lose this tag.'
};

/** A shared record: its fields, what refers to it, and the videos it belongs to. */
export function RecordView({lib,kind,id}){
  const libId=lib.id,k=kinds[kind],path='libraries/'+libId+'/records/'+kind+'/'+id;
  const [data,setData]=useState(null),[error,setError]=useState(null),[videos,setVideos]=useState(null),[remove,setRemove]=useState(false);
  const [logoBusy,setLogoBusy]=useState(false),[logoError,setLogoError]=useState('');
  async function changeLogo(file){
    const revision=data.record.revision;
    if(!file&&!await ask({title:'Remove the studio logo?',confirm:'Remove logo',danger:true}))return;
    setLogoBusy(true);setLogoError('');
    try{
      await request(path+'/logo',{method:file?'PUT':'DELETE',body:file,etag:revision});
      setData(await request(path));
    }catch(e){setLogoError(e.status===412?'This studio changed. Reload before editing its logo.':e.message);}
    finally{setLogoBusy(false);}
  }
  const [message]=useState(()=>{const text=takeFlash();return text?{text}:null;});
  useEffect(()=>{
    let live=true;window.scrollTo(0,0);
    request(path).then(result=>{if(live)setData(result);}).catch(e=>{if(live)setError(e);});
    request('libraries/'+libId+'/catalog?'+new URLSearchParams({record:id,filter:'videos',limit:'12'})).then(result=>{if(live)setVideos(result);}).catch(()=>{if(live)setVideos({items:[],total:0});});
    return ()=>{live=false;};
  },[path]);
  const back=listHash(libId,kind);
  if(error)return <Missing error={error} back={back} noun={k.singular}/>;
  if(!data)return <p role="status" className="hint">Loading {k.singular} …</p>;
  const {record,profile}=data,self=catalogHash(libId,kind,id);
  const link=(target,targetKind)=>target?<a href={catalogHash(libId,targetKind,target.id)}>{target.name}</a>:<span className="unset">Not set</span>;
  return <article className="detail" aria-labelledby="detail-title">
    <a className="back" href={back}><Glyph icon="back"/>{k.plural}</a>
    <header className="detail-hero record-hero">
      {(kind==='people'||kind==='studios')?<Thumb lib={libId} image={record.logoId||record.portraitId} icon={k.icon} large/>:<span className="thumb large symbol"><Glyph icon={k.icon}/></span>}
      <div className="hero-body">
        <p className="eyebrow">{k.singular[0].toUpperCase()+k.singular.slice(1)}{data.parent?' in '+data.parent.name:''}</p>
        <h2 id="detail-title">{record.name}</h2>
        <Provenance lib={libId} kind={kind} id={id}/>
        {record.handle&&<p className="hint">@{record.handle}</p>}
        <div className="detail-badges"><Badge tone={data.videoCount?'accent':'neutral'}>{plural(data.videoCount,'video','videos')}</Badge>
          {data.credits.map(c=><Badge key={c.role}>{roleLabel(profile,c.role)} · {c.count}</Badge>)}</div>
        <div className="actions"><Button primary icon="edit" label="Edit" href={self+'/edit'} onClick={()=>openedFrom(self)}/>
          <Button type="button" danger icon="trash" label="Delete …" onClick={()=>setRemove(true)}/></div>
      </div>
    </header>
    <Status message={message}/>
    {kind==='studios'&&<section className="detail-section"><h3>Studio logo</h3>
      <div className="actions"><label>{record.logoId?'Replace logo':'Upload logo'}
        <input type="file" accept="image/jpeg,image/png,image/webp" disabled={logoBusy}
          onChange={e=>{const file=e.target.files[0];e.target.value='';if(file)changeLogo(file);}}/></label>
        {record.logoId&&<Button type="button" danger disabled={logoBusy} label="Remove logo" onClick={()=>changeLogo()}/>}</div>
      <small>Static JPEG, PNG or WebP up to 16 MiB. Selecting a file saves it immediately.</small>
      {logoError&&<p role="alert" className="notice error">{logoError}</p>}</section>}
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
    {remove&&<ConfirmDialog title={'Delete “'+record.name+'”?'} danger confirmLabel={'Delete '+k.singular} onClose={()=>setRemove(false)}
      onConfirm={async()=>{await request(path,{method:'DELETE',etag:record.revision});flash('“'+record.name+'” was deleted.');location.replace(back);}}>
      <p>{data.videoCount?plural(data.videoCount,'video refers','videos refer')+' to this '+k.singular+'. ':''}{describe[kind]}</p>
      <p>Plugins that know this {k.singular} may add it again with their next result.</p></ConfirmDialog>}
  </article>;
}

function formFrom(kind,record,owner){
  const fields=Object.fromEntries(schemas[kind].filter(d=>d.type!=='person').map(def=>[def.key,def.type==='aliases'?record?.[def.key]||[]:toInput(record?.[def.key])]));
  return {fields,owner:owner?[{id:owner.id,name:owner.name}]:[]};
}

/** Editing or creating a shared record. Every field is saved together; fields left empty are cleared. */
export function RecordEditor({lib,kind,id}){
  const libId=lib.id,k=kinds[kind],creating=!id,path='libraries/'+libId+'/records/'+kind+(id?'/'+id:'');
  const returnTo=creating?listHash(libId,kind):catalogHash(libId,kind,id);
  const [loaded,setLoaded]=useState(null),[loadError,setLoadError]=useState(null),[form,setForm]=useState(null),[parents,setParents]=useState([]),[parentsError,setParentsError]=useState('');
  const [errors,setErrors]=useState({}),[problem,setProblem]=useState(''),[saving,setSaving]=useState(false),[conflict,setConflict]=useState(false),[generation,setGeneration]=useState(0);
  const initial=useRef(''),formElement=useRef(null);
  useEffect(()=>{
    let live=true;window.scrollTo(0,0);
    (creating?request('libraries/'+libId+'/records/'+kind+'?limit=1').then(r=>({profile:r.profile,record:{},children:[]})):request(path)).then(doc=>{
      if(!live)return;
      const next=formFrom(kind,doc.record,doc.owner);
      setLoaded(doc);setForm(next);initial.current=JSON.stringify(next);setErrors({});setProblem('');setConflict(false);
    }).catch(e=>{if(live)setLoadError(e);});
    // Every main category can be a parent; the server returns at most 200 per request, so page through them.
    if(kind==='categories')(async()=>{
      const all=[];
      for(let offset=0;;offset+=200){
        const r=await request('libraries/'+libId+'/records/categories?parent=none&limit=200&offset='+offset);
        all.push(...r.items);
        if(!r.items.length||all.length>=r.total)break;
      }
      return all;
    })().then(all=>{if(live){setParents(all.filter(c=>c.id!==id));setParentsError('');}}).catch(e=>{if(live)setParentsError('The main categories could not be loaded: '+e.message);});
    return ()=>{live=false;};
  },[path,generation]);
  const dirty=!!form&&JSON.stringify(form)!==initial.current;
  const leaving=useLeaveGuard(dirty,'Leave without saving? Your changes to this '+k.singular+' will be lost.');
  if(loadError)return <Missing error={loadError} back={returnTo} noun={k.singular}/>;
  if(!form)return <p role="status" className="hint">Loading …</p>;
  const {profile}=loaded;
  const setField=key=>value=>{setForm(f=>({...f,fields:{...f.fields,[key]:value}}));setErrors(e=>({...e,[key]:undefined}));};
  const field=def=><Field key={def.key} def={def} kind={kind} profile={profile} value={form.fields[def.key]} onChange={setField(def.key)} error={errors[def.key]}/>;
  const defs=group=>schemas[kind].filter(def=>def.group===group);
  const basics=defs('basics'),described=defs('profile').filter(def=>documented(profile,kind,def.key)),others=defs('profile').filter(def=>!documented(profile,kind,def.key));
  const short=def=>['date','integer'].includes(def.type);

  function exit(target=returnTo){leaving.current=true;leaveEditor(target);}
  async function save(event,force=false){
    event?.preventDefault();
    if(saving||(!creating&&!dirty&&!conflict))return;
    const element=formElement.current;
    if(!element.checkValidity()){element.querySelector(':invalid')?.focus();element.reportValidity();return;}
    const body={};
    for(const def of schemas[kind]){
      const value=def.type==='person'?form.owner[0]?.id:fromInput(def,form.fields[def.key]);
      if(value!==undefined)body[def.key]=value;
    }
    setSaving(true);setProblem('');setErrors({});
    try{
      if(creating){
        const result=await request(path,{method:'POST',body});
        leaving.current=true;flash(k.singular[0].toUpperCase()+k.singular.slice(1)+' created.');location.replace(catalogHash(libId,kind,result.id));return;
      }
      const revision=force?(await request(path)).record.revision:loaded.record.revision;
      await request(path,{method:'PUT',body,etag:revision});
      flash('Changes saved.');exit();
    }catch(e){
      setSaving(false);
      if(e.status===412){setConflict(true);window.scrollTo({top:0,behavior:'smooth'});return;}
      if(e.field){
        setErrors({[e.field]:e.message});setProblem('Check the marked field: '+e.message);
        requestAnimationFrame(()=>{const el=document.getElementById('field-'+e.field);(el?.matches('input,select,textarea')?el:el?.querySelector('input,select,textarea'))?.focus();});
      }else setProblem(e.message);
    }
  }
  const nameDef=schemas[kind][0];
  return <form ref={formElement} className="meta-editor record-editor" aria-labelledby="detail-title" onSubmit={save}
    onKeyDown={event=>{if((event.ctrlKey||event.metaKey)&&event.key.toLowerCase()==='s'){event.preventDefault();save();}}}>
    <a className="back" href={returnTo}><Glyph icon="back"/>{creating?k.plural:loaded.record.name}</a>
    <header className="editor-head"><p className="eyebrow">{creating?'New '+k.singular:'Edit '+k.singular}</p>
      <h2 id="detail-title">{form.fields.name.trim()||(creating?'New '+k.singular:'Unnamed')}</h2>
      <p className="hint">{k.plural} are shared by all videos of the library. Changes apply wherever this {k.singular} appears.</p></header>
    {conflict&&<div className="callout conflict" role="alert"><p><strong>This {k.singular} changed while you were editing.</strong> Your changes are not saved yet.</p>
      <div className="actions"><Button type="button" icon="scan" label="Load the newer version" onClick={async()=>{if(await ask({title:'Load the newer version?',body:'Your changes are discarded.',confirm:'Discard and load',danger:true}))setGeneration(g=>g+1);}}/>
        <Button type="button" icon="save" label="Save mine anyway" onClick={()=>save(null,true)}/></div></div>}
    {problem&&<p className="notice error" role="alert">{problem}</p>}
    <Section id="edit-basics" title="Basics">
      {field(nameDef)}
      {basics.filter(d=>d!==nameDef&&!short(d)&&d.type!=='long'&&d.type!=='person'&&d.type!=='parent').map(field)}
      {kind==='categories'&&<label className={'field'+(errors.parentId?' invalid':'')}>{label(profile,kind,'parentId')}
        <select id="field-parentId" value={form.fields.parentId} disabled={loaded.children.length>0} onChange={e=>setField('parentId')(e.target.value)}>
          <option value="">None – a main category</option>{parents.map(p=><option key={p.id} value={p.id}>{p.name}</option>)}
          {loaded.parent&&!parents.some(p=>p.id===loaded.parent.id)&&<option value={loaded.parent.id}>{loaded.parent.name}</option>}</select>
        <small>{loaded.children.length?'This category has subcategories, so it stays a main category.':'Choose a main category to make this a subcategory.'}</small>
        {parentsError&&<small className="field-error" role="alert">{parentsError}</small>}
        {errors.parentId&&<small className="field-error">{errors.parentId}</small>}</label>}
      {kind==='studios'&&<RecordPicker lib={libId} kind="people" id="field-ownerPersonId" label={label(profile,kind,'ownerPersonId')} multiple={false} allowCreate={false}
        value={form.owner} onChange={value=>{setForm(f=>({...f,owner:value}));setErrors(e=>({...e,ownerPersonId:undefined}));}} error={errors.ownerPersonId}
        placeholder="Search people" hint="The person who owns this studio or channel."/>}
      {basics.filter(d=>d.type==='long').map(field)}
      {basics.some(short)&&<div className="field-grid">{basics.filter(short).map(field)}</div>}
    </Section>
    {defs('links').length>0&&<Section id="edit-links" title="Links" hint="Addresses starting with http:// or https://.">{defs('links').map(field)}</Section>}
    {(defs('profile').length>0||defs('identifiers').length>0)&&<Section id="edit-profile" title="Profile fields" hint={'Defined by the profile “'+profile.name+'”.'}>
      {defs('profile').length>0&&(described.length?<div className="field-grid">{described.map(field)}</div>:<p className="hint">The profile describes no extra fields for {k.plural.toLowerCase()}.</p>)}
      {defs('identifiers').length>0&&<div className="field-grid">{defs('identifiers').map(field)}</div>}
      {others.length>0&&<details className="more-fields" open={others.some(def=>form.fields[def.key]!==''||errors[def.key])}>
        <summary>Fields the profile does not describe ({others.length})</summary>
        <p className="hint">Apps may not show these. Use them only when you know what they mean in this library.</p>
        <div className="field-grid">{others.map(field)}</div></details>}
    </Section>}
    <div className="save-bar">
      <span className="save-state" aria-live="polite">{saving?'Saving …':dirty?<Badge tone="warn">Unsaved changes</Badge>:creating?'':'No changes'}</span>
      <div className="actions"><Button type="button" label="Cancel" disabled={saving} onClick={async()=>{if(!dirty||await ask({title:'Discard your changes?',confirm:'Discard changes',danger:true}))exit();}}/>
        <Button primary icon="save" label={creating?'Create '+k.singular:'Save changes'} disabled={saving||(!creating&&!dirty&&!conflict)}/></div>
    </div>
  </form>;
}
