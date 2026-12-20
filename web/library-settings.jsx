import {LibraryMode} from './metashare.jsx';
import {Button,Duration,Section,ask,onSubmit} from './actions.jsx';
import {FolderPath,folderStatus} from './library.jsx';
import React,{useState} from 'react';
import {FolderBrowser} from './folder-browser.jsx';

export function Folders({state,api,run,lib}){
  const [browsing,setBrowsing]=useState(false),[editing,setEditing]=useState(null);
  const folders=state.folders.filter(f=>f.library===lib.id&&!f.removed);
  const base='libraries/'+lib.id+'/folders';
  return <Section title="Media folders" hint="Pacanido scans these folders and all their subfolders for videos."
    actions={!browsing&&<Button icon="add" label="Add folder" onClick={()=>setBrowsing(true)}/>}>
    {browsing&&<FolderBrowser api={api} root={state.mediaRoot}>{(path,ready)=><>
      <Button primary icon="add" type="button" label="Add this folder" disabled={!ready}
        onClick={()=>run(async()=>{await api(base,'POST',{path});setBrowsing(false);},'Folder added.')}/>
      <Button type="button" label="Cancel" onClick={()=>setBrowsing(false)}/>
    </>}</FolderBrowser>}
    {folders.length?<ul className="cards">{folders.map(f=>{
      const exclusions=JSON.parse(f.exclusions);
      return <li key={f.id}>{editing===f.id?<form onSubmit={onSubmit(data=>run(async()=>{
        await api(base+'/'+f.id,'PUT',{path:data.get('path'),exclude:data.get('exclude').split('\n').map(s=>s.trim()).filter(Boolean)});setEditing(null);
      },'Folder saved.'))}>
        <label>Folder path<input name="path" required defaultValue={f.path}/></label>
        <label>Excluded subdirectories<textarea name="exclude" defaultValue={exclusions.join('\n')}/><small>One path per line, relative to the folder.</small></label>
        <div className="actions"><Button primary icon="save" label="Save folder"/><Button type="button" label="Cancel" onClick={()=>setEditing(null)}/></div>
      </form>:<>
        <div className="card-main"><FolderPath path={f.path} root={state.mediaRoot}/>{folderStatus(f)}
          <small>{exclusions.length?exclusions.length+' excluded '+(exclusions.length===1?'subdirectory':'subdirectories'):'No exclusions'}</small></div>
        <div className="actions"><Button icon="edit" label="Edit" onClick={()=>setEditing(f.id)}/>
          <Button danger icon="trash" label="Remove…" onClick={async()=>{
            if(await ask({title:'Remove this folder from '+lib.name+'?',body:f.path+' is no longer scanned. Files on disk stay untouched.',confirm:'Remove folder',danger:true}))run(()=>api(base+'/'+f.id,'DELETE'),'Folder removed.');
          }}/></div></>}</li>;
    })}</ul>:!browsing&&<p className="empty">No media folders yet.</p>}
  </Section>;
}

export function ScanSettings({api,run,lib}){
  return <Section title="Scanning" hint="How often Pacanido looks for new and changed files, and what it prepares for each video.">
    <form onSubmit={onSubmit(data=>run(()=>api('libraries/'+lib.id+'/processing','PATCH',{
      scanIntervalSeconds:Number(data.get('interval')),sha256:data.has('sha256'),
      generatePreviews:data.has('preview'),generateSprites:data.has('sprites')
    }),'Scan settings saved.'))}>
      <Duration label="Scan every" name="interval" seconds={lib.scanInterval}/>
      <fieldset className="options"><legend>While scanning</legend>
        {Object.entries({sha256:['Compute SHA-256','Slower; gives providers a full-file hash for matching.',lib.sha256],
          preview:['Generate previews','A still image for each video.',lib.previewEnabled],
          sprites:['Generate sprite sheets','Thumbnails shown while seeking.',lib.spritesEnabled]}).map(([name,[label,hint,value]])=>
          <label key={name}><input type="checkbox" name={name} defaultChecked={Boolean(value)}/><span>{label}<small>{hint}</small></span></label>)}
      </fieldset>
      <Button primary icon="save" label="Save scan settings"/>
    </form>
  </Section>;
}

export function GeneralSettings({api,run,lib,busy}){
  return <>
    <Section title="Library">
      <form onSubmit={onSubmit(data=>run(()=>api('libraries/'+lib.id+'/processing','PATCH',{name:data.get('name')}),'Name saved.'))}>
        <label>Display name<input name="name" required defaultValue={lib.name}/></label><Button primary icon="save" label="Save name"/>
      </form>
      <dl className="facts library-id"><div><dt>Library ID</dt><dd><code>{lib.id}</code></dd></div></dl>
    </Section>
    <LibraryMode key={lib.id} lib={lib} api={api} run={run} busy={busy}/>
    <Section danger title="Delete library" hint={'Removes the library and its '+lib.videoCount+' catalog videos. Original media files stay on disk.'}>
      <div><Button danger icon="trash" label="Delete library…" onClick={async()=>{
        if(await ask({title:'Delete '+lib.name+'?',body:'Removes the library with its '+lib.discovered+' files and '+lib.videoCount+' catalog videos. Original media files stay on disk.',confirm:'Delete library',danger:true}))
          run(async()=>{await api('libraries/'+lib.id+'?confirm=true','DELETE');location.hash='libraries';},'');
      }}/></div>
    </Section>
  </>;
}

/** The profile selection of a library. */
export function LibraryProfile({lib,state,api,run}){
  const profile=state.profiles.find(p=>p.id===lib.profileId);
  return <Section title="Profile" hint="The metadata standard of this library. It decides which fields videos have and which sources fit.">
    <form key={lib.profileId} className="profile-form" onSubmit={onSubmit(form=>run(()=>api('libraries/'+lib.id+'/profile','PUT',{profileId:form.get('profile')}),'Profile selected.'))}>
      <label>Metadata standard<select name="profile" defaultValue={lib.profileId}>{state.profiles.map(p=><option key={p.id} value={p.id}>{p.name} ({p.id})</option>)}
        {!profile&&<option value={lib.profileId}>{lib.profileId}</option>}</select>
        <small>The profile can change while no record uses custom fields, coded fields or external IDs. Titles, dates, studios, tags and the other standard fields keep their meaning. <a href="#system/profiles">Manage profiles</a></small></label>
      <Button icon="save" label="Save profile"/>
    </form>
  </Section>;
}
