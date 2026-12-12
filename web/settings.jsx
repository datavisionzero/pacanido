import {Badge,Button,Duration,formatDate,onSubmit} from './actions.jsx';
import {folderStatus} from './library.jsx';
import {QRCodeSVG} from 'qrcode.react';
import {PhonePairing} from './phone-pairing.jsx';
import React,{useEffect,useRef,useState} from 'react';

function FolderBrowser({api,report,root,add,cancel}){
  const [path,setPath]=useState(null),[children,setChildren]=useState([]),[loading,setLoading]=useState(false);
  // Only the folder opened last may update the list, whatever order the responses arrive in.
  const generation=useRef(0);
  async function open(next){
    const seq=++generation.current;
    setLoading(true);
    try{const rows=await api('folders?path='+encodeURIComponent(next));if(seq===generation.current){setChildren(rows);setPath(next);}}
    catch(e){if(seq===generation.current)report(e.message,'error');}
    finally{if(seq===generation.current)setLoading(false);}
  }
  useEffect(()=>{open(root);return ()=>{generation.current++;};},[root]);
  const crumbs=path?[root,...path.slice(root.length).split('/').filter(Boolean)]:[];
  return <section className="browser" aria-label="Folder browser" aria-busy={loading}>
    <nav className="crumbs" aria-label="Folder location">{crumbs.map((part,index)=>{
      const target=index===0?root:root.replace(/\/$/,'')+'/'+crumbs.slice(1,index+1).join('/');
      return <React.Fragment key={target}>{index>0&&<span aria-hidden="true">/</span>}
        {target===path?<span aria-current="location">{part}</span>:<button type="button" className="link" onClick={()=>open(target)}>{part}</button>}</React.Fragment>;
    })}</nav>
    <ul className="folder-list">{children.map(d=><li key={d.path}><button type="button" className="row-button" onClick={()=>open(d.path)}>{d.name}</button></li>)}
      {path&&!children.length&&<li className="empty">No subfolders.</li>}</ul>
    <div className="actions"><Button primary icon="add" type="button" label="Add this folder" disabled={!path} onClick={()=>add(path)}/>
      <Button type="button" label="Cancel" onClick={cancel}/></div>
  </section>;
}

export function Folders({state,api,run,report,lib}){
  const [browsing,setBrowsing]=useState(false),[editing,setEditing]=useState(null);
  const folders=state.folders.filter(f=>f.library===lib.id&&!f.removed);
  const base='libraries/'+lib.id+'/folders';
  return <>
    <section className="group"><div className="heading"><h2>Folders in this library</h2>
      {!browsing&&<Button icon="add" label="Add folder" onClick={()=>setBrowsing(true)}/>}</div>
      {browsing&&<FolderBrowser api={api} report={report} root={state.mediaRoot||'/media'} cancel={()=>setBrowsing(false)}
        add={path=>run(async()=>{await api(base,'POST',{path});setBrowsing(false);},'Folder added.')}/>}
      {folders.length?<ul className="cards">{folders.map(f=>{
        const exclusions=JSON.parse(f.exclusions);
        return <li key={f.id}>{editing===f.id?<form onSubmit={onSubmit(data=>run(async()=>{
          await api(base+'/'+f.id,'PUT',{path:data.get('path'),exclude:data.get('exclude').split('\n').map(s=>s.trim()).filter(Boolean)});setEditing(null);
        },'Folder saved.'))}>
          <label>Folder path<input name="path" required defaultValue={f.path}/></label>
          <label>Excluded subdirectories<textarea name="exclude" defaultValue={exclusions.join('\n')}/><small>One path per line, relative to the folder.</small></label>
          <div className="actions"><Button primary icon="save" label="Save folder"/><Button type="button" label="Cancel" onClick={()=>setEditing(null)}/></div>
        </form>:<>
          <div className="card-main"><strong className="path">{f.path}</strong>{folderStatus(f)}
            <small>{exclusions.length?exclusions.length+' excluded '+(exclusions.length===1?'subdirectory':'subdirectories'):'No exclusions'}</small></div>
          <div className="actions"><Button icon="edit" label="Edit" onClick={()=>setEditing(f.id)}/>
            <Button danger icon="trash" label="Remove…" onClick={()=>{
              if(confirm('Remove '+f.path+' from '+lib.name+'? Files on disk stay untouched.'))run(()=>api(base+'/'+f.id,'DELETE'),'Folder removed.');
            }}/></div></>}</li>;
      })}</ul>:!browsing&&<p className="empty">No media folders yet.</p>}
    </section>
  </>;
}

