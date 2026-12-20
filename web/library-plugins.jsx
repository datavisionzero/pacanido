import {MatchingMode,modeName} from './matching-mode.jsx';
import React,{useEffect,useState} from 'react';
import {Action,Badge,Button,Drawer,Section,onSubmit,ask,shortPath} from './actions.jsx';
import {SettingField} from './plugins.jsx';

const FILENAMES='org.pacanido.filenames';
const templates=[['fileName','File name only'],['folderTitle','Folder as title'],['dateTitle','Date and title'],['custom','Custom pattern']];
const plural=(n,one,many)=>n+' '+(n===1?one:many);

/** Reads the file name plugin's settings from its form. */
function readSettings(form,folders){
  const settings={template:form.get('template'),cleanup:form.has('cleanup'),keepYear:form.has('keepYear')};
  if(settings.template==='custom')settings.pattern=form.get('pattern');
  const own={};
  for(const f of folders){
    const template=form.get('folder-'+f.id);
    if(!template)continue;
    own[f.id]={template};
    if(template==='custom')own[f.id].pattern=form.get('folder-pattern-'+f.id);
  }
  if(Object.keys(own).length)settings.folders=own;
  return settings;
}

function TemplateFields({prefix='',value={},inherit=false}){
  const [template,setTemplate]=useState(value.template||(inherit?'':'fileName'));
  return <>
    <label>{inherit?'Template for this folder':'Template'}<select name={prefix?'folder-'+prefix:'template'} value={template} onChange={e=>setTemplate(e.target.value)}>
      {inherit&&<option value="">Same as the library</option>}
      {templates.map(([id,label])=><option key={id} value={id}>{label}</option>)}</select>
      {!inherit&&<small>How the path below the media folder becomes a title and a recording date. Folders never become studios, categories or tags.</small>}</label>
    {template==='custom'&&<label>Pattern<input name={prefix?'folder-pattern-'+prefix:'pattern'} required defaultValue={value.pattern||'**/{date} {title}'}/>
      <small>Folders separated by /, the last part describes the file name. Placeholders: {'{title} {date} {ignore}'}; ** stands for any number of folders.</small></label>}
  </>;
}

function FileNameSettings({lib,state,plugin,api,run,reload,done}){
  const settings=plugin.settings||{};
  const folders=state.folders.filter(f=>f.library===lib.id&&!f.removed);
  const [preview,setPreview]=useState(null),[busy,setBusy]=useState(false),[error,setError]=useState('');
  async function show(form){
    setBusy(true);setError('');
    try{setPreview(await api('libraries/'+lib.id+'/plugins/'+FILENAMES+'/preview','POST',readSettings(new FormData(form),folders)));}
    catch(e){setError(e.message);}finally{setBusy(false);}
  }
  return <form onSubmit={onSubmit((form,element)=>run(async()=>{
    await api('libraries/'+lib.id+'/plugins/'+FILENAMES+'/settings','PUT',readSettings(form,folders));
    await reload();done();
  },'Settings saved.'))}>
    <TemplateFields value={settings}/>
    <fieldset className="options"><legend>Title cleanup</legend>
      <label><input type="checkbox" name="cleanup" defaultChecked={settings.cleanup!==false}/><span>Clean up titles<small>Replaces dots and underscores in names without spaces and removes release markers such as 1080p, BluRay or x264. A leading date becomes the recording date.</small></span></label>
      <label><input type="checkbox" name="keepYear" defaultChecked={settings.keepYear!==false}/><span>Keep the year<small>“Movie 2019 1080p” becomes “Movie (2019)”; otherwise “Movie”.</small></span></label>
    </fieldset>
    {folders.length>1&&<details><summary>Settings for individual media folders</summary>
      {folders.map(f=><fieldset key={f.id} className="plain"><legend className="path" title={f.path}>{shortPath(f.path,state.mediaRoot)}</legend><TemplateFields prefix={f.id} inherit value={settings.folders?.[f.id]||{}}/></fieldset>)}
    </details>}
    {error&&<p className="notice error">{error}</p>}
    {preview&&(preview.length?<div className="preview"><p className="hint" id="preview-caption">Result for {plural(preview.length,'sample file','sample files')}</p>
      <div className="file-table-wrap"><table className="file-table preview-table" aria-describedby="preview-caption">
      <thead><tr><th scope="col">File</th><th scope="col">Title</th><th scope="col">Date</th><th scope="col">Version</th></tr></thead>
      <tbody>{preview.map(row=><tr key={row.file}><th scope="row" className="path">{row.file}</th><td data-label="Title">{row.title}</td>
        <td data-label="Date">{row.recordedOn||''}</td><td data-label="Version">{row.versionLabel||''}</td></tr>)}</tbody></table></div></div>:
      <p className="empty">No files discovered yet. Scan the library to preview the result.</p>)}
    <div className="actions">
      <Button type="button" icon="scan" label="Preview" disabled={busy} onClick={e=>show(e.currentTarget.form)}/>
      <Button primary icon="save" label="Save settings"/></div>
  </form>;
}

