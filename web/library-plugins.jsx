import {MatchingMode} from './matching-mode.jsx';
import React,{useEffect,useState} from 'react';
import {Action,Badge,Button,Drawer,onSubmit,ask} from './actions.jsx';
import {SettingField,SourceFields} from './plugins.jsx';

const FILENAMES='org.pacanido.filenames';
const templates=[['fileName','File name only'],['studioTitle','Studio / title'],['folderTitle','Folder as title'],
  ['categories','Category / subcategory / title'],['dateTitle','Date and title'],['custom','Custom pattern']];
const plural=(n,one,many)=>n+' '+(n===1?one:many);

/** Reads the file name plugin's settings from its form. */
function readSettings(form,folders){
  const settings={template:form.get('template'),cleanup:form.has('cleanup'),keepYear:form.has('keepYear'),
    combineVersions:form.has('combineVersions'),extraFolders:form.get('extraFolders')};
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
      {!inherit&&<small>How the path below the media folder becomes fields. Paths that do not fit receive at least a title.</small>}</label>
    {template==='custom'&&<label>Pattern<input name={prefix?'folder-pattern-'+prefix:'pattern'} required defaultValue={value.pattern||'{studio}/**/{title}'}/>
      <small>Folders separated by /, the last part describes the file name. Placeholders: {'{studio} {title} {category} {subcategory} {date} {tag} {ignore}'}; ** stands for any number of folders.</small></label>}
  </>;
}

function FileNameSettings({lib,state,plugin,api,run,reload}){
  const settings=plugin.settings||{};
  const folders=state.folders.filter(f=>f.library===lib.id&&!f.removed);
  const [preview,setPreview]=useState(null),[busy,setBusy]=useState(false),[error,setError]=useState('');
  async function show(form){
    setBusy(true);setError('');
    try{setPreview(await api('libraries/'+lib.id+'/plugins/'+FILENAMES+'/preview','POST',readSettings(new FormData(form),folders)));}
    catch(e){setError(e.message);}finally{setBusy(false);}
  }
  return <form onSubmit={onSubmit((form,element)=>run(async()=>{
    const values=readSettings(form,folders);
    const save=()=>api('libraries/'+lib.id+'/plugins/'+FILENAMES+'/settings','PUT',values);
    if(plugin.enabled)await save();
    else{
      // Settings can only be saved for an enabled plugin, so check them first and disable the plugin again if saving fails.
      await api('libraries/'+lib.id+'/plugins/'+FILENAMES+'/preview','POST',values);
      await api('plugins/'+FILENAMES+'/libraries/'+lib.id,'PUT',{enabled:true});
      try{await save();}
      catch(e){await api('plugins/'+FILENAMES+'/libraries/'+lib.id,'PUT',{enabled:false}).catch(()=>{});throw e;}
    }
    await reload();
  },plugin.enabled?'Settings saved.':'File name plugin enabled.'))}>
    <TemplateFields value={settings}/>
    <fieldset className="options"><legend>Title cleanup</legend>
      <label><input type="checkbox" name="cleanup" defaultChecked={settings.cleanup!==false}/><span>Clean up titles<small>Replaces dots and underscores in names without spaces and removes release markers such as 1080p, BluRay or x264. A leading date becomes the recording date.</small></span></label>
      <label><input type="checkbox" name="keepYear" defaultChecked={settings.keepYear!==false}/><span>Keep the year<small>“Movie 2019 1080p” becomes “Movie (2019)”; otherwise “Movie”.</small></span></label>
      <label><input type="checkbox" name="combineVersions" defaultChecked={settings.combineVersions!==false}/><span>Combine versions<small>Files in one folder with the same cleaned title become one video. The removed markers, such as 1080p or Extended, label the versions.</small></span></label>
    </fieldset>
    <label>Further folders<select name="extraFolders" defaultValue={settings.extraFolders||'ignore'}><option value="ignore">Ignore</option><option value="tags">Add as tags</option></select>
      <small>Folder levels that the template does not use.</small></label>
    {folders.length>1&&<details><summary>Settings for individual media folders</summary>
      {folders.map(f=><fieldset key={f.id} className="plain"><legend className="path">{f.path}</legend><TemplateFields prefix={f.id} inherit value={settings.folders?.[f.id]||{}}/></fieldset>)}
    </details>}
    {error&&<p className="notice error">{error}</p>}
    {preview&&(preview.length?<div className="file-table-wrap"><table className="file-table"><caption className="hint">Result for {plural(preview.length,'sample file','sample files')}</caption>
      <thead><tr><th scope="col">File</th><th scope="col">Title</th><th scope="col">Studio / categories</th><th scope="col">Date</th><th scope="col">Version</th></tr></thead>
      <tbody>{preview.map(row=><tr key={row.file}><td className="path">{row.file}</td><td>{row.title}</td>
        <td>{[row.studio,...row.categories].filter(Boolean).join(' · ')}{row.tags.length>0&&<small> · Tags: {row.tags.join(', ')}</small>}</td>
        <td>{row.recordedOn||''}</td><td>{row.versionLabel||''}</td></tr>)}</tbody></table></div>:
      <p className="empty">No files discovered yet. Scan the library to preview the result.</p>)}
    <div className="actions">
      <Button type="button" icon="scan" label="Preview" disabled={busy} onClick={e=>show(e.currentTarget.form)}/>
      <Button primary icon="save" label={plugin.enabled?'Save settings':'Enable with these settings'}/></div>
  </form>;
}