export function ScanSettings({api,run,lib}){
  return <form onSubmit={onSubmit(data=>run(()=>api('libraries/'+lib.id+'/processing','PATCH',{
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
  </form>;
}

export function GeneralSettings({api,run,lib}){
  return <>
    <form onSubmit={onSubmit(data=>run(()=>api('libraries/'+lib.id+'/processing','PATCH',{name:data.get('name')}),'Name saved.'))}>
      <label>Display name<input name="name" required defaultValue={lib.name}/></label><Button primary icon="save" label="Save name"/>
    </form>
    <dl className="facts"><div><dt>Library ID</dt><dd><code>{lib.id}</code></dd></div></dl>
    <section className="group danger-zone"><h2>Delete library</h2><p>Removes the library and its {lib.videoCount} catalog videos. Original media files stay on disk.</p>
      <Button danger icon="trash" label="Delete library…" onClick={()=>{
        if(confirm('Delete '+lib.name+' with '+lib.discovered+' files and '+lib.videoCount+' catalog videos?'))
          run(async()=>{await api('libraries/'+lib.id+'?confirm=true','DELETE');location.hash='libraries';},'');
      }}/>
    </section>
  </>;
}

const available=(ok,yes,no)=>ok?<Badge tone="ok">{yes}</Badge>:<Badge tone="warn">{no}</Badge>;

export function Processing({state,api,run}){
  return <>
    <dl className="facts">
      <div><dt>FFprobe</dt><dd>{available(state.setup.ffprobe,'Available','Missing')}</dd></div>
      <div><dt>FFmpeg</dt><dd>{available(state.setup.ffmpeg,'Available','Missing')}</dd></div>
      <div><dt>Data volume</dt><dd>{available(state.setup.dataWritable,'Writable','Unavailable')}</dd></div>
      <div><dt>Awaiting analysis</dt><dd>{state.pendingJobs} file {state.pendingJobs===1?'version':'versions'}</dd></div>
    </dl>
    <form onSubmit={onSubmit(data=>run(()=>api('processing','PUT',{paused:data.has('paused'),concurrency:Number(data.get('concurrency'))}),'Processing settings saved.'))}>
      <label><input type="checkbox" name="paused" defaultChecked={Boolean(state.worker.paused)}/><span>Pause intensive jobs<small>Analysis and image generation wait until resumed.</small></span></label>
      <label>Concurrent workers<input type="number" min="1" max="32" name="concurrency" defaultValue={state.worker.concurrency}/></label>
      <Button primary icon="save" label="Save processing settings"/>
    </form>
  </>;
}

export function ErrorLog({state,api,run}){
  if(!state.errors.length)return <p className="empty">No failed jobs.</p>;
  return <ul className="cards">{state.errors.map(e=><li key={e.id+e.step+e.reason}>
    <div className="card-main"><strong className="path">{e.rel}</strong><Badge tone="warn">{e.step}</Badge><small>{e.reason}</small></div>
    <Button icon="scan" label="Retry" onClick={()=>run(()=>api('files/'+e.id+'/retry?step='+e.step,'POST'),'Retry scheduled.')}/>
  </li>)}</ul>;
}

export function Server({state,api}){
  return <>
    <dl className="facts">
      <div><dt>Server address</dt><dd>{state.baseUrl?<code>{state.baseUrl}</code>:<Badge tone="warn">Not configured</Badge>}</dd></div>
      <div><dt>Media root</dt><dd><code>{state.mediaRoot}</code></dd></div>
      <div><dt>Version</dt><dd>{state.version}</dd></div>
    </dl>
    <section>
      <a className="button quiet" href="/pair.html">Connect a TV or app</a>
      <p>Enter the six digits here, or scan the QR code on the TV with your phone’s camera.</p>
    </section>
    <PhonePairing issue={()=>api('device/phone-code','POST')} revoke={keepalive=>api('device/phone-code','DELETE',undefined,keepalive)}/>
    {state.baseUrl?<figure className="qr"><QRCodeSVG value={state.baseUrl} size={128} marginSize={4} title="Server address"/><figcaption>Scan to open this server on another device.</figcaption></figure>:
      <p className="callout">Set <code>PACANIDO_BASE_URL</code> to the address other devices use to reach this server and restart it. Playback links and device pairing use this address.</p>}
  </>;
}

export function Demo({state,api,run}){
  const demo=state.demoSettings;
  const [enabled,setEnabled]=useState(!!demo);
  return <form key={demo?.user||'off'} onSubmit={onSubmit(data=>run(()=>api('demo','PUT',enabled?
    {enabled:true,libraries:data.getAll('libraries'),intervalSeconds:Number(data.get('interval'))}:{enabled:false,libraries:[]}),'Demo settings saved.'))}>
    <label><input type="checkbox" checked={enabled} onChange={e=>setEnabled(e.target.checked)}/><span>Enable demo<small>Creates a guest account that resets on a schedule.</small></span></label>
    {demo&&<p className="hint">Next reset · {formatDate(demo.nextReset)}</p>}
    <fieldset className="options" disabled={!enabled}><legend>Showcase libraries</legend>
      {state.libraries.map(l=><label key={l.id}><input name="libraries" type="checkbox" value={l.id} defaultChecked={state.userGrants.some(g=>g.id===demo?.user&&g.library===l.id)}/><span>{l.name}</span></label>)}
      {!state.libraries.length&&<p className="empty">No libraries yet.</p>}
    </fieldset>
    <fieldset className="plain" disabled={!enabled}><Duration label="Reset every" name="interval" seconds={demo?.interval||86400}/></fieldset>
    <Button primary icon="save" label="Save demo settings"/>
  </form>;
}