function GenericSettings({lib,plugin,api,run,reload,done}){
  if(!plugin.settings.length)return <p className="hint">This source has no settings for individual libraries.</p>;
  return <form onSubmit={onSubmit(form=>{
    const settings={};
    for(const s of plugin.settings){
      if(s.type==='boolean')settings[s.key]=form.has(s.key);
      else if(s.type==='number')settings[s.key]=form.get(s.key)===''?null:Number(form.get(s.key));
      else settings[s.key]=form.get(s.key);
    }
    run(async()=>{await api('libraries/'+lib.id+'/plugins/'+encodeURIComponent(plugin.id)+'/settings','PUT',settings);await reload();done();},'Settings saved.');
  })}>
    {plugin.settings.map(s=><SettingField key={s.key} setting={s}/>)}
    <Button primary icon="save" label="Save settings"/>
  </form>;
}

const observationErrors={
  unsupported:'This service does not support automatic observations.',
  denied:'Check that the server’s own key has Read and Confirm and that the account may report matches.',
  identity_changed:'The share or member changed. Check the connection before enabling again.',
  unreachable:'The service is temporarily unavailable.',
  rate_limited:'The service has limited requests.',
  invalid_response:'The service returned an unexpected response.'
};

export function MatchObservations({lib,plugin,api,run,busy}){
  const [status,setStatus]=useState(null),[error,setError]=useState('');
  const path='libraries/'+lib.id+'/references/'+encodeURIComponent(plugin.id)+'/match-observations';
  useEffect(()=>{
    let current=true,timer;
    async function refresh(){
      try{
        const value=await api(path);
        if(!current)return;
        setStatus(value);setError('');
        if(value.enabled||value.permission==='checking')timer=setTimeout(refresh,10000);
      }catch(e){if(current)setError(e.message);}
    }
    refresh();
    return ()=>{current=false;clearTimeout(timer);};
  },[path,status?.enabled,busy]);
  if(!status)return error?<p className="notice error">{error}</p>:null;
  if(!status.eligible&&!status.enabled)return null;
  const toggle=async()=>{
    if(!status.enabled&&!await ask({title:'Enable automatic observations for '+lib.name+'?',
      body:'Confirm that '+plugin.endpoint+' is your Metashare service. The server will report existing and future applied matches with its own account. Files without a match stay private. You can turn this off at any time.',
      confirm:'Enable observations'}))return;
    run(async()=>setStatus(await api(path,'PUT',status.enabled?{enabled:false}:{enabled:true,endpoint:plugin.endpoint})), '');
  };
  const time=at=>new Date(at*1000).toLocaleString();
  return <Section level={3} title="Metashare match observations">
    <p>Report that a file is present, including probable matches. This counts toward trust without claiming a personal review.
      Only the OSHash and published video and version IDs are reported. Import settings stay the same.</p>
    <p className="hint">Use a dedicated server key with Read and Confirm. Report incorrect matches in Metashare.</p>
    <p><Badge>{status.enabled?'On':'Off'}</Badge> Permission {status.permission.replaceAll('_',' ')}
      {status.checkedAt&&' · '+time(status.checkedAt)}{status.enabled&&' · '+status.pending+' pending'}</p>
    {status.lastAt&&<p>Last batch · {time(status.lastAt)} · {Object.entries(status.results).map(([k,v])=>v+' '+k.replaceAll('_',' ')).join(' · ')}</p>}
    {(error||status.error)&&<p className="notice error">{error||observationErrors[status.error]}{status.retryAt&&' Next attempt at '+time(status.retryAt)+'.'}</p>}
    <div><Button type="button" icon="power" disabled={busy} label={status.enabled?'Turn off observations':'Enable observations…'} onClick={toggle}/></div>
  </Section>;
}

/** The per-library settings of one enabled or addable source. */
function Configure({lib,state,plugin,api,run,reload,busy,notice,close}){
  const filenames=plugin.id===FILENAMES;
  const title='Configure '+plugin.name;
  return <Drawer title={title} busy={busy} notice={notice} close={close} wide={filenames}>
    {filenames?<>
      <p className="hint">Creates a video for every file that no other source recognizes, from its folder and file names. It is part of every library. A later match from a source replaces the video and keeps favorites, ratings, playlists and history.</p>
      <FileNameSettings key={JSON.stringify(plugin.settings)+plugin.enabled} lib={lib} state={state} plugin={plugin} api={api} run={run} reload={reload} done={close}/>
    </>:plugin.remote?<>
      <MatchingMode label="File matching" value={plugin.matchMode} available={plugin.matchingModes} onChange={mode=>run(async()=>{
        await api('plugins/'+encodeURIComponent(plugin.id)+'/libraries/'+lib.id,'PUT',{enabled:true,matchMode:mode});await reload();
      },'File matching saved.')}/>
      <MatchObservations key={plugin.id+plugin.matchMode} {...{lib,plugin,api,run,busy}}/>
      <p className="hint">Changes are saved right away. Connection and collection sync apply to every library. <a href={'#plugins/'+encodeURIComponent(plugin.id)}>Manage source and sync collections</a></p>
    </>:<>
      <Section level={3} title="Settings for this library">
        <GenericSettings lib={lib} plugin={plugin} api={api} run={run} reload={reload} done={close}/>
      </Section>
    </>}
  </Drawer>;
}

