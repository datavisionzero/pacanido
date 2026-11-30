import {Settings} from './settings.jsx';
import {QRCodeSVG} from 'qrcode.react';
import React,{useEffect,useState} from 'react';
import {createRoot} from 'react-dom/client';

async function api(path,method='GET',body) {
  const response=await fetch('/admin/'+path,{method,headers:{'Content-Type':'application/json','X-Pacanido-Request':'admin'},body:JSON.stringify(body)});
  if(!response.ok) throw new Error((await response.json()).message);
  const text=await response.text();
  return text ? JSON.parse(text) : null;
}
function Field({name,label,type='text',defaultValue,autoComplete}) {
  return <label>{label}<input required {...{name,type,defaultValue,autoComplete}}/></label>;
}
function Console() {
  const [state,setState]=useState(null), [message,setMessage]=useState(''), [key,setKey]=useState('');
  async function refresh() {setState(await api('status'));}
  useEffect(()=>{refresh().catch(()=>{});},[]);
  function submit(fn) {
    return async event=>{
      event.preventDefault();
      const form=event.currentTarget, data=Object.fromEntries(new FormData(form));
      try {setMessage('');await fn(data);await refresh();form.reset();}
      catch(error){setMessage(error.message);}
    };
  }
  const [demo,setDemo]=useState(null);
  useEffect(()=>{fetch('/api/discovery').then(r=>r.json()).then(r=>setDemo(r.demo)).catch(()=>{});},[state]);
  const select=(name,label,options)=><label>{label}<select name={name} required>{options.map(row=><option key={row.id} value={row.id}>{row.name}</option>)}</select></label>;
  return <main><h1>pacanido {demo && <small>DEMO</small>}</h1>{demo&&<p>Visitors share activity until {new Date(demo.nextReset*1000).toLocaleString()}. Player credentials: {demo.username} / {demo.password}</p>}{!state ?
    <form onSubmit={submit(data=>api('login','POST',data))}><h2>Administration</h2><Field name="username" label="Username" autoComplete="username"/><Field name="password" label="Password" type="password" autoComplete="current-password"/><button>Sign in</button></form>
    : <><p>{state.baseUrl} · {state.version}</p>{state.baseUrl&&<QRCodeSVG value={state.baseUrl} size={96} marginSize={4} title="Server address"/>}<h2>Libraries</h2>
    {state.libraries.map(lib=><article key={lib.id}><strong>{lib.name}</strong><p><code>{lib.id}</code></p><p>{lib.discovered} files · {lib.assigned} assigned · {lib.playable} playable videos</p>
    {state.grants.filter(g=>g.library===lib.id).map(g=><p key={g.name}>{g.name} · {g.active?(g.writable?'Read and write':'Read only'):'Disabled'}</p>)}
    {state.folders.filter(f=>f.library===lib.id).map(f=><p key={f.id}>{f.path} · {f.activeScan?'Scanning · '+f.scanFiles+' files':f.lastScan ? (f.reachable?'Reachable':'Unavailable'):'Scan pending'}{f.lastSuccessfulScan?' · Last successful scan '+new Date(f.lastSuccessfulScan*1000).toLocaleString():''}</p>)}
    <button onClick={()=>api('libraries/'+lib.id+'/scan','POST').then(refresh).catch(e=>setMessage(e.message))}>Scan now</button></article>)}
    <button onClick={()=>refresh().catch(e=>setMessage(e.message))}>Refresh inventory</button>
    <form onSubmit={submit(({name,folder})=>api('libraries','POST',{name,folders:[folder]}))}><h2>Add library</h2><Field name="name" label="Library name"/><Field name="folder" label="Mounted folder" defaultValue="/media"/><button>Create library</button></form>
    <form onSubmit={submit(data=>api('users','POST',data))}><h2>Add user</h2><Field name="username" label="Username"/><Field name="password" label="Passphrase (15 characters minimum)" type="password" autoComplete="new-password"/><button>Create account</button></form>
    <form onSubmit={submit(async data=>setKey((await api('providers','POST',data)).token))}><h2>Add provider</h2><Field name="name" label="Provider name"/><button>Issue API key</button>{key&&<p>Copy the API key now.<br/><code>{key}</code></p>}</form>
    {state.providers.map(p=><article key={p.id}><strong>{p.name}</strong><p>Key {p.keyId} · {p.lastUsed?'Last used '+new Date(p.lastUsed*1000).toLocaleString():'Unused'}</p>
    <button onClick={async()=>{try{setKey((await api('providers/'+p.id+'/rotate','POST')).token);await refresh();}catch(e){setMessage(e.message);}}}>Replace key</button>
    <button onClick={async()=>{try{await api('providers/'+p.id+'/enabled','PUT',{enabled:!p.active});await refresh();}catch(e){setMessage(e.message);}}}>{p.active?'Disable':'Enable'} provider</button></article>)}
    {['user','provider'].map(kind=><form key={kind} onSubmit={submit(data=>api('libraries/'+data.library+'/grants/'+kind+'/'+data.id,'PUT',{enabled:data.access!=='none',writable:data.access==='write'}))}>
    <h2>{kind==='user'?'User':'Provider'} access</h2>{select('library','Library',state.libraries)}{select('id','Account',kind==='user'?state.users:state.providers)}
    <label>Access<select name="access"><option value="none">None</option><option value="read">Read</option>{kind==='provider'&&<option value="write">Read and write</option>}</select></label><button>Apply grant</button></form>)}
    <form onSubmit={submit(data=>api('demo','PUT',{enabled:data.enabled==='on',libraries:new FormData(document.getElementById('demo-settings')).getAll('libraries'),intervalSeconds:Number(data.interval)}))} id="demo-settings"><h2>Demo mode</h2><label>Enable demo<input type="checkbox" name="enabled" defaultChecked={Boolean(demo)}/></label><label>Showcase libraries<select name="libraries" multiple>{state.libraries.map(l=><option key={l.id} value={l.id}>{l.name}</option>)}</select></label><Field name="interval" type="number" label="Reset interval in seconds" defaultValue="86400"/><button>Apply demo settings</button></form>
    <Settings {...{state,api,refresh}} report={setMessage}/>
    <button onClick={()=>api('logout','POST').then(()=>{setState(null);setKey('');}).catch(e=>setMessage(e.message))}>Sign out</button></>}
    <p role="status">{message}</p><a href="/player.html">Open library player</a> · <a href="/recover.html">Recover account</a></main>;
}
createRoot(document.getElementById('root')).render(<Console/>);
