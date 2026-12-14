import React,{useEffect,useState} from 'react';
import {Badge,Button,formatDate,onSubmit,ask} from './actions.jsx';

const sources={builtin:['accent','Built in'],plugin:['neutral','Plugin'],admin:['ok','Added here']};

/** The profile catalog: built-in profiles, profiles of plugins and profiles the administrator adds. */
export function ProfileCatalog({api,run,report}){
  const [profiles,setProfiles]=useState(null);
  async function load(){try{setProfiles(await api('profiles'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[]);
  if(!profiles)return <p>Loading profiles …</p>;
  async function upload(file){
    let body;
    try{body=JSON.parse(await file.text());}catch{throw new Error('The file is not valid JSON.');}
    return api('profiles','POST',body);
  }
  return <>
    <p className="hint">A profile names the metadata standard of a library: the labels of its fields, the meaning of custom fields and external IDs, and the codes of coded fields. Each library uses one profile, selected in its settings.</p>
    <ul className="cards">{profiles.map(p=>{
      const [tone,label]=sources[p.source]||['neutral',p.source];
      return <li key={p.id}><div className="card-main"><strong>{p.name}</strong><Badge tone={tone}>{label}</Badge>
        <small><code>{p.id}</code> · revision {p.revision}{p.updatedAt?' · updated '+formatDate(p.updatedAt):''}{p.plugin&&<> · from {p.plugin}</>}</small>
        {p.description&&<small>{p.description}</small>}
        {p.url&&<small className="path">{p.url}</small>}
        <small>{p.libraries.length?'Used by '+p.libraries.map(l=>l.name).join(', '):'Not used by a library'}</small>
        <details><summary>Definition</summary><pre className="definition">{JSON.stringify(p.definition,null,2)}</pre></details></div>
        <div className="actions">
          {p.url&&<Button icon="scan" label="Check for update" onClick={()=>run(async()=>{
            const result=await api('profiles/'+encodeURIComponent(p.id)+'/refresh','POST');await load();
            report(result.changed?'Revision '+result.revision+' loaded.':'The profile is up to date.');
          },'')}/>}
          {p.source==='admin'&&!p.libraries.length&&<Button danger icon="trash" label="Remove" onClick={async()=>{
            if(await ask({title:'Remove the profile '+p.name+'?',confirm:'Remove profile',danger:true}))run(async()=>{await api('profiles/'+encodeURIComponent(p.id),'DELETE');await load();},'Profile removed.');
          }}/>}
        </div></li>;
    })}</ul>
    <section className="group"><h2>Add from a URL</h2>
      <form onSubmit={onSubmit((form,element)=>run(async()=>{
        const result=await api('profiles','POST',{url:form.get('url')});element.reset();await load();
        report((result.revised?'Profile updated to revision ':'Profile added, revision ')+result.revision+'.');
      },''))}>
        <label>Profile address<input name="url" type="url" required placeholder="https://example.org/profiles/archive.json"/>
          <small>pacanido downloads the profile file now and again whenever you check this profile for an update.</small></label>
        <Button primary icon="add" label="Download profile"/>
      </form></section>
    <section className="group"><h2>Upload a file</h2>
      <form onSubmit={onSubmit((form,element)=>run(async()=>{
        const result=await upload(form.get('file'));element.reset();await load();
        report((result.revised?'Profile updated to revision ':'Profile added, revision ')+result.revision+'.');
      },''))}>
        <label>Profile file<input type="file" name="file" accept=".json,application/json" required/>
          <small>A JSON file with <code>id</code>, <code>name</code>, an optional <code>description</code> and the <code>definition</code>. Uploading a file with the ID of a profile added here revises it; existing codes and external ID sources keep their meaning.</small></label>
        <Button primary icon="add" label="Upload profile"/>
      </form></section>
  </>;
}

/** The profile selection of a library. */
export function LibraryProfile({lib,state,api,run}){
  return <section className="group"><h2>Profile</h2>
    <form key={lib.profileId} onSubmit={onSubmit(form=>run(()=>api('libraries/'+lib.id+'/profile','PUT',{profileId:form.get('profile')}),'Profile selected.'))}>
      <label>Metadata standard<select name="profile" defaultValue={lib.profileId}>{state.profiles.map(p=><option key={p.id} value={p.id}>{p.name} ({p.id})</option>)}</select>
        <small>The profile can change while no record uses custom fields, coded fields or external IDs. Titles, dates, studios, tags and the other standard fields keep their meaning. <a href="#plugins/profiles">Manage profiles</a></small></label>
      <Button primary icon="save" label="Save profile"/>
    </form></section>;
}
