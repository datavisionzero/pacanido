import React,{useEffect,useState} from 'react';
import {Badge,Button,Drawer,Section,formatDate,onSubmit,ask} from './actions.jsx';

const sources={builtin:['accent','Built in'],plugin:['neutral','Plugin'],admin:['ok','Added here']};
/** Names both numbers: the publisher's revision of the file, which sources refer to, and the local revision of this server. */
export function revisionLabel(p){
  return p.publisherRevision!=null?'publisher revision '+p.publisherRevision+' · local revision '+p.revision:'revision '+p.revision;
}
const sourceHint=' Update the metadata sources of the libraries that use it, so that they check their requirements again.';

/** The profile catalog: built-in profiles, profiles of plugins and profiles the administrator adds. */
export function ProfileCatalog({api,run,report,busy,notice}){
  const [profiles,setProfiles]=useState(null),[adding,setAdding]=useState(false);
  function add(value){report('');setAdding(value);}
  async function load(){try{setProfiles(await api('profiles'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[]);
  if(!profiles)return <p>Loading profiles …</p>;
  async function upload(file){
    let body;
    try{body=JSON.parse(await file.text());}catch{throw new Error('The file is not valid JSON.');}
    return api('profiles','POST',body);
  }
  // Closes the drawer before reporting, so that the message shows on the page.
  async function added(result,element){
    element.reset();await load();setAdding(false);
    report(!result.revised?'Profile added with '+revisionLabel(result)+'.'
      :result.changed?'Profile updated to '+revisionLabel(result)+'.'+sourceHint:'The profile is unchanged ('+revisionLabel(result)+').');
  }
  return <Section title="Profiles" hint="A profile names the metadata standard of a library: the labels of its fields, the meaning of custom fields and external IDs, and the codes of coded fields. Each library uses one profile, selected on its Metadata tab."
    actions={<Button primary icon="add" label="Add profile" onClick={()=>add(true)}/>}>
    <ul className="cards">{profiles.map(p=>{
      const [tone,label]=sources[p.source]||['neutral',p.source];
      return <li key={p.id}><div className="card-main"><strong>{p.name}</strong><Badge tone={tone}>{label}</Badge>
        <small><code>{p.id}</code> · {revisionLabel(p)}{p.updatedAt?' · updated '+formatDate(p.updatedAt):''}{p.plugin&&<> · from {p.plugin}</>}</small>
        {p.description&&<small>{p.description}</small>}
        {p.url&&<small className="path">{p.url}</small>}
        <small>{p.libraries.length?'Used by '+p.libraries.map(l=>l.name).join(', '):'Not used by a library'}</small>
        <details><summary>Definition</summary><pre className="definition">{JSON.stringify(p.definition,null,2)}</pre></details></div>
        <div className="actions">
          {p.url&&<Button icon="scan" label="Check for update" onClick={()=>run(async()=>{
            const result=await api('profiles/'+encodeURIComponent(p.id)+'/refresh','POST');await load();
            report(result.changed?'Loaded '+revisionLabel(result)+'.'+sourceHint:'The profile is up to date ('+revisionLabel(result)+').');
          },'')}/>}
          {p.source==='admin'&&!p.libraries.length&&<Button danger icon="trash" label="Remove" onClick={async()=>{
            if(await ask({title:'Remove the profile '+p.name+'?',confirm:'Remove profile',danger:true}))run(async()=>{await api('profiles/'+encodeURIComponent(p.id),'DELETE');await load();},'Profile removed.');
          }}/>}
        </div></li>;
    })}</ul>
    {adding&&<Drawer title="Add profile" busy={busy} notice={notice} close={()=>add(false)}>
      <Section title="From a URL" level={3}>
        <form onSubmit={onSubmit((form,element)=>run(async()=>added(await api('profiles','POST',{url:form.get('url')}),element),''))}>
          <label>Profile address<input name="url" type="url" required placeholder="https://example.org/profiles/archive.json"/>
            <small>pacanido downloads the profile file now and again whenever you check this profile for an update.</small></label>
          <Button primary icon="add" label="Download profile"/>
        </form></Section>
      <Section title="From a file" level={3}>
        <form onSubmit={onSubmit((form,element)=>run(async()=>added(await upload(form.get('file')),element),''))}>
          <label>Profile file<input type="file" name="file" accept=".json,application/json" required/>
            <small>A JSON file with <code>id</code>, <code>name</code>, an optional <code>description</code>, an optional <code>publisherRevision</code> and the <code>definition</code>. Uploading a file with the ID of a profile added here revises it; existing codes and external ID sources keep their meaning, and a publisher revision never goes back.</small></label>
          <Button primary icon="add" label="Upload profile"/>
        </form></Section>
    </Drawer>}
  </Section>;
}
