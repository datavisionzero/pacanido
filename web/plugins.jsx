import {revisionLabel} from './profiles.jsx';
import {MatchingMode} from './matching-mode.jsx';
import {LibraryCatalog,LocalRecords} from './source-cache.jsx';
import {SourceConnection,CatalogPreview,MigrateLookup} from './source-tools.jsx';
import React,{useEffect,useRef,useState} from 'react';
import {Badge,Button,Drawer,Glyph,Notice,Section,Tabs,failure,formatDate,onSubmit,ask} from './actions.jsx';

export const pluginSections={sources:'Metadata sources',catalog:'Plugin catalog'};
/** The tabs of a source's page. The overview has the address of the source itself. */
export const sourceTabs={overview:'Overview',libraries:'Libraries',browse:'Browse',settings:'Settings'};
/** The suggestions of a library live in its catalog. */
export const suggestionsHash=library=>library?'#catalog/'+library+'/suggestions':'#catalog';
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
  return <Section title="Restart required" actions={<Button primary icon="power" label="Restart server" onClick={async()=>{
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
    }}/>}>
    <p>Plugin installations, updates and removals take effect when the server starts again. Docker restarts the server automatically with <code>restart: unless-stopped</code>, as in the supplied Compose files.</p>
  </Section>;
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
          <small>May replace metadata from lower-priority sources. Otherwise review matches under Suggestions in the catalog.</small></span></label>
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

/** The one control that adds a source: connect a service, install from the catalog or from a file. */
function AddSource({safeMode,open}){
  const [shown,setShown]=useState(false),root=useRef(null);
  useEffect(()=>{
    if(!shown)return;
    function outside(event){if(!root.current?.contains(event.target))setShown(false);}
    document.addEventListener('pointerdown',outside);
    return ()=>document.removeEventListener('pointerdown',outside);
  },[shown]);
  const toggle=()=>root.current?.querySelector('button');
  const choose=name=>{toggle()?.focus();setShown(false);open(name);};
  return <div className="row-menu add-source" ref={root} onKeyDown={event=>{
    if(event.key==='Escape'&&shown){event.stopPropagation();setShown(false);toggle()?.focus();}
  }}>
    <Button primary icon="add" label="Add source" aria-expanded={shown} onClick={()=>setShown(!shown)}/>
    {shown&&<ul>
      {!safeMode&&<li><button type="button" aria-describedby="add-connect" onClick={()=>choose('connect')}><Glyph icon="link"/>
        <span>Connect an API source<small id="add-connect" aria-hidden="true">A service that supports the Metadata Source API</small></span></button></li>}
      <li><a href="#plugins/catalog" aria-describedby="add-catalog"><Glyph icon="search"/><span>Install from the plugin catalog<small id="add-catalog" aria-hidden="true">Plugins listed in your repositories</small></span></a></li>
      <li><button type="button" aria-describedby="add-file" onClick={()=>choose('upload')}><Glyph icon="file"/>
        <span>Install from a file<small id="add-file" aria-hidden="true">A plugin package as a ZIP file</small></span></button></li>
    </ul>}
  </div>;
}

function sourceType(p){return p.builtin?'Built in':p.connection?'API source':'Plugin';}

