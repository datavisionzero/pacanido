import {ReferencePanel} from './catalog-references.jsx';
import React,{useEffect,useRef,useState} from 'react';
import {Badge,Button,Glyph,ask} from './actions.jsx';
import {request,flash,catalogHash,leaveEditor,schemas,linkKinds,roles,kinds,documented,toInput,fromInput,fileName,plural} from './catalog-model.jsx';
import {Field,RecordPicker,Credits,Thumb,useLeaveGuard} from './catalog-controls.jsx';
import {Missing} from './catalog-video.jsx';

/** Form state from a stored video, or from a file for a new one. */
function formFrom(video,file,draft){
  const fields=Object.fromEntries(schemas.videos.map(def=>[def.key,def.type==='aliases'?video?.fields[def.key]||[]:toInput(video?.fields[def.key])]));
  const links=Object.fromEntries(linkKinds.map(kind=>[kind,[]])),credits=Object.fromEntries(roles.map(role=>[role,[]]));
  for(const a of video?.associations||[]){
    const entry={id:a.recordId,name:a.name,detail:a.parentName?a.parentName+' › '+a.name:undefined};
    if(a.kind==='people')credits[a.role]?.push(entry);else links[a.kind]?.push(entry);
  }
  if(!video){fields.title=draft.title||'';fields.recordedOn=draft.recordedOn||'';}
  return {fields,links,credits,
    source:video?.source?[{id:video.source.id,name:video.source.name}]:[],
    cover:video?.primaryPreviewImageId??null,
    versions:video?Object.fromEntries(video.versions.map(v=>[v.id,v.versionLabel??''])):{[file.id]:draft.versionLabel||''},
    locked:true};
}

/** The request document, and for each association the form section it came from, to place errors. */
function compose(form,creating){
  const fields={};
  for(const def of schemas.videos){const value=fromInput(def,form.fields[def.key]);if(value!==undefined)fields[def.key]=value;}
  const source=form.source[0];
  if(source?.id&&!source.reference)fields.sourceId=source.id;
  const body={fields,locked:form.locked,associations:[]},targets=[];
  if(form.videoReference)body.videoReference=form.videoReference;
  if(source?.reference)body.sourceReference=source.reference;
  if(source?.isNew)body.newSource=source.name;
  for(const kind of linkKinds)for(const e of form.links[kind]){body.associations.push(e.reference?{kind,reference:e.reference}:e.id?{recordId:e.id}:{kind,name:e.name});targets.push(kind);}
  for(const role of roles)form.credits[role].forEach((e,sortOrder)=>{
    body.associations.push(e.reference?{kind:'people',reference:e.reference,role,sortOrder}:e.id?{recordId:e.id,role,sortOrder}:{kind:'people',name:e.name,ref:e.ref,role,sortOrder});targets.push('credits');});
  const versions=Object.entries(form.versions).map(([id,label])=>({id,versionLabel:label.trim()||null}));
  if(creating)body.files=versions;
  else{body.versions=versions;body.primaryPreviewImageId=form.cover;}
  return {body,targets};
}

/** Which form element an error of the server belongs to. */
function place(field,targets,form){
  if(!field)return null;
  const link=/^associations\[(\d+)\]/.exec(field);
  if(link)return targets[Number(link[1])]||'credits';
  const version=/^(?:versions|files)\[(\d+)\]/.exec(field);
  if(version)return 'version-'+Object.keys(form.versions)[Number(version[1])];
  if(field==='newSource'||field==='sourceId')return 'source';
  if(field==='primaryPreviewImageId')return 'cover';
  return field;
}

function Section({id,title,hint,children}){
  return <section className="edit-section" id={id} aria-labelledby={id+'-title'}>
    <div className="edit-section-head"><h3 id={id+'-title'}>{title}</h3>{hint&&<p className="hint">{hint}</p>}</div>
    {children}
  </section>;
}