function GenericSettings({lib,plugin,api,run,reload}){
  if(!plugin.settings.length)return <p className="hint">This source has no settings for individual libraries.</p>;
  return <form onSubmit={onSubmit(form=>{
    const settings={};
    for(const s of plugin.settings){
      if(s.type==='boolean')settings[s.key]=form.has(s.key);
      else if(s.type==='number')settings[s.key]=form.get(s.key)===''?null:Number(form.get(s.key));
      else settings[s.key]=form.get(s.key);
    }
    run(async()=>{await api('libraries/'+lib.id+'/plugins/'+encodeURIComponent(plugin.id)+'/settings','PUT',settings);await reload();},'Settings saved.');
  })}>
    {plugin.settings.map(s=><SettingField key={s.key} setting={s}/>)}
    <Button primary icon="save" label="Save settings"/>
  </form>;
}

function SwitchToApi({lib,plugin,plugins,busy,notice,close,submit}){
  const [id,setId]=useState('');
  const sources=plugins.filter(p=>p.remote);
  const target=sources.find(p=>p.id===id);
  const reason=p=>!p.running?'Not running':!p.supported?'Incompatible profile':
    !p.matchingModes.includes('remote')?'No remote lookup':'';
  if(plugin.suggestions>0)return <Drawer title="Switch to API" busy={busy} notice={notice} close={close}>
    <p>{plugin.name} has {plural(plugin.suggestions,'open suggestion','open suggestions')} in {lib.name}.
      Accept or dismiss them before switching this library.</p>
    <div><Button primary icon="next" label="Review suggestions" href="#plugins/suggestions"/></div>
  </Drawer>;
  return <Drawer title="Switch to API" busy={busy} notice={notice} close={close}>
    <p>Replace <strong>{plugin.name}</strong> in <strong>{lib.name}</strong> at the same priority.
      The plugin stays installed and other libraries keep their settings.
      {' '}The service must support the <a href={'#libraries/'+lib.id+'/general'}>{lib.profileId} profile</a>.</p>
    <form onSubmit={onSubmit(form=>submit(target?{sourceId:target.id,autoApply:target.autoApply}:{
      endpoint:form.get('endpoint'),apiKey:form.get('apiKey'),name:form.get('name'),autoApply:form.has('autoApply')
    }))}>
      {sources.length>0&&<label>API source
        <select value={id} onChange={event=>setId(event.target.value)}>
          <option value="">Connect a new API source</option>
          {sources.map(p=><option key={p.id} value={p.id} disabled={!!reason(p)}>
            {p.name} · {p.endpoint}{reason(p)&&' · '+reason(p)}
          </option>)}
        </select>
      </label>}
      {target?<p className="callout">{target.autoApply?'This connection imports exact matches automatically.':'This connection sends all matches to Suggestions for review.'}
        {' '}<a href={'#plugins/'+encodeURIComponent(target.id)}>Manage connection</a></p>:<>
        <SourceFields/>
        <label><input type="checkbox" name="autoApply" defaultChecked={plugin.autoApply}/><span>Import exact matches automatically
          <small>Starts with the plugin’s setting. Leave unchecked to review all matches under Suggestions.</small></span></label>
      </>}
      <p className="hint">Remote lookup sends supported file hashes to the service. Accepted matches can replace existing metadata.
        Locked videos and unmatched videos keep their metadata.</p>
      {plugin.settings.length>0&&<p className="hint">Switching clears the plugin’s settings for this library.</p>}
      <div className="actions">
        <Button primary icon="next" label="Verify and switch" disabled={busy}/>
        <Button type="button" label="Cancel" disabled={busy} onClick={close}/>
      </div>
    </form>
  </Drawer>;
}

