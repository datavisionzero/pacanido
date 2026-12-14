import {MatchingMode} from './matching-mode.jsx';
import {SourceCache} from './source-cache.jsx';
import {SourceTools,MigrateLookup} from './source-tools.jsx';
import React,{useEffect,useState} from 'react';
import {ProfileCatalog} from './profiles.jsx';
import {Badge,Button,Drawer,Glyph,Notice,Tabs,failure,formatDate,onSubmit,ask} from './actions.jsx';

export const pluginSections={installed:'Sources',packages:'Plugins',suggestions:'Suggestions',profiles:'Profiles',catalog:'Plugin catalog'};
const statusLabels={running:['ok','Running'],disabled:['neutral','Disabled'],stopped:['warn','Stopped after errors'],
  failed:['warn','Failed to load'],pending:['accent','Installs at restart'],restart:['accent','Starts at restart']};
function Status({plugin}){
  if(plugin.removalPending)return <Badge tone="accent">Removed at restart</Badge>;
  const [tone,label]=statusLabels[plugin.status]||['neutral',plugin.status];
  return <Badge tone={tone}>{label}</Badge>;
}
const developerGuide='https://github.com/datavisionzero/pacanido/blob/main/PLUGINS.md#writing-a-plugin';
const sourceGuide='https://github.com/datavisionzero/pacanido/blob/main/contracts/metadata-source-v1.md';
function plural(n,one,many){return n+' '+(n===1?one:many);}