export function LibraryPlugins({lib,state,api,run,report,busy,notice}){
  const [data,setData]=useState(null);
  const [configuring,setConfiguring]=useState(null);
  async function load(){try{setData(await api('libraries/'+lib.id+'/plugins'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[lib.id]);
  if(!data)return <p>Loading metadata sources …</p>;
  const enabled=data.plugins.filter(p=>p.enabled&&p.id!==FILENAMES);
  const filenames=data.plugins.find(p=>p.id===FILENAMES);
  const available=data.plugins.filter(p=>!p.enabled&&p.id!==FILENAMES);
  const order=ids=>run(async()=>{await api('libraries/'+lib.id+'/plugins/order','PUT',{plugins:ids});await load();},'Order saved.');
  const toggle=async(p,on)=>{
    if(!on&&p.remote&&!await ask({title:'Disable '+p.name+' for '+lib.name+'?',body:'Its local reference catalog for this library is cleared.',confirm:'Disable',danger:true}))return;
    run(async()=>{await api('plugins/'+encodeURIComponent(p.id)+'/libraries/'+lib.id,'PUT',{enabled:on,matchMode:p.remote?'off':undefined});await load();},on?p.name+' enabled.':p.name+' disabled.');
  };
  const move=(index,step)=>{const ids=enabled.map(p=>p.id);const [item]=ids.splice(index,1);ids.splice(index+step,0,item);order(ids);};
  const configured=configuring&&data.plugins.find(p=>p.id===configuring);
  const configure=p=>{report('');setConfiguring(p.id);};
  const rows=[...enabled,...(filenames?.enabled?[filenames]:[])];
  return <>
    {configured&&<Configure lib={lib} state={state} plugin={configured} api={api} run={run} reload={load} busy={busy} notice={notice}
      close={()=>setConfiguring(null)}/>}
    <Section title="Sources in order of priority" hint="A source replaces metadata from the sources below it. Its match for a video that a source of the same or a higher priority holds is recorded as outranked and tried again when this order changes.">
      {rows.length?<ul className="cards priority-list">
        {rows.map((p,i)=>{
          const last=p.id===FILENAMES;
          return <li key={p.id}><div className="card-main"><strong>{i+1}. {p.name}</strong>
            {last&&<Badge>Built in · always last</Badge>}
            {!p.matches&&<Badge>Reference only</Badge>}{!p.running&&<Badge tone="warn">Not running</Badge>}{!p.supported&&<Badge tone="warn">Profile not supported</Badge>}
            <small>{[plural(p.ownedVideos,'video','videos')+' owned',p.remote&&p.matches&&'File matching: '+modeName(p.matchMode),
              p.matches&&!last&&'Files: '+p.matched+' matched · '+p.unmatched+' without match'+(p.outranked?' · '+p.outranked+' outranked':'')+(p.failed?' · '+p.failed+' failed':''),
              last&&plural(p.matched,'placeholder file','placeholder files')+(p.failed?' · '+p.failed+' failed':''),
              last&&enabled.length>0&&'Waits until the sources above have answered for each file'].filter(Boolean).join(' · ')}</small></div>
            <div className="actions">
              {!last&&enabled.length>1&&<><Action type="button" icon="up" label={'Move '+p.name+' up'} disabled={i===0} onClick={()=>move(i,-1)}/>
                <Action type="button" icon="down" label={'Move '+p.name+' down'} disabled={i===enabled.length-1} onClick={()=>move(i,1)}/></>}
              <Button icon="settings" label="Configure" aria-label={'Configure '+p.name} onClick={()=>configure(p)}/>
              {!last&&<Button icon="power" label="Disable" aria-label={'Disable '+p.name} onClick={()=>toggle(p,false)}/>}</div></li>;
        })}
      </ul>:<p className="empty">Loading sources …</p>}
    </Section>
    <Section title="Sources you can add" className="addable">
      {available.length?<ul className="cards">{available.map(p=><li key={p.id}><div className="card-main"><strong>{p.name}</strong>
        {!p.matches&&<Badge>Reference only</Badge>}{!p.supported&&<Badge tone="warn">Does not support the profile {lib.profileId}</Badge>}{!p.running&&<Badge tone="warn">Not running</Badge>}</div>
        <div className="actions">
          <Button icon="add" label={p.remote?'Enable as reference':'Enable'} aria-label={(p.remote?'Enable as reference ':'Enable ')+p.name} disabled={!p.supported} onClick={()=>toggle(p,true)}/></div></li>)}</ul>:
        <p className="empty">All available sources are enabled.</p>}
      <p className="hint"><a href="#plugins">Connect an API source</a> or <a href="#plugins/catalog">install a plugin</a> to add more.</p>
    </Section>
    {data.unowned>0&&<Section title="Videos without an owner"
      hint="When a source is removed, its videos keep their metadata. Another source can take ownership when it recognizes a file.">
      <p>{plural(data.unowned,'video has','videos have')} no owner.</p>
    </Section>}
  </>;
}