/** API sources and installed plugins in one list. */
function Sources({state,data,api,run,reload,report,busy,notice}){
  const [drawer,setDrawer]=useState(null);
  const check=usePluginCatalog(api);
  function open(name){report('');setDrawer(name);}
  async function done(){setDrawer(null);await reload();}
  const names=new Map(state.libraries.map(l=>[l.id,l.name]));
  return <Section title="Sources" hint="API sources and plugins add metadata to the files of a library. Enable them per library and set their order on each library's Metadata tab."
    actions={<>{data.plugins.some(canUpdate)&&<CheckUpdates check={check}/>}<AddSource safeMode={data.safeMode} open={open}/></>}>
    <CatalogErrors {...check}/>
    <ul className="cards source-list">{data.plugins.map(p=>{
      const used=p.libraries.map(id=>names.get(id)).filter(Boolean);
      return <li key={p.id}>
        <div className="card-main"><strong>{p.name}</strong><Badge>{sourceType(p)}</Badge><Status plugin={p}/>
          <small className={p.connection?'path':undefined}>{p.connection?p.connection.endpoint:[p.version&&'Version '+p.version,p.builtin&&'Updates with the server',p.pendingVersion&&p.pendingVersion!==p.version&&'Version '+p.pendingVersion+' after restart',p.author].filter(Boolean).join(' · ')}</small>
          {p.status!=='pending'&&<small>{used.length?'Used by '+used.join(', '):'Not used by a library'}{p.connection&&!p.capabilities.matchers&&' · Reference only'}{p.stats.failed>0&&' · '+p.stats.failed+' failed'}</small>}
        </div>
        <Button icon="settings" label="Manage" href={'#plugins/'+encodeURIComponent(p.id)}/>
        {canUpdate(p)&&<UpdateResult plugin={p} check={check} api={api} run={run} reload={reload}/>}
      </li>;
    })}</ul>
    {drawer&&<Drawer wide={drawer==='connect'} title={drawer==='connect'?'Add an API source':'Install a plugin from a file'} busy={busy} notice={notice} close={()=>open(null)}>
      {drawer==='connect'?<ConnectSource state={state} api={api} run={run} done={done}/>:<UploadPlugin run={run} done={done}/>}
    </Drawer>}
  </Section>;
}