/**
 * Editing a video's metadata, or creating a video for a file. All fields, links, credits, the cover and the version
 * labels are saved together; the server checks the revision the form was loaded with.
 */
export function VideoEditor({lib,id,fileId}){
  const libId=lib.id,creating=!id,path=creating?'libraries/'+libId+'/files/'+fileId:'libraries/'+libId+'/videos/'+id;
  const returnTo=creating?catalogHash(libId,'file',fileId):catalogHash(libId,'video',id);
  const [loaded,setLoaded]=useState(null),[loadError,setLoadError]=useState(null),[form,setForm]=useState(null),[generation,setGeneration]=useState(0);
  const [errors,setErrors]=useState({}),[problem,setProblem]=useState(''),[saving,setSaving]=useState(false),[conflict,setConflict]=useState(false);
  const initial=useRef(''),formElement=useRef(null);
  useEffect(()=>{
    let live=true;
    request(path).then(doc=>{if(!live)return;
      const next=creating?formFrom(null,doc.file,doc.draft):formFrom(doc);
      setLoaded(doc);setForm(next);initial.current=JSON.stringify(next);setErrors({});setProblem('');setConflict(false);
    }).catch(e=>{if(live)setLoadError(e);});
    return ()=>{live=false;};
  },[path,generation]);
  useEffect(()=>{window.scrollTo(0,0);},[path]);
  const dirty=!!form&&JSON.stringify(form)!==initial.current;
  const leaving=useLeaveGuard(dirty,'Leave without saving? Your changes to this video will be lost.');
  if(loadError)return <Missing error={loadError} back={returnTo} noun={creating?'file':'video'}/>;
  if(!form)return <p role="status" className="hint">Loading {creating?'file':'video'} …</p>;
  if(creating&&loaded.file.videoId)return <div className="empty-page"><h2>This file already belongs to a video</h2>
    <p><a href={catalogHash(libId,'video',loaded.file.videoId)}>Open the video</a></p></div>;
  const profile=loaded.profile;

  const setField=key=>value=>{setForm(f=>({...f,fields:{...f.fields,[key]:value}}));setErrors(e=>({...e,[key]:undefined}));};
  const setPart=(part,key)=>value=>{setForm(f=>({...f,[part]:key?{...f[part],[key]:value}:value}));setErrors(e=>({...e,[key||part]:undefined}));};
  const field=def=><Field key={def.key} def={def} kind="videos" profile={profile} value={form.fields[def.key]} onChange={setField(def.key)} error={errors[def.key]}/>;
  const defs=group=>schemas.videos.filter(def=>def.group===group);
  const described=defs('profile').filter(def=>documented(profile,'videos',def.key));
  const others=defs('profile').filter(def=>!documented(profile,'videos',def.key));

  function exit(){leaving.current=true;leaveEditor(returnTo);}
  async function cancel(){if(!dirty||await ask({title:'Discard your changes to this video?',confirm:'Discard changes',danger:true}))exit();}
  async function save(event,force=false){
    event?.preventDefault();
    // Like the disabled Save button: an unchanged form is not saved, which would lock the video and bump its revision.
    if(saving||(!creating&&!dirty&&!conflict))return;
    const element=formElement.current;
    if(!element.checkValidity()){element.querySelector(':invalid')?.focus();element.reportValidity();return;}
    const {body,targets}=compose(form,creating);
    if(creating)body.files[0].fileRevision=loaded.file.revision;
    setSaving(true);setProblem('');setErrors({});
    try{
      if(creating){
        const result=await request('libraries/'+libId+'/videos',{method:'POST',body});
        leaving.current=true;flash('Video created.');location.replace(catalogHash(libId,'video',result.id));
        return;
      }
      const revision=force?(await request(path)).revision:loaded.revision;
      await request(path,{method:'PUT',body,etag:revision});
      flash(form.locked?'Changes saved. The video is locked.':'Changes saved.');exit();
    }catch(e){
      setSaving(false);
      if(e.status===412&&e.code==='stale_revision'){setConflict(true);window.scrollTo({top:0,behavior:'smooth'});return;}
      const target=place(e.field,targets,form);
      if(target){
        setErrors({[target]:e.message});setProblem('Check the marked field: '+e.message);
        requestAnimationFrame(()=>{const el=document.getElementById('field-'+target);(el?.matches('input,select,textarea')?el:el?.querySelector('input,select,textarea,button'))?.focus();
          el?.scrollIntoView({block:'center',behavior:'smooth'});});
      }else setProblem(e.message);
    }
  }
  const jump=target=>document.getElementById(target)?.scrollIntoView({behavior:'smooth',block:'start'});
  const sections=[['edit-basics','Basics'],['edit-source','Source'],['edit-classification','Classification'],['edit-people','People'],['edit-profile','Profile fields'],
    ...(!creating&&loaded.previewImages.length?[['edit-cover','Cover']]:[]),['edit-versions',creating?'Version':'Versions']];
  const owner=loaded.owner;
  return <form ref={formElement} className="meta-editor" aria-labelledby="detail-title" onSubmit={save}
    onKeyDown={event=>{if((event.ctrlKey||event.metaKey)&&event.key.toLowerCase()==='s'){event.preventDefault();save();}}}>
    <a className="back" href={returnTo}><Glyph icon="back"/>{creating?fileName(loaded.file.relativePath):loaded.fields.title}</a>
    <header className="editor-head">
      <p className="eyebrow">{creating?'New video':'Edit video'}</p>
      <h2 id="detail-title">{form.fields.title.trim()||'Untitled video'}</h2>
      <p className="hint">{creating?'The video is created from this file. It has no owner, so no plugin claims it while it is locked.':
        <>Owner: {owner?owner.name:'none'}. Your edit is a manual correction: the owner stays, and the lock keeps plugins and API keys from overwriting it.</>}</p>
    </header>
    <nav className="section-jump" aria-label="Form sections">{sections.map(([target,name])=><button key={target} type="button" onClick={()=>jump(target)}>{name}</button>)}</nav>
    {conflict&&<div className="callout conflict" role="alert"><p><strong>The video changed while you were editing.</strong> Someone else, or a plugin, saved a newer version. Your changes are not saved yet.</p>
      <div className="actions"><Button type="button" icon="scan" label="Load the newer version" onClick={async()=>{if(await ask({title:'Load the newer version?',body:'Your changes are discarded.',confirm:'Discard and load',danger:true}))setGeneration(g=>g+1);}}/>
        <Button type="button" icon="save" label="Save mine anyway" onClick={()=>save(null,true)}/></div></div>}
    {problem&&<p className="notice error" role="alert">{problem}</p>}

    <ReferencePanel key={generation} lib={libId} form={form} setForm={setForm} file={creating?loaded.file:null} videoId={id} profile={profile}/>
    {form.videoOrigin&&<p className="callout">Draft from {form.videoOrigin} <Button type="button" icon="close" label="Remove source link" onClick={()=>setForm({...form,videoOrigin:null,videoReference:null})}/></p>}
    <Section id="edit-basics" title="Basics">
      {defs('basics').filter(d=>d.type!=='date').map(field)}
      <div className="field-grid">{defs('basics').filter(d=>d.type==='date').map(field)}</div>
    </Section>
    <Section id="edit-source" title="Source" hint="Where the video comes from, such as a platform or a camera, and the address of its original page.">
      <RecordPicker lib={libId} kind="sources" id="field-source" label="Source" multiple={false} value={form.source} onChange={setPart('source')} error={errors.source} placeholder="Search sources or add a new one"/>
      {defs('source').map(field)}
    </Section>
    <Section id="edit-classification" title="Classification" hint="Pick existing entries or type a new name. New entries are created when you save.">
      {linkKinds.map(kind=><RecordPicker key={kind} lib={libId} kind={kind} id={'field-'+kind} label={kinds[kind].plural} value={form.links[kind]}
        onChange={setPart('links',kind)} error={errors[kind]} hint={kind==='categories'?'A new name becomes a main category. Add subcategories on the Categories page.':undefined}/>)}
    </Section>
    <Section id="edit-people" title="People" hint="The order here is the order in which apps list the people.">
      <div id="field-credits"><Credits lib={libId} profile={profile} value={form.credits} onChange={setPart('credits')} error={errors.credits}/></div>
    </Section>
    <Section id="edit-profile" title="Profile fields" hint={'Defined by the profile “'+profile.name+'”.'}>
      {described.length?<div className="field-grid">{described.map(field)}</div>:<p className="hint">The profile describes no extra fields for videos.</p>}
      <div className="field-grid">{defs('identifiers').map(field)}</div>
      {others.length>0&&<details className="more-fields" open={others.some(def=>form.fields[def.key]!==''||errors[def.key])}>
        <summary>Fields the profile does not describe ({others.length})</summary>
        <p className="hint">Apps may not show these. Use them only when you know what they mean in this library.</p>
        <div className="field-grid">{others.map(field)}</div></details>}
    </Section>
    {!creating&&loaded.previewImages.length>0&&<Section id="edit-cover" title="Cover" hint="The image apps show for this video.">
      <fieldset id="field-cover" className="cover-choice"><legend className="visually-hidden">Cover</legend>
        <label className={form.cover===null?'selected':''}><input type="radio" name="cover" checked={form.cover===null} onChange={()=>setPart('cover')(null)}/><span className="thumb"><Glyph icon="image"/></span><span>Automatic</span></label>
        {loaded.previewImages.map(image=><label key={image.id} className={form.cover===image.id?'selected':''}>
          <input type="radio" name="cover" checked={form.cover===image.id} onChange={()=>setPart('cover')(image.id)}/>
          <Thumb lib={libId} image={image.id}/><span>{image.origin==='generated'?'Generated':'Uploaded'}</span></label>)}
      </fieldset>{errors.cover&&<small className="field-error">{errors.cover}</small>}
    </Section>}
    <Section id="edit-versions" title={creating?'Version':'Versions'} hint="A label tells versions of the same video apart, such as 1080p or Director’s cut.">
      <ul className="version-labels">{(creating?[loaded.file]:loaded.versions).map(file=><li key={file.id}>
        <label className={"field"+(errors["version-"+file.id]?" invalid":"")}><span className="field-label">Label for {fileName(file.relativePath)}</span>
          <input id={'field-version-'+file.id} value={form.versions[file.id]} maxLength={255} placeholder="No label"
            onChange={e=>setPart('versions',file.id)(e.target.value)}/>
          <small className="mono">{file.relativePath}</small>
          {errors['version-'+file.id]&&<small className="field-error">{errors['version-'+file.id]}</small>}</label>
      </li>)}</ul>
      {!creating&&<p className="hint">To remove a version or add a file, use the video page.</p>}
    </Section>

    <div className="save-bar">
      <label className="save-lock"><input type="checkbox" checked={form.locked} onChange={e=>setPart('locked')(e.target.checked)}/>
        <span>{creating?'Lock the new video':'Lock after saving'}<small>Plugins and API keys leave a locked video as it is.</small></span></label>
      <span className="save-state" aria-live="polite">{saving?'Saving …':dirty?<><Badge tone="warn">Unsaved changes</Badge></>:creating?'':'No changes'}</span>
      <div className="actions"><Button type="button" label="Cancel" disabled={saving} onClick={cancel}/>
        <Button primary icon="save" label={creating?'Create video':'Save changes'} disabled={saving||(!creating&&!dirty&&!conflict)}/></div>
    </div>
  </form>;
}

export {Section,plural};