/** Loads the plugin overview and reloads it after each change. */
function usePlugins(api,report){
  const [data,setData]=useState(null);
  async function load(){try{setData(await api('plugins'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[]);
  return [data,load];
}

function RestartNotice({data,api,run,reload}){
  if(data.safeMode)return <p className="callout">Safe mode · Only the file name fallback is available.</p>;
  if(!data.restartRequired)return null;
  return <section className="group"><div className="heading"><h2>Restart required</h2>
    <Button primary icon="power" label="Restart server" onClick={async()=>{
      if(!await ask({title:'Restart the server now?',body:'Playback and scans pause for a few seconds.',confirm:'Restart server'}))return;
      run(async()=>{
        await api('server/restart','POST');
        const deadline=Date.now()+90000;
        await new Promise(r=>setTimeout(r,3000));
        while(Date.now()<deadline){
          const response=await fetch('/api/discovery').catch(()=>null);
          if(response?.ok){await reload();return;}
          await new Promise(r=>setTimeout(r,1500));
        }
        throw new Error('The server has not responded yet. Check that it restarted, then reload this page.');
      },'Server restarted.');
    }}/></div>
    <p>Plugin installations, updates and removals take effect when the server starts again. Docker restarts the server automatically with <code>restart: unless-stopped</code>, as in the supplied Compose files.</p>
  </section>;
}

export function SourceFields(){
  return (
    <div>
      <label>API endpoint<input type="url" name="endpoint" placeholder="https://metadata.example/api/" required maxLength={2000}/>
        <small>Use HTTPS or a local loopback address without credentials.</small></label>
      <label>API key<input type="password" autoComplete="off" name="apiKey" maxLength={4000}/>
        <small>Leave blank for public services. A key is sent to this endpoint during setup.</small></label>
      <label>Display name<input name="name" maxLength={100} placeholder="Use the service name"/></label>
    </div>
  );
}

function ConnectSource({state,api,run,done}){
  return <>
    <p>Connect a service that supports the <a href={sourceGuide} target="_blank" rel="noreferrer">Metadata Source API v1</a>. The server checks its capabilities before saving.</p>
    <form className="connect-source" onSubmit={onSubmit(form=>run(async()=>{
      await api('metadata-sources','POST',{endpoint:form.get('endpoint'),name:form.get('name'),apiKey:form.get('apiKey'),
        libraries:form.getAll('libraries'),matchMode:form.get('matchMode'),autoApply:form.has('autoApply')});
      await done();
    },'Metadata source connected.'))}>
      <SourceFields/>
      <div>
        {state.libraries.length>0&&<>
          <fieldset className="options"><legend>Libraries</legend>
            {state.libraries.map(l=><label key={l.id}><input type="checkbox" name="libraries" value={l.id}/><span>{l.name}</span></label>)}
          </fieldset>
          <MatchingMode label="Matching for selected libraries"/>
        </>}
        <label><input type="checkbox" name="autoApply"/><span>Import exact matches automatically
          <small>May replace metadata from lower-priority sources. Otherwise review matches under Suggestions.</small></span></label>
      </div>
      <Button primary icon="add" label="Connect source"/>
    </form>
  </>;
}

function UploadPlugin({run,done,plugin}){
  return <>
    <form onSubmit={onSubmit(form=>run(async()=>{
      const url='/admin/plugins/upload'+(plugin?'?updateFor='+encodeURIComponent(plugin.id):'');
      const response=await fetch(url,{method:'POST',headers:{'Content-Type':'application/zip','X-Pacanido-Request':'admin'},body:form.get('package')});
      if(!response.ok)throw await failure(response);
      await done();
    },'Package ready. Restart the server to apply it.'))}>
      {plugin&&<p>Choose a ZIP for <code>{plugin.id}</code> newer than {plugin.version}. Your settings and library assignments are kept.</p>}
      <label>Plugin package<input type="file" name="package" accept=".zip,application/zip" required/><small>A ZIP file with plugin.json at its root. Only install plugins you trust. They run inside the server with full access.</small></label>
      <Button primary icon={plugin?'scan':'add'} label={plugin?'Update plugin':'Install package'}/>
    </form>
    <p>Writing your own plugin? See the <a href={developerGuide} target="_blank" rel="noreferrer">plugin developer guide</a>.</p>
  </>;
}

function canUpdate(p){
  return p?.version&&!p.builtin&&!p.connection&&!p.pendingVersion&&!p.removalPending;
}

function usePluginCatalog(api){
  const [catalog,setCatalog]=useState(null),[loading,setLoading]=useState(false);
  async function load(){
    setLoading(true);
    try{setCatalog(await api('plugins/catalog'));}
    catch(e){setCatalog({plugins:[],errors:[e.message]});}
    finally{setLoading(false);}
  }
  return {catalog,loading,load};
}

function CatalogAction({entry,api,run,reload}){
  const {repository,id,latestVersion,installedVersion}=entry;
  return <Button primary icon={installedVersion?'scan':'add'} label={installedVersion?'Update to '+latestVersion:'Install'} onClick={()=>run(async()=>{
    await api('plugins/install','POST',{repository,id,version:latestVersion});
    await reload();
  },'Version '+latestVersion+' is ready. Restart the server to apply it.')}/>;
}

function CheckUpdates({check}){
  return <Button icon="scan" label={check.loading?'Checking…':'Check for updates'} disabled={check.loading} onClick={check.load}/>;
}

function CatalogErrors({catalog,loading}){
  return !loading&&catalog?.errors.map(e=><p key={e} className="notice error">{e}</p>);
}

function UpdateResult({plugin,check,api,run,reload}){
  const {catalog,loading}=check;
  if(loading||!catalog)return null;
  const entries=catalog.plugins.filter(p=>p.id===plugin.id);
  if(entries.some(p=>p.installedVersion!==plugin.version||p.pendingVersion))return null;
  const updates=entries.filter(p=>p.updateAvailable);
  return <div className="plugin-updates" aria-live="polite">
    {updates.length?updates.map(p=><div className="actions" key={p.repository}>
      <small>Repository · {p.repository}</small>
      <CatalogAction entry={p} api={api} run={run} reload={reload}/>
    </div>):<small>{catalog.errors.length?'Update check incomplete.':
      !entries.length?'Not listed in the configured repositories.':
      !entries.some(p=>p.compatible)?'No compatible version in the catalog.':'No newer compatible version found.'}</small>}
  </div>;
}

function Installed({state,data,packages,api,run,reload,report,busy,notice}){
  const [drawer,setDrawer]=useState(null);
  const check=usePluginCatalog(api);
  function open(name){report('');setDrawer(name);}
  async function done(){setDrawer(null);await reload();}
  const items=data.plugins.filter(p=>packages ? !p.connection : p.connection);
  return <section className="group">
    <div className="heading">
      <h2>{packages?'Installed plugins':'API sources'}</h2>
      {packages?<div className="actions package-actions">
        {items.some(canUpdate)&&<CheckUpdates check={check}/>}
        <Button icon="file" label="Install from file" onClick={()=>open('upload')}/>
        <Button primary icon="search" label="Plugin catalog" href="#plugins/catalog"/>
      </div>:!data.safeMode&&<Button primary icon="add" label="Add an API source" onClick={()=>open('connect')}/>}
    </div>
    <CatalogErrors {...check}/>
    {items.length?<ul className="cards source-list">{items.map(p=><li key={p.id}>
      <div className="card-main"><strong>{p.name}</strong><Status plugin={p}/>
        <small>{p.connection?p.connection.endpoint:[p.builtin&&'Built in, updates with the server',p.version&&'Version '+p.version,p.pendingVersion&&p.pendingVersion!==p.version&&'Version '+p.pendingVersion+' after restart',p.author].filter(Boolean).join(' · ')}</small>
        {p.status!=='pending'&&<small>{plural(p.libraries.length,'library','libraries')}{p.connection&&!p.capabilities.matchers&&' · Reference only'}{p.stats.failed>0&&' · '+p.stats.failed+' failed'}</small>}
      </div>
      <Button icon="settings" label="Manage" href={'#plugins/'+encodeURIComponent(p.id)}/>
      {canUpdate(p)&&<UpdateResult plugin={p} check={check} api={api} run={run} reload={reload}/>}
    </li>)}</ul>:<p className="empty">{packages?'No plugins installed.':'No API sources connected.'}</p>}
    {drawer&&<Drawer wide={drawer==='connect'} title={drawer==='connect'?'Add an API source':'Install a plugin from a file'} busy={busy} notice={notice} close={()=>open(null)}>
      {drawer==='connect'?<ConnectSource state={state} api={api} run={run} done={done}/>:<UploadPlugin run={run} done={done}/>}
    </Drawer>}
  </section>;
}

function Catalog({api,run,report,data,reload,busy,notice}){
  const [editing,setEditing]=useState(false);
  function edit(value){report('');setEditing(value);}
  const {catalog,loading,load}=usePluginCatalog(api);
  useEffect(()=>{load();},[data]);
  return <>
    <section className="group" aria-busy={loading}><div className="heading"><h2>Available plugins</h2>
      <div className="actions"><Button icon="settings" label="Repositories" onClick={()=>edit(true)}/>
        <Button icon="scan" label="Refresh" disabled={loading} onClick={load}/></div></div>
      <CatalogErrors catalog={catalog} loading={loading}/>
      {!catalog?<p>Loading catalog …</p>:catalog.plugins.length?<ul className="cards">{catalog.plugins.map(p=><li key={p.repository+p.id}>
        <div className="card-main"><strong>{p.name}</strong>
          {p.pendingVersion?<Badge tone="accent">Installs at restart</Badge>:p.updateAvailable?<Badge tone="warn">Update {p.latestVersion}</Badge>:p.installedVersion?<Badge tone="ok">Installed</Badge>:!p.compatible&&<Badge tone="warn">Needs a newer server</Badge>}
          {p.description&&<small>{p.description}</small>}
          <small>{[p.latestVersion&&'Version '+p.latestVersion,p.author].filter(Boolean).join(' · ')}{p.sourceUrl&&<> · <a href={p.sourceUrl} target="_blank" rel="noreferrer">Source code</a></>}</small></div>
        <div className="actions">{!loading&&p.compatible&&!p.pendingVersion&&(!p.installedVersion||p.updateAvailable&&canUpdate(data.plugins.find(item=>item.id===p.id)))&&
          <CatalogAction entry={p} api={api} run={run} reload={reload}/>}</div>
      </li>)}</ul>:<p className="empty">No plugins listed.</p>}
    </section>
    {editing&&<Drawer title="Repositories" busy={busy} notice={notice} close={()=>edit(false)}>
      <form key={data.repositories.join()} onSubmit={onSubmit(form=>run(async()=>{
        await api('plugins/repositories','PUT',{urls:form.get('urls').split('\n')});setEditing(false);await reload();
      },'Repositories saved.'))}>
        <label>Index URLs<textarea name="urls" defaultValue={data.repositories.join('\n')}/><small>One plugin index per line. The catalog lists plugins only; pacanido checks each download against the SHA-256 in its index.</small></label>
        <Button primary icon="save" label="Save repositories"/>
      </form></Drawer>}
  </>;
}

function Suggestions({api,run,report,reload}){
  const [items,setItems]=useState(null);
  async function load(){try{setItems(await api('plugins/suggestions'));}catch(e){report(e.message,'error');}}
  useEffect(()=>{load();},[]);
  if(!items)return <p>Loading suggestions …</p>;
  if(!items.length)return <p className="empty">No matches wait for confirmation.</p>;
  const decide=(s,accept)=>run(async()=>{await api('plugins/suggestions/'+encodeURIComponent(s.plugin)+'/'+s.file,'POST',{accept,matchGeneration:s.matchGeneration});await Promise.all([load(),reload()]);},accept?'Match imported.':'Suggestion dismissed.');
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

function PluginUpdates({plugin,api,run,reload,report,busy,notice}){
  const check=usePluginCatalog(api);
  const [upload,setUpload]=useState(false);
  function edit(value){report('');setUpload(value);}
  return <section className="group">
    <div className="heading"><h2>Updates</h2><div className="actions">
      <CheckUpdates check={check}/>
      <Button icon="file" label="Update from file" onClick={()=>edit(true)}/>
    </div></div>
    <CatalogErrors {...check}/>
    <UpdateResult plugin={plugin} check={check} api={api} run={run} reload={reload}/>
    {upload&&<Drawer title={'Update '+plugin.name} busy={busy} notice={notice} close={()=>edit(false)}>
      <UploadPlugin plugin={plugin} run={run} done={async()=>{setUpload(false);await reload();}}/>
    </Drawer>}
  </section>;
}

function Detail({id,state,api,run,data,reload,report,busy,notice}){
  const plugin=data.plugins.find(p=>p.id===id);
  if(!plugin)return <div className="empty-page"><h1>Source not found</h1><p><a href="#plugins">Back to metadata sources</a></p></div>;
  const path='plugins/'+encodeURIComponent(id);
  const change=(body,message)=>run(async()=>{await api(path,'PATCH',body);await reload();},message);
  const lookup=!plugin.connection||plugin.capabilities.matchers>0;
  const installed=plugin.status!=='pending';
  return <>
    <header className="page-heading"><a className="back" href={plugin.connection?'#plugins':'#plugins/packages'}><Glyph icon="back"/>{plugin.connection?'Sources':'Plugins'}</a><div className="heading"><h1>{plugin.name}</h1><Status plugin={plugin}/></div></header>
    {(!plugin.connection||data.safeMode)&&<RestartNotice data={data} api={api} run={run} reload={reload}/>}
    {plugin.error&&<p className="notice error">{plugin.error}</p>}
    {plugin.disabledReason&&<p className="notice error">{plugin.disabledReason}</p>}
    {plugin.description&&<p>{plugin.description}</p>}
    <dl className="facts">
      <div><dt>Version</dt><dd>{plugin.version||'–'}{plugin.builtin&&' · Updates with the server'}{plugin.pendingVersion&&plugin.pendingVersion!==plugin.version&&' · '+plugin.pendingVersion+' after restart'}</dd></div>
      {plugin.connection&&<>
        <div><dt>API endpoint</dt><dd className="path">{plugin.connection.endpoint}</dd></div>
        <div><dt>Authentication</dt><dd>{plugin.connection.capabilities.authentication==='bearer'?'Bearer key':'Public'}</dd></div>
        {plugin.connection.capabilities.hashAlgorithms?.length>0&&<div><dt>Lookup hashes</dt><dd>{plugin.connection.capabilities.hashAlgorithms.filter(h=>['oshash','sha256'].includes(h)).join(', ')}</dd></div>}
      </>}
      <div><dt>Source ID</dt><dd><code>{plugin.id}</code></dd></div>
      {plugin.author&&<div><dt>Author</dt><dd>{plugin.author}</dd></div>}
      {plugin.sourceUrl&&<div><dt>Source code</dt><dd><a href={plugin.sourceUrl} target="_blank" rel="noreferrer">{plugin.sourceUrl}</a></dd></div>}
      <div><dt>Provides</dt><dd>{[plugin.capabilities.matchers?'Metadata matching':null,...(plugin.connection?.capabilities.capabilities.filter(c=>['catalog','search','artwork','sync'].includes(c))||[]),plugin.capabilities.tasks.length&&'Scheduled tasks: '+plugin.capabilities.tasks.join(', '),
        plugin.capabilities.hashes.length&&'Hashes: '+plugin.capabilities.hashes.join(', '),plugin.capabilities.endpoints&&'Administration endpoints'].filter(Boolean).join(' · ')||'–'}</dd></div>
    </dl>
    {canUpdate(plugin)&&<PluginUpdates plugin={plugin} api={api} run={run} reload={reload} report={report} busy={busy} notice={notice}/>}
    {plugin.connection&&<SourceTools plugin={plugin} api={api} run={run} reload={reload}/>}
    {plugin.connection&&(plugin.connection.capabilities.capabilities.includes('sync')||plugin.hasCache)&&
      <SourceCache key={id} plugin={plugin} libraries={state.libraries} api={api} run={run}/>}
    {plugin.migration&&plugin.libraries.length>0&&<MigrateLookup plugin={plugin} api={api} run={run}/>}
    {installed&&<>
      <section className="group"><div className="heading"><h2>Operation</h2>
        {plugin.builtin?<Badge>Built in</Badge>:plugin.enabled?<Button icon="power" label="Disable" onClick={()=>change({enabled:false},'Source disabled.')}/>:
          <Button primary icon="power" label="Enable" onClick={()=>change({enabled:true},'Source enabled.')}/>}</div>
        {lookup&&<><p>{plural(plugin.stats.applied,'file','files')} imported · {plugin.stats.suggested} to confirm · {plugin.stats.none} without match · {plugin.stats.failed} failed</p>
        <div className="actions"><Button icon="scan" label="Check unmatched files again" onClick={()=>run(async()=>{await api(path+'/recheck','POST');await reload();},'Unmatched files are checked again.')}/>
          {plugin.stats.suggested>0&&<Button label="Review suggestions" href="#plugins/suggestions"/>}</div></>}
        {plugin.recentErrors.length>0&&<ul className="cards">{plugin.recentErrors.map(e=><li key={e.file}><div className="card-main"><strong className="path">{e.fileName}</strong><small>{e.error}</small><small>{formatDate(e.at)}</small></div></li>)}</ul>}
        {plugin.tasks.length>0&&<ul className="cards">{plugin.tasks.map(t=><li key={t.name}><div className="card-main"><strong>{t.name}</strong>
          {t.lastError?<Badge tone="warn">Failed</Badge>:<Badge tone="ok">OK</Badge>}<small>{t.lastRun?'Last run '+formatDate(t.lastRun):'Not run yet'}{t.lastError&&' · '+t.lastError}</small></div></li>)}</ul>}
      </section>
      <section className="group"><h2>Libraries</h2>
        <p>This source runs in the selected libraries. Change its priority under Metadata sources in each library.</p>
        {!lookup&&<p className="hint">This source provides reference records only. No file hashes are sent.</p>}
        <p>{plural(plugin.ownedVideos,'video belongs','videos belong')} to this source.{plugin.profiles&&!plugin.profiles.includes('*')&&<> Supported profiles: {plugin.profiles.join(', ')}.</>}</p>
        <fieldset className="options"><legend>Enabled for</legend>
          {state.libraries.map(l=>plugin.connection?<div key={l.id}>
            <MatchingMode label={l.name} available={plugin.matchingModes} value={plugin.libraryModes[l.id]||''} disable onChange={async mode=>{
              if(!mode&&!await ask({title:'Disable this source for '+l.name+'?',body:'Its local reference catalog for this library is cleared.',confirm:'Disable',danger:true}))return;
              run(async()=>{await api(path+'/libraries/'+l.id,'PUT',{enabled:!!mode,matchMode:mode||null});await reload();},'Library saved.');
            }}/>
            <a href={'#libraries/'+l.id+'/plugins'}>Library sources</a></div>:
            <label key={l.id}><input type="checkbox" checked={plugin.libraries.includes(l.id)} onChange={e=>run(async()=>{
              await api(path+'/libraries/'+l.id,'PUT',{enabled:e.target.checked});await reload();},'Libraries saved.')}/><span>{l.name} <a href={'#libraries/'+l.id+'/plugins'}>Library sources</a></span></label>)}
          {!state.libraries.length&&<p className="empty">No libraries yet.</p>}
        </fieldset>
      </section>
      {(lookup||plugin.settings.length>0)&&<section className="group"><h2>Settings</h2>
        <form key={JSON.stringify(plugin.settings)+plugin.autoApply} onSubmit={onSubmit((form,element)=>{
          const settings={};
          for(const s of plugin.settings){
            if(s.type==='boolean')settings[s.key]=form.has(s.key);
            else if(s.type==='number')settings[s.key]=form.get(s.key)===''?null:Number(form.get(s.key));
            else settings[s.key]=form.get(s.key);
          }
          if(plugin.connection&&settings.apiKey){
            run(async()=>{
              await api('metadata-sources/'+encodeURIComponent(id)+'/refresh','POST',{apiKey:settings.apiKey,autoApply:form.has('autoApply')});
              element.reset();await reload();
            },'New API key verified and saved.');
          }else change({settings,autoApply:form.has('autoApply')},'Settings saved.');
        })}>
          {plugin.settings.map(s=><SettingField key={s.key} setting={s}/>)}
          {lookup&&<fieldset className="options"><legend>Matches</legend>
            <label><input type="checkbox" name="autoApply" defaultChecked={plugin.autoApply}/><span>Import exact matches automatically<small>Otherwise every match waits under Suggestions until you accept it.</small></span></label>
          </fieldset>}
          <Button primary icon="save" label="Save settings"/>
        </form>
      </section>}
    </>}
    {(plugin.bundledProfiles.length>0||plugin.profileErrors.length>0)&&<section className="group"><h2>Profiles in the package</h2>
      <ul className="plain-list">{plugin.bundledProfiles.map(p=><li key={p.id}>{p.name} <code>{p.id}</code> · revision {p.revision}</li>)}</ul>
      {plugin.profileErrors.map(e=><p key={e} className="notice error">{e}</p>)}</section>}
    {plugin.connection&&<section className="group danger-zone"><h2>Remove source</h2>
      <p>Removing this connection erases its key, suggestions and local reference catalogs. Imported videos keep their metadata and lose their owner.</p>
      <Button danger icon="trash" label="Remove source…" onClick={async()=>{
        if(await ask({title:'Remove '+plugin.name+'?',body:'Erases its key, suggestions and local reference catalogs. Imported videos keep their metadata and lose their owner.',confirm:'Remove source',danger:true}))run(async()=>{await api('metadata-sources/'+encodeURIComponent(id),'DELETE');location.hash='#plugins';},'Source removed.');
      }}/></section>}
    {!plugin.builtin&&!plugin.connection&&<section className="group danger-zone"><h2>Remove plugin</h2><p>Removes the plugin at the next restart. Metadata it imported stays in the libraries; its videos no longer have an owner and other plugins can take them over. Its profiles stay in the catalog.</p>
      <Button danger icon="trash" label="Remove…" disabled={plugin.removalPending} onClick={async()=>{
        if(await ask({title:'Remove '+plugin.name+'?',body:'The plugin is removed at the next restart. Its videos no longer have an owner.',confirm:'Remove plugin',danger:true}))run(async()=>{await api(path,'DELETE');await reload();},'The plugin is removed at the next restart.');
      }}/></section>}
  </>;
}

export function Plugins({tab,id,state,api,run,report,busy,notice}){
  const [data,reload]=usePlugins(api,report);
  const props={state,api,run,report,data,reload,busy,notice};
  const pageNotice=<Notice notice={notice}/>;
  if(id)return <>{pageNotice}<div className="stack">{data?<Detail id={id} {...props}/>:<p>Loading source …</p>}</div></>;
  const catalog=tab==='catalog',packages=tab==='packages';
  const tabs=Object.entries(pluginSections).filter(([key])=>key!=='catalog').map(([key,label])=>[
    '#plugins/'+key,key==='suggestions'&&data?.suggestions>0?<>{label}<span className="suggestion-count">{data.suggestions}</span></>:label,key
  ]);
  function content(){
    if(tab==='profiles')return <ProfileCatalog {...props}/>;
    if(tab==='suggestions')return <Suggestions {...props}/>;
    if(!data)return <p>Loading metadata sources …</p>;
    return <>
      {(packages||catalog||data.safeMode)&&<RestartNotice {...props}/>}
      {catalog?<Catalog {...props}/>:<Installed {...props} packages={packages}/>}
    </>;
  }
  return <>
    {catalog?<header className="page-heading"><a className="back" href="#plugins/packages"><Glyph icon="back"/>Plugins</a><h1>Plugin catalog</h1></header>:<>
      <header className="page-heading"><h1>Metadata sources</h1></header>
      <Tabs className="source-tabs" label="Metadata sources sections" items={tabs} current={tab}/>
    </>}
    {pageNotice}
    <div className="stack">{content()}</div>
  </>;
}