function Catalog({api,run,report,data,reload,busy,notice}){
  const [editing,setEditing]=useState(false);
  function edit(value){report('');setEditing(value);}
  const {catalog,loading,load}=usePluginCatalog(api);
  useEffect(()=>{load();},[data]);
  return <>
    <Section title="Available plugins" aria-busy={loading} actions={<><Button icon="settings" label="Repositories" onClick={()=>edit(true)}/>
        <Button icon="scan" label="Refresh" disabled={loading} onClick={load}/></>}>
      <CatalogErrors catalog={catalog} loading={loading}/>
      {!catalog?<p>Loading catalog …</p>:catalog.plugins.length?<ul className="cards">{catalog.plugins.map(p=><li key={p.repository+p.id}>
        <div className="card-main"><strong>{p.name}</strong>
          {p.pendingVersion?<Badge tone="accent">Installs at restart</Badge>:p.updateAvailable?<Badge tone="warn">Update {p.latestVersion}</Badge>:p.installedVersion?<Badge tone="ok">Installed</Badge>:!p.compatible&&<Badge tone="warn">Needs a newer server</Badge>}
          {p.description&&<small>{p.description}</small>}
          <small>{[p.latestVersion&&'Version '+p.latestVersion,p.author].filter(Boolean).join(' · ')}{p.sourceUrl&&<> · <a href={p.sourceUrl} target="_blank" rel="noreferrer">Source code</a></>}</small></div>
        <div className="actions">{!loading&&p.compatible&&!p.pendingVersion&&(!p.installedVersion||p.updateAvailable&&canUpdate(data.plugins.find(item=>item.id===p.id)))&&
          <CatalogAction entry={p} api={api} run={run} reload={reload}/>}</div>
      </li>)}</ul>:<p className="empty">No plugins listed.</p>}
    </Section>
    {editing&&<Drawer title="Repositories" busy={busy} notice={notice} close={()=>edit(false)}>
      <form key={data.repositories.join()} onSubmit={onSubmit(form=>run(async()=>{
        await api('plugins/repositories','PUT',{urls:form.get('urls').split('\n')});setEditing(false);await reload();
      },'Repositories saved.'))}>
        <label>Index URLs<textarea name="urls" defaultValue={data.repositories.join('\n')}/><small>One plugin index per line. The catalog lists plugins only; pacanido checks each download against the SHA-256 in its index.</small></label>
        <Button primary icon="save" label="Save repositories"/>
      </form></Drawer>}
  </>;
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

function UpdateCheck({plugin,api,run,reload}){
  const check=usePluginCatalog(api);
  return <Section title="Updates" hint={check.catalog?null:'Checks the plugin repositories for a newer compatible version.'} actions={<CheckUpdates check={check}/>}>
    <CatalogErrors {...check}/>
    <UpdateResult plugin={plugin} check={check} api={api} run={run} reload={reload}/>
  </Section>;
}

function UpdateFromFile({plugin,run,reload,report,busy,notice}){
  const [upload,setUpload]=useState(false);
  function edit(value){report('');setUpload(value);}
  return <Section title="Update from file" hint="Install a newer version of this plugin from a ZIP package."
    actions={<Button icon="file" label="Update from file" onClick={()=>edit(true)}/>}>
    {upload&&<Drawer title={'Update '+plugin.name} busy={busy} notice={notice} close={()=>edit(false)}>
      <UploadPlugin plugin={plugin} run={run} done={async()=>{setUpload(false);await reload();}}/>
    </Drawer>}
  </Section>;
}

/** Which tabs of a source's page have something to show. */
function availableTabs(plugin){
  const connection=plugin.connection,offers=name=>!!connection?.capabilities.capabilities.includes(name);
  const installed=plugin.status!=='pending',lookup=!connection||plugin.capabilities.matchers>0;
  return {
    overview:true,
    libraries:installed,
    browse:!!connection&&(offers('catalog')||offers('search')||offers('sync')||plugin.hasCache),
    settings:installed&&(lookup||plugin.settings.length>0)||canUpdate(plugin)||!!plugin.migration&&plugin.libraries.length>0||
      plugin.bundledProfiles.length>0||plugin.profileErrors.length>0||!!connection||!plugin.builtin
  };
}

function Overview({plugin,data,state,api,run,reload,change}){
  const path='plugins/'+encodeURIComponent(plugin.id);
  const lookup=!plugin.connection||plugin.capabilities.matchers>0,installed=plugin.status!=='pending';
  const names=new Map(state.libraries.map(l=>[l.id,l.name]));
  const used=plugin.libraries.map(id=>names.get(id)).filter(Boolean);
  const capabilities=[plugin.capabilities.matchers?'Metadata matching':null,...(plugin.connection?.capabilities.capabilities.filter(c=>['catalog','search','artwork','sync'].includes(c))||[]),
    plugin.capabilities.tasks.length&&'Scheduled tasks: '+plugin.capabilities.tasks.join(', '),plugin.capabilities.hashes.length&&'Hashes: '+plugin.capabilities.hashes.join(', '),
    plugin.capabilities.endpoints&&'Administration endpoints'].filter(Boolean);
  return <>
    {(!plugin.connection||data.safeMode)&&<RestartNotice data={data} api={api} run={run} reload={reload}/>}
    {plugin.error&&<p className="notice error">{plugin.error}</p>}
    {plugin.disabledReason&&<p className="notice error">{plugin.disabledReason}</p>}
    {plugin.description&&<p className="source-description">{plugin.description}</p>}
    {installed&&<Section title="Operation" hint={used.length?'Used by '+used.join(', ')+'.':'Not used by a library yet. Enable it under Libraries.'}
      actions={plugin.builtin?<Badge>Built in</Badge>:plugin.enabled?<Button icon="power" label="Disable" onClick={()=>change({enabled:false},'Source disabled.')}/>:
        <Button primary icon="power" label="Enable" onClick={()=>change({enabled:true},'Source enabled.')}/>}>
      {lookup?<>
        <dl className="stats source-stats">
          <div><dt>Imported</dt><dd>{plugin.stats.applied.toLocaleString()}</dd></div>
          <div><dt>To confirm</dt><dd>{plugin.stats.suggested.toLocaleString()}</dd></div>
          <div><dt>Without match</dt><dd>{plugin.stats.none.toLocaleString()}</dd></div>
          <div><dt>Failed</dt><dd>{plugin.stats.failed.toLocaleString()}</dd></div>
        </dl>
        <div className="actions"><Button icon="scan" label="Check unmatched files again" onClick={()=>run(async()=>{await api(path+'/recheck','POST');await reload();},'Unmatched files are checked again.')}/>
          {plugin.stats.suggested>0&&<Button label="Review suggestions" href={suggestionsHash(plugin.libraries[0])}/>}</div>
      </>:<p>This source provides reference records only. No file hashes are sent.</p>}
    </Section>}
    {plugin.connection&&<SourceConnection plugin={plugin} api={api} run={run} reload={reload}/>}
    {canUpdate(plugin)&&<UpdateCheck plugin={plugin} api={api} run={run} reload={reload}/>}
    {plugin.recentErrors.length>0&&<Section title="Recent errors">
      <ul className="cards">{plugin.recentErrors.map(e=><li key={e.file}><div className="card-main"><strong className="path">{e.fileName}</strong><small>{e.error}</small><small>{formatDate(e.at)}</small></div></li>)}</ul>
    </Section>}
    {plugin.tasks.length>0&&<Section title="Scheduled tasks">
      <ul className="cards">{plugin.tasks.map(t=><li key={t.name}><div className="card-main"><strong>{t.name}</strong>
        {t.lastError?<Badge tone="warn">Failed</Badge>:<Badge tone="ok">OK</Badge>}<small>{t.lastRun?'Last run '+formatDate(t.lastRun):'Not run yet'}{t.lastError&&' · '+t.lastError}</small></div></li>)}</ul>
    </Section>}
    <Section title="About">
      <dl className="facts">
        <div><dt>Version</dt><dd>{plugin.version||'–'}{plugin.builtin&&' · Updates with the server'}{plugin.pendingVersion&&plugin.pendingVersion!==plugin.version&&' · '+plugin.pendingVersion+' after restart'}</dd></div>
        <div><dt>Source ID</dt><dd><code>{plugin.id}</code></dd></div>
        {plugin.author&&<div><dt>Author</dt><dd>{plugin.author}</dd></div>}
        {plugin.sourceUrl&&<div><dt>Source code</dt><dd><a href={plugin.sourceUrl} target="_blank" rel="noreferrer">{plugin.sourceUrl}</a></dd></div>}
        <div><dt>Provides</dt><dd>{capabilities.join(' · ')||'–'}</dd></div>
        {installed&&<div><dt>Videos</dt><dd>{plural(plugin.ownedVideos,'video belongs','videos belong')} to this source</dd></div>}
        {plugin.profiles&&!plugin.profiles.includes('*')&&<div><dt>Profiles</dt><dd>{plugin.profiles.join(', ')}</dd></div>}
      </dl>
    </Section>
  </>;
}

function Libraries({plugin,state,api,run,reload}){
  const path='plugins/'+encodeURIComponent(plugin.id);
  const offers=name=>!!plugin.connection?.capabilities.capabilities.includes(name);
  const cache=!!plugin.connection&&(offers('sync')||plugin.hasCache);
  if(!state.libraries.length)return <p className="empty">No libraries yet. <a href="#libraries/new">Add a library</a> first.</p>;
  return <>
    <p className="hint">This source runs in the libraries where it is enabled. Change its priority on each library's Metadata tab.</p>
    {state.libraries.map(l=>{
      const enabled=plugin.libraries.includes(l.id);
      return <Section key={l.id} title={l.name} className="source-library"
        actions={<Button icon="settings" label="Library sources" href={'#libraries/'+l.id+'/metadata'}/>}>
        {plugin.connection?<MatchingMode label="Matching" available={plugin.matchingModes} value={plugin.libraryModes[l.id]||''} disable onChange={async mode=>{
          if(!mode&&!await ask({title:'Disable this source for '+l.name+'?',body:'Its local reference catalog for this library is cleared.',confirm:'Disable',danger:true}))return;
          run(async()=>{await api(path+'/libraries/'+l.id,'PUT',{enabled:!!mode,matchMode:mode||null});await reload();},'Library saved.');
        }}/>:<label><input type="checkbox" checked={enabled} onChange={e=>run(async()=>{
          await api(path+'/libraries/'+l.id,'PUT',{enabled:e.target.checked});await reload();},'Libraries saved.')}/>
          <span>Enabled in {l.name}<small>{enabled?'Runs when files of this library are scanned.':'Turn on to run this source for this library.'}</small></span></label>}
        {cache&&enabled&&<LibraryCatalog plugin={plugin} library={l} api={api} run={run}/>}
      </Section>;
    })}
  </>;
}

function Browse({plugin,state,api,run}){
  const offers=name=>plugin.connection.capabilities.capabilities.includes(name);
  return <>
    {(offers('catalog')||offers('search'))&&<CatalogPreview plugin={plugin} api={api} run={run}/>}
    {(offers('sync')||plugin.hasCache)&&<LocalRecords plugin={plugin} libraries={state.libraries} api={api}/>}
  </>;
}

function Settings({plugin,data,api,run,reload,report,busy,notice,change}){
  const id=plugin.id,path='plugins/'+encodeURIComponent(id);
  const lookup=!plugin.connection||plugin.capabilities.matchers>0,installed=plugin.status!=='pending';
  return <>
    {!plugin.connection&&<RestartNotice data={data} api={api} run={run} reload={reload}/>}
    {installed&&(lookup||plugin.settings.length>0)&&<Section title="Settings">
      <form key={JSON.stringify(plugin.settings)+plugin.autoApply+plugin.recheckDays} onSubmit={onSubmit((form,element)=>{
        const matching={autoApply:form.has('autoApply'),...(form.has('recheckDays')&&{recheckDays:Number(form.get('recheckDays'))})};
        const settings={};
        for(const s of plugin.settings){
          if(s.type==='boolean')settings[s.key]=form.has(s.key);
          else if(s.type==='number')settings[s.key]=form.get(s.key)===''?null:Number(form.get(s.key));
          else settings[s.key]=form.get(s.key);
        }
        if(plugin.connection&&settings.apiKey){
          run(async()=>{
            await api('metadata-sources/'+encodeURIComponent(id)+'/refresh','POST',{apiKey:settings.apiKey,autoApply:form.has('autoApply')});
            await api(path,'PATCH',matching);
            element.reset();await reload();
          },'New API key verified and saved.');
        }else change({settings,...matching},'Settings saved.');
      })}>
        {plugin.settings.map(s=><SettingField key={s.key} setting={s}/>)}
        {lookup&&<fieldset className="options"><legend>Matches</legend>
          <label><input type="checkbox" name="autoApply" defaultChecked={plugin.autoApply}/><span>Import exact matches automatically<small>Otherwise every match waits under Suggestions in the catalog until you accept it.</small></span></label>
        </fieldset>}
        {lookup&&plugin.connection&&<label>Check files without a match again
          <select name="recheckDays" defaultValue={plugin.recheckDays}><option value="0">Never</option><option value="7">Every week</option><option value="30">Every month</option></select>
          <small>For libraries that use Remote lookup. The source may learn a file’s hash after the file was checked. A local hash index and an offline copy notice that with each synchronization.</small></label>}
        <Button primary icon="save" label="Save settings"/>
      </form>
    </Section>}
    {canUpdate(plugin)&&<UpdateFromFile plugin={plugin} run={run} reload={reload} report={report} busy={busy} notice={notice}/>}
    {plugin.migration&&plugin.libraries.length>0&&<MigrateLookup plugin={plugin} api={api} run={run} suggestions={suggestionsHash(plugin.libraries[0])}/>}
    {(plugin.bundledProfiles.length>0||plugin.profileErrors.length>0)&&<Section title="Profiles in the package" hint={<>All profiles are listed under <a href="#system/profiles">System → Profiles</a>.</>}>
      <ul className="plain-list">{plugin.bundledProfiles.map(p=><li key={p.id}>{p.name} <code>{p.id}</code> · {revisionLabel(p)}</li>)}</ul>
      {plugin.profileErrors.map(e=><p key={e} className="notice error">{e}</p>)}</Section>}
    {plugin.connection&&<Section danger title="Remove source" hint="Removing this connection erases its key, suggestions and local reference catalogs. Imported videos keep their metadata and lose their owner.">
      <div><Button danger icon="trash" label="Remove source…" onClick={async()=>{
        if(await ask({title:'Remove '+plugin.name+'?',body:'Erases its key, suggestions and local reference catalogs. Imported videos keep their metadata and lose their owner.',confirm:'Remove source',danger:true}))run(async()=>{await api('metadata-sources/'+encodeURIComponent(id),'DELETE');location.hash='#plugins';},'Source removed.');
      }}/></div></Section>}
    {!plugin.builtin&&!plugin.connection&&<Section danger title="Remove plugin" hint="Removes the plugin at the next restart. Metadata it imported stays in the libraries; its videos no longer have an owner and other plugins can take them over. Its profiles stay in the catalog.">
      <div><Button danger icon="trash" label="Remove…" disabled={plugin.removalPending} onClick={async()=>{
        if(await ask({title:'Remove '+plugin.name+'?',body:'The plugin is removed at the next restart. Its videos no longer have an owner.',confirm:'Remove plugin',danger:true}))run(async()=>{await api(path,'DELETE');await reload();},'The plugin is removed at the next restart.');
      }}/></div></Section>}
  </>;
}

function Detail({id,tab,state,api,run,data,reload,report,busy,notice}){
  const plugin=data.plugins.find(p=>p.id===id);
  const base='#plugins/'+encodeURIComponent(id);
  const tabs=plugin?availableTabs(plugin):{overview:true};
  // A tab without content, such as Browse of a plugin, falls back to the overview.
  useEffect(()=>{if(plugin&&!tabs[tab])location.replace(base);},[plugin&&tabs[tab]]);
  if(!plugin)return <div className="empty-page"><h1>Source not found</h1><p><a href="#plugins">Back to metadata sources</a></p></div>;
  const current=tabs[tab]?tab:'overview';
  const path='plugins/'+encodeURIComponent(id);
  const change=(body,message)=>run(async()=>{await api(path,'PATCH',body);await reload();},message);
  const props={plugin,data,state,api,run,reload,report,busy,notice,change};
  const items=Object.entries(sourceTabs).filter(([key])=>tabs[key]).map(([key,label])=>[key==='overview'?base:base+'/'+key,label,key]);
  return <>
    <header className="page-heading"><a className="back" href="#plugins"><Glyph icon="back"/>Metadata sources</a>
      <div className="heading"><h1>{plugin.name}</h1><Status plugin={plugin}/></div></header>
    {items.length>1&&<Tabs label={plugin.name+' sections'} current={current} items={items}/>}
    <Notice notice={notice}/>
    <div className="stack">{current==='libraries'?<Libraries {...props}/>:current==='browse'?<Browse {...props}/>:
      current==='settings'?<Settings {...props}/>:<Overview {...props}/>}</div>
  </>;
}

export function Plugins({tab,id,sourceTab,state,api,run,report,busy,notice}){
  const [data,reload]=usePlugins(api,report);
  const props={state,api,run,report,data,reload,busy,notice};
  if(id)return data?<Detail id={id} tab={sourceTab} {...props}/>:<p>Loading source …</p>;
  if(tab==='catalog')return <>
    <header className="page-heading"><a className="back" href="#plugins"><Glyph icon="back"/>Metadata sources</a><h1>Plugin catalog</h1></header>
    <Notice notice={notice}/>
    <div className="stack">{data?<><RestartNotice {...props}/><Catalog {...props}/></>:<p>Loading metadata sources …</p>}</div>
  </>;
  return <>
    <header className="page-heading"><h1>Metadata sources</h1></header>
    <Notice notice={notice}/>
    <div className="stack">{data?<><RestartNotice {...props}/><Sources {...props}/></>:<p>Loading metadata sources …</p>}</div>
  </>;
}
