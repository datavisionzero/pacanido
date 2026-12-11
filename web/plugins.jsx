import React,{useEffect,useState} from 'react';
import {Badge,Button,Glyph,failure,formatDate,onSubmit} from './actions.jsx';

const statusLabels={running:['ok','Running'],disabled:['neutral','Disabled'],stopped:['warn','Stopped after errors'],
  failed:['warn','Failed to load'],pending:['accent','Installs at restart'],restart:['accent','Starts at restart']};
function Status({plugin}){
  if(plugin.removalPending)return <Badge tone="accent">Removed at restart</Badge>;
  const [tone,label]=statusLabels[plugin.status]||['neutral',plugin.status];
  return <Badge tone={tone}>{label}</Badge>;
}
const developerGuide='https://github.com/datavisionzero/pacanido/blob/main/PLUGINS.md#writing-a-plugin';
function plural(n,one,many){return n+' '+(n===1?one:many);}

/** Loads the plugin overview and reloads it after each change. */
function usePlugins(api,report){
  const [data,setData]=useState(null);
  async function load(){try{setData(await api('plugins'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[]);
  return [data,load];
}

function RestartNotice({data,api,run,reload}){
  if(data.safeMode)return <p className="callout">Safe mode · <code>PACANIDO_SAFE_MODE</code> is set, so no plugin is loaded.</p>;
  if(!data.restartRequired)return null;
  return <section className="group"><div className="heading"><h2>Restart required</h2>
    <Button primary icon="power" label="Restart server" onClick={()=>{
      if(!confirm('Restart the server now? Playback and scans pause for a few seconds.'))return;
      run(async()=>{
        await api('server/restart','POST');
        const deadline=Date.now()+90000;
        await new Promise(r=>setTimeout(r,3000));
        while(Date.now()<deadline){try{const r=await fetch('/api/discovery');if(r.ok)break;}catch{}await new Promise(r=>setTimeout(r,1500));}
        await reload();
      },'Server restarted.');
    }}/></div>
    <p>Plugin installations, updates and removals take effect when the server starts again. Docker restarts the server automatically with <code>restart: unless-stopped</code>, as in the supplied Compose files.</p>
  </section>;
}

function Installed({api,run,report}){
  const [data,reload]=usePlugins(api,report);
  if(!data)return <p>Loading plugins …</p>;
  async function upload(file){
    const response=await fetch('/admin/plugins/upload',{method:'POST',headers:{'Content-Type':'application/zip','X-Pacanido-Request':'admin'},body:file});
    if(!response.ok)throw await failure(response);
  }
  return <>
    <RestartNotice data={data} api={api} run={run} reload={reload}/>
    <section className="group"><h2>Installed plugins</h2>
      {data.plugins.length?<ul className="cards">{data.plugins.map(p=><li key={p.id}>
        <div className="card-main"><strong>{p.name}</strong><Status plugin={p}/>
          <small>{[p.version&&'Version '+p.version,p.pendingVersion&&p.pendingVersion!==p.version&&'Version '+p.pendingVersion+' after restart',p.author].filter(Boolean).join(' · ')}</small>
          {p.status!=='pending'&&<small>{plural(p.stats.applied,'file','files')} imported · {p.stats.suggested} to confirm · {p.stats.none} without match · {p.stats.failed} failed</small>}</div>
        <div className="actions"><Button icon="settings" label="Manage" href={'#plugins/'+encodeURIComponent(p.id)}/></div>
      </li>)}</ul>:<p className="empty">No plugins installed. Browse the <a href="#plugins/catalog">catalog</a> or upload a package.</p>}
      {data.suggestions>0&&<p className="callout"><a href="#plugins/suggestions">{plural(data.suggestions,'match waits','matches wait')} for confirmation.</a></p>}
    </section>
    <section className="group"><h2>Install from a file</h2>
      <form onSubmit={onSubmit((form,element)=>run(async()=>{await upload(form.get('package'));element.reset();await reload();},'Plugin installed. Restart the server to start it.'))}>
        <label>Plugin package<input type="file" name="package" accept=".zip,application/zip" required/><small>A ZIP file with plugin.json at its root. Install only plugins you trust: they run inside the server with full access.</small></label>
        <Button primary icon="add" label="Install package"/>
      </form>
      <p>Writing your own plugin? The <a href={developerGuide} target="_blank" rel="noreferrer">plugin developer guide</a> explains the plugin API, the manifest, packaging and publishing in the catalog.</p>
    </section>
  </>;
}

function Catalog({api,run,report}){
  const [data,reload]=usePlugins(api,report);
  const [catalog,setCatalog]=useState(null),[loading,setLoading]=useState(true);
  async function load(){
    setLoading(true);
    try{setCatalog(await api('plugins/catalog'));}catch(e){report(e.message,'error');}finally{setLoading(false);}
  }
  useEffect(()=>{load();},[]);
  return <>
    {data&&<RestartNotice data={data} api={api} run={run} reload={reload}/>}
    <section className="group" aria-busy={loading}><div className="heading"><h2>Available plugins</h2>
      <Button icon="scan" label="Refresh" disabled={loading} onClick={load}/></div>
      {catalog?.errors.map(e=><p key={e} className="notice error">{e}</p>)}
      {loading&&!catalog?<p>Loading catalog …</p>:catalog?.plugins.length?<ul className="cards">{catalog.plugins.map(p=><li key={p.repository+p.id}>
        <div className="card-main"><strong>{p.name}</strong>
          {p.pendingVersion?<Badge tone="accent">Installs at restart</Badge>:p.updateAvailable?<Badge tone="warn">Update {p.latestVersion}</Badge>:p.installedVersion?<Badge tone="ok">Installed</Badge>:!p.compatible&&<Badge tone="warn">Needs a newer server</Badge>}
          {p.description&&<small>{p.description}</small>}
          <small>{[p.latestVersion&&'Version '+p.latestVersion,p.author].filter(Boolean).join(' · ')}{p.sourceUrl&&<> · <a href={p.sourceUrl} target="_blank" rel="noreferrer">Source code</a></>}</small></div>
        <div className="actions">{p.compatible&&!p.pendingVersion&&(!p.installedVersion||p.updateAvailable)&&
          <Button primary={!p.installedVersion} icon="add" label={p.installedVersion?'Update':'Install'} onClick={()=>run(async()=>{
            await api('plugins/install','POST',{repository:p.repository,id:p.id});await load();await reload();
          },'Plugin downloaded. Restart the server to start it.')}/>}</div>
      </li>)}</ul>:<p className="empty">No plugins listed.</p>}
    </section>
    {data&&<section className="group"><h2>Repositories</h2>
      <form key={data.repositories.join()} onSubmit={onSubmit(form=>run(async()=>{
        await api('plugins/repositories','PUT',{urls:form.get('urls').split('\n')});await reload();await load();
      },'Repositories saved.'))}>
        <label>Index URLs<textarea name="urls" defaultValue={data.repositories.join('\n')}/><small>One plugin index per line. The catalog lists plugins only; pacanido checks each download against the SHA-256 in its index.</small></label>
        <Button primary icon="save" label="Save repositories"/>
      </form></section>}
  </>;
}

function Suggestions({api,run,report}){
  const [items,setItems]=useState(null);
  async function load(){try{setItems(await api('plugins/suggestions'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[]);
  if(!items)return <p>Loading suggestions …</p>;
  if(!items.length)return <p className="empty">No matches wait for confirmation.</p>;
  const decide=(s,accept)=>run(async()=>{await api('plugins/suggestions/'+encodeURIComponent(s.plugin)+'/'+s.file,'POST',{accept});await load();},accept?'Match imported.':'Suggestion dismissed.');
  return <ul className="cards">{items.map(s=><li key={s.plugin+s.file}>
    <div className="card-main"><strong>{s.title||'Untitled'}</strong>{s.confidence==='exact'?<Badge tone="ok">Exact</Badge>:<Badge tone="accent">Probable</Badge>}
      <small className="path">{s.fileName} · {s.libraryName}</small>
      {s.description&&<small>{s.description}</small>}
      {(s.people.length>0||s.studios.length>0)&&<small>{[...s.studios,...s.people].join(' · ')}</small>}
      <small>{s.pluginName}{s.note&&' · '+s.note}</small>
      {s.video&&<small>Replaces the video “{s.videoTitle}” and takes it over with all its versions</small>}
      {s.error&&<small className="notice error">{s.error}</small>}</div>
    <div className="actions"><Button primary icon="save" label="Accept" onClick={()=>decide(s,true)}/><Button icon="close" label="Dismiss" onClick={()=>decide(s,false)}/></div>
  </li>)}</ul>;
}

export function SettingField({setting}){
  const common={name:setting.key,required:setting.required&&setting.type!=='boolean'&&(setting.type!=='secret'||!setting.isSet)};
  if(setting.type==='choice')return <label>{setting.label}<select {...common} defaultValue={setting.value??''}>{!setting.required&&<option value="">–</option>}
    {(setting.options||[]).map(o=><option key={o} value={o}>{o}</option>)}</select>{setting.description&&<small>{setting.description}</small>}</label>;
  if(setting.type==='boolean')return <label><input type="checkbox" name={setting.key} defaultChecked={Boolean(setting.value)}/><span>{setting.label}{setting.description&&<small>{setting.description}</small>}</span></label>;
  return <label>{setting.label}
    {setting.type==='secret'?<input {...common} type="password" autoComplete="off" required={setting.required&&!setting.isSet} placeholder={setting.isSet?'Stored · leave empty to keep':''}/>:
      <input {...common} type={setting.type==='number'?'number':setting.type==='url'?'url':'text'} step="any" defaultValue={setting.value??''}/>}
    {setting.description&&<small>{setting.description}</small>}</label>;
}

function Detail({id,state,api,run,report}){
  const [data,reload]=usePlugins(api,report);
  if(!data)return <p>Loading plugin …</p>;
  const plugin=data.plugins.find(p=>p.id===id);
  if(!plugin)return <div className="empty-page"><h1>Plugin not found</h1><p><a href="#plugins">Back to Plugins</a></p></div>;
  const path='plugins/'+encodeURIComponent(id);
  const change=(body,message)=>run(async()=>{await api(path,'PATCH',body);await reload();},message);
  const installed=plugin.status!=='pending';
  return <>
    <header className="page-heading"><a className="back" href="#plugins"><Glyph icon="back"/>Plugins</a><div className="heading"><h1>{plugin.name}</h1><Status plugin={plugin}/></div></header>
    <RestartNotice data={data} api={api} run={run} reload={reload}/>
    {plugin.error&&<p className="notice error">{plugin.error}</p>}
    {plugin.disabledReason&&<p className="notice error">{plugin.disabledReason}</p>}
    {plugin.description&&<p>{plugin.description}</p>}
    <dl className="facts">
      <div><dt>Version</dt><dd>{plugin.version||'–'}{plugin.pendingVersion&&plugin.pendingVersion!==plugin.version&&' · '+plugin.pendingVersion+' after restart'}</dd></div>
      <div><dt>Plugin ID</dt><dd><code>{plugin.id}</code></dd></div>
      {plugin.author&&<div><dt>Author</dt><dd>{plugin.author}</dd></div>}
      {plugin.sourceUrl&&<div><dt>Source code</dt><dd><a href={plugin.sourceUrl} target="_blank" rel="noreferrer">{plugin.sourceUrl}</a></dd></div>}
      <div><dt>Provides</dt><dd>{[plugin.capabilities.matchers&&'Metadata matching',plugin.capabilities.tasks.length&&'Scheduled tasks: '+plugin.capabilities.tasks.join(', '),
        plugin.capabilities.hashes.length&&'Hashes: '+plugin.capabilities.hashes.join(', '),plugin.capabilities.endpoints&&'Administration endpoints'].filter(Boolean).join(' · ')||'–'}</dd></div>
    </dl>
    {installed&&<>
      <section className="group"><div className="heading"><h2>Operation</h2>
        {plugin.builtin?<Badge>Built in</Badge>:plugin.enabled?<Button icon="power" label="Disable" onClick={()=>change({enabled:false},'Plugin disabled.')}/>:
          <Button primary icon="power" label="Enable" onClick={()=>change({enabled:true},'Plugin enabled.')}/>}</div>
        <p>{plural(plugin.stats.applied,'file','files')} imported · {plugin.stats.suggested} to confirm · {plugin.stats.none} without match · {plugin.stats.failed} failed</p>
        <div className="actions"><Button icon="scan" label="Check unmatched files again" onClick={()=>run(async()=>{await api(path+'/recheck','POST');await reload();},'Unmatched files are checked again.')}/>
          {plugin.stats.suggested>0&&<Button label="Review suggestions" href="#plugins/suggestions"/>}</div>
        {plugin.recentErrors.length>0&&<ul className="cards">{plugin.recentErrors.map(e=><li key={e.file}><div className="card-main"><strong className="path">{e.fileName}</strong><small>{e.error}</small><small>{formatDate(e.at)}</small></div></li>)}</ul>}
        {plugin.tasks.length>0&&<ul className="cards">{plugin.tasks.map(t=><li key={t.name}><div className="card-main"><strong>{t.name}</strong>
          {t.lastError?<Badge tone="warn">Failed</Badge>:<Badge tone="ok">OK</Badge>}<small>{t.lastRun?'Last run '+formatDate(t.lastRun):'Not run yet'}{t.lastError&&' · '+t.lastError}</small></div></li>)}</ul>}
      </section>
      <section className="group"><h2>Libraries</h2>
        <p>The plugin matches files and writes metadata only in the libraries selected here. Set its priority and its settings for each library under the library's Plugins tab.</p>
        <p>{plural(plugin.ownedVideos,'video belongs','videos belong')} to this plugin.{plugin.profiles&&!plugin.profiles.includes('*')&&<> Supported profiles: {plugin.profiles.join(', ')}.</>}</p>
        <fieldset className="options"><legend>Enabled for</legend>
          {state.libraries.map(l=><label key={l.id}><input type="checkbox" checked={plugin.libraries.includes(l.id)} onChange={e=>run(async()=>{
            await api(path+'/libraries/'+l.id,'PUT',{enabled:e.target.checked});await reload();},'Libraries saved.')}/><span>{l.name} <a href={'#libraries/'+l.id+'/plugins'}>Plugins of this library</a></span></label>)}
          {!state.libraries.length&&<p className="empty">No libraries yet.</p>}
        </fieldset>
      </section>
      <section className="group"><h2>Settings</h2>
        <form key={JSON.stringify(plugin.settings)+plugin.autoApply} onSubmit={onSubmit(form=>{
          const settings={};
          for(const s of plugin.settings){
            if(s.type==='boolean')settings[s.key]=form.has(s.key);
            else if(s.type==='number')settings[s.key]=form.get(s.key)===''?null:Number(form.get(s.key));
            else settings[s.key]=form.get(s.key);
          }
          change({settings,autoApply:form.has('autoApply')},'Settings saved.');
        })}>
          {plugin.settings.map(s=><SettingField key={s.key} setting={s}/>)}
          <fieldset className="options"><legend>Matches</legend>
            <label><input type="checkbox" name="autoApply" defaultChecked={plugin.autoApply}/><span>Import exact matches automatically<small>Otherwise every match waits under Suggestions until you accept it.</small></span></label>
          </fieldset>
          <Button primary icon="save" label="Save settings"/>
        </form>
      </section>
    </>}
    {(plugin.bundledProfiles.length>0||plugin.profileErrors.length>0)&&<section className="group"><h2>Profiles in the package</h2>
      <ul className="plain-list">{plugin.bundledProfiles.map(p=><li key={p.id}>{p.name} <code>{p.id}</code> · revision {p.revision}</li>)}</ul>
      {plugin.profileErrors.map(e=><p key={e} className="notice error">{e}</p>)}</section>}
    {!plugin.builtin&&<section className="group danger-zone"><h2>Remove plugin</h2><p>Removes the plugin at the next restart. Metadata it imported stays in the libraries; its videos no longer have an owner and other plugins can take them over. Its profiles stay in the catalog.</p>
      <Button danger icon="trash" label="Remove…" disabled={plugin.removalPending} onClick={()=>{
        if(confirm('Remove '+plugin.name+'?'))run(async()=>{await api(path,'DELETE');await reload();},'The plugin is removed at the next restart.');
      }}/></section>}
  </>;
}

export function Plugins({tab,id,state,api,run,report}){
  const props={state,api,run,report};
  if(id)return <Detail id={id} {...props}/>;
  return {installed:<Installed {...props}/>,catalog:<Catalog {...props}/>,suggestions:<Suggestions {...props}/>}[tab];
}