export function LibraryPlugins({lib,state,api,run,report,busy,notice}){
  const [data,setData]=useState(null);
  const [switching,setSwitching]=useState(null);
  async function load(){try{setData(await api('libraries/'+lib.id+'/plugins'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[lib.id]);
  if(!data)return <p>Loading metadata sources …</p>;
  const enabled=data.plugins.filter(p=>p.enabled&&p.id!==FILENAMES);
  const filenames=data.plugins.find(p=>p.id===FILENAMES);
  const available=data.plugins.filter(p=>!p.enabled&&p.id!==FILENAMES);
  const order=ids=>run(async()=>{await api('libraries/'+lib.id+'/plugins/order','PUT',{plugins:ids});await load();},'Order saved.');
  const toggle=async(p,on,matchMode=p.remote?'off':undefined)=>{
    if(!on&&p.remote&&!await ask({title:'Disable '+p.name+' for '+lib.name+'?',body:'Its local reference catalog for this library is cleared.',confirm:'Disable',danger:true}))return;
    run(async()=>{await api('plugins/'+encodeURIComponent(p.id)+'/libraries/'+lib.id,'PUT',{enabled:on,matchMode});await load();},on?p.name+' enabled.':p.name+' disabled.');
  };
  const move=(index,step)=>{const ids=enabled.map(p=>p.id);const [item]=ids.splice(index,1);ids.splice(index+step,0,item);order(ids);};
  const owners=[...enabled.filter(p=>p.matches),...(filenames?.enabled?[filenames]:[])];
  return <>
    {switching&&<SwitchToApi lib={lib} plugin={switching} plugins={data.plugins} busy={busy} notice={notice}
      close={()=>setSwitching(null)} submit={body=>run(async()=>{
        await api('libraries/'+lib.id+'/plugins/'+encodeURIComponent(switching.id)+'/switch-to-api','POST',body);
        setSwitching(null);await load();
      },'Switched to API. Matching runs in the background.')}/>}
    <section className="group"><h2>Sources in order of priority</h2>
      <p className="hint">Higher-priority sources can replace metadata from lower-priority sources. Locked videos and videos owned by an API key require review.</p>
      {enabled.length||filenames?.enabled?<ul className="cards">
        {enabled.map((p,i)=><li key={p.id}><div className="card-main"><strong>{i+1}. {p.name}</strong>
          {!p.matches&&<Badge>Reference only</Badge>}{!p.running&&<Badge tone="warn">Not running</Badge>}{!p.supported&&<Badge tone="warn">Profile not supported</Badge>}
          <small>{plural(p.ownedVideos,'video','videos')} owned</small>
          {p.remote?<><MatchingMode label="File matching" value={p.matchMode} available={p.matchingModes} onChange={mode=>toggle(p,true,mode)}/>
            <a href={'#plugins/'+encodeURIComponent(p.id)}>Manage source and sync collections</a></>:
          <details><summary>Settings for this library</summary><GenericSettings lib={lib} plugin={p} api={api} run={run} reload={load}/></details>}</div>
          <div className="actions">
            {!p.remote&&<Button icon="next" label="Switch to API…" onClick={()=>{report('');setSwitching(p);}}/>}
            <Action type="button" icon="up" label={'Move '+p.name+' up'} disabled={i===0} onClick={()=>move(i,-1)}/>
            <Action type="button" icon="down" label={'Move '+p.name+' down'} disabled={i===enabled.length-1} onClick={()=>move(i,1)}/>
            <Button icon="power" label="Disable" onClick={()=>toggle(p,false)}/></div></li>)}
        {filenames?.enabled&&<li><div className="card-main"><strong>{enabled.length+1}. {filenames.name}</strong><Badge>Built in · always last</Badge>
          <small>{plural(filenames.ownedVideos,'video','videos')} owned. Waits until the sources above have answered for each file.</small></div>
          <div className="actions"><Button icon="power" label="Disable" onClick={()=>toggle(filenames,false)}/></div></li>}
      </ul>:<p className="empty">No source is enabled. You can still assign files in the editor.</p>}
    </section>
    {filenames&&<section className="group"><h2>{filenames.name}</h2>
      <p className="hint">Creates a video for every file that no other source recognizes, from its folder and file names. It writes standard fields only and suits every profile.</p>
      <FileNameSettings key={JSON.stringify(filenames.settings)+filenames.enabled} lib={lib} state={state} plugin={filenames} api={api} run={run} reload={load}/>
    </section>}
    <section className="group"><h2>Available sources</h2><p><a href="#plugins">Connect an API source</a> or <a href="#plugins/packages">install a plugin</a></p>
      {available.length?<ul className="cards">{available.map(p=><li key={p.id}><div className="card-main"><strong>{p.name}</strong>
        {!p.matches&&<Badge>Reference only</Badge>}{!p.supported&&<Badge tone="warn">Does not support the profile {lib.profileId}</Badge>}{!p.running&&<Badge tone="warn">Not running</Badge>}</div>
        <div className="actions"><Button icon="add" label={p.remote?'Enable as reference':'Enable'} disabled={!p.supported} onClick={()=>toggle(p,true)}/></div></li>)}</ul>:
        <p className="empty">All available sources are enabled.</p>}
    </section>
    <section className="group"><h2>Videos without an owner</h2>
      <p>{plural(data.unowned,'video has','videos have')} no owner{data.locked>0&&<> · {plural(data.locked,'video is','videos are')} locked</>}.
        Videos lose their owner when their source is removed or their API key is disabled. Any source except the file name plugin takes them over when it recognizes them.</p>
      {data.handovers.length>0&&<ul className="plain-list">{data.handovers.map(h=><li key={h.plugin+h.state}>{plural(h.n,'video','videos')} handed to {data.plugins.find(p=>p.id===h.plugin)?.name||h.plugin}: {h.state==='none'?'not recognized, left as they are':'waiting for the source'}</li>)}</ul>}
      {data.unowned>0&&owners.length>0&&<form onSubmit={onSubmit(form=>run(async()=>{
        const result=await api('libraries/'+lib.id+'/handover','POST',{plugin:form.get('plugin'),unowned:true});await load();
        report(plural(result.count,'video was','videos were')+' handed over. The source replaces their metadata with its next result.');
      },''))}>
        <label>Hand all videos without an owner to<select name="plugin">{owners.map(p=><option key={p.id} value={p.id}>{p.name}</option>)}</select></label>
        <Button icon="next" label="Hand over"/></form>}
    </section>
  </>;
}
