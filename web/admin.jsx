import React,{useEffect,useRef,useState} from 'react';
import {createRoot} from 'react-dom/client';
import {QRCodeSVG} from 'qrcode.react';
import {Settings} from './settings.jsx';
import {Setup,AccessList,Inventory} from './library.jsx';

const pages={libraries:'Libraries',users:'Users',providers:'Providers',system:'System'};
const tabs={inventory:'Inventory',folders:'Folders',access:'Access'};
async function api(path,method='GET',body) {
  const r=await fetch('/admin/'+path,{method,headers:{'Content-Type':'application/json','X-Pacanido-Request':'admin'},body:JSON.stringify(body)});
  const text=await r.text();
  if(!r.ok)throw Object.assign(new Error(text&&r.headers.get('Content-Type')?.includes('json')?JSON.parse(text).message:'Request failed ('+r.status+').'),{status:r.status});
  return text?JSON.parse(text):null;
}
const icons={
  libraries:'M3 4h4v16H3z M10 4h4v16h-4z M16 5l4-1 3 15-4 1z',
  users:'M16 20v-2a5 5 0 0 0-5-5H9a5 5 0 0 0-5 5v2 M14 7a4 4 0 1 1-8 0 4 4 0 0 1 8 0 M17 4a4 4 0 0 1 0 7m1 3c2 0 3 2 3 4v2',
  providers:'M8 3v5m8-5v5M5 8h14v2a7 7 0 0 1-14 0z M12 17v5',
  system:'M3 6h8m5 0h5M3 17h3m5 0h10 M15 6a2 2 0 1 1-4 0 2 2 0 0 1 4 0 M10 17a2 2 0 1 1-4 0 2 2 0 0 1 4 0',
  player:'M6 3l14 9-14 9z',logout:'M10 3H4v18h6m4-14 5 5-5 5m-6-5h11'
};
function Icon({name}){return <svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round"><path d={icons[name]}/></svg>;}
function Brand(){return <span className="brand"><i aria-hidden="true"/>pacanido</span>;}
function Fields({password=false}){return <><label>Username<input required name="username" autoComplete="username"/></label>
  <label>{password?'Passphrase (at least 15 characters)':'Password'}<input required name="password" type="password" minLength={password?15:1} autoComplete={password?'new-password':'current-password'}/></label></>;}
function Console(){
  const [state,setState]=useState(null),[loading,setLoading]=useState(true),[route,setRoute]=useState(location.hash.slice(1));
  const [message,report]=useState(''),[busy,setBusy]=useState(false),[secret,setSecret]=useState('');
  const lock=useRef(false), generation=useRef(0), main=useRef(null);
  async function refresh(){
    const seq=++generation.current;
    try{const result=await api('status');if(seq===generation.current)setState(result);}
    catch(e){if(seq===generation.current&&[401,403].includes(e.status))setState(null);throw e;}
  }
  useEffect(()=>{
    refresh().catch(e=>{if(![401,403].includes(e.status))report(e.message);}).finally(()=>setLoading(false));
    function change(){setRoute(location.hash.slice(1));report('');setSecret('');main.current?.focus();}
    window.addEventListener('hashchange',change);return ()=>window.removeEventListener('hashchange',change);
  },[]);
  const [page='libraries',id,tab='inventory']=route.split('/').filter(Boolean);
  const lib=state?.libraries.find(l=>l.id===id), first=state?.libraries.length===0;
  useEffect(()=>{
    if(!lib||tab!=='inventory')return;
    const timer=setInterval(()=>{if(!document.hidden&&!lock.current)refresh().catch(e=>report(e.message));},4000);
    return ()=>clearInterval(timer);
  },[lib?.id,tab]);
  const title=lib?.name||pages[page]||'Administration';
  useEffect(()=>{document.title=title+' · pacanido';},[title]);
  async function run(work,success='Saved.'){
    if(lock.current)return;
    lock.current=true;setBusy(true);report('');
    try{await work();await refresh();report(success);}
    catch(e){report(e.message);}
    finally{lock.current=false;setBusy(false);}
  }
  function submit(work){
    return e=>{e.preventDefault();const form=e.currentTarget,data=new FormData(form);
      run(async()=>{await work(Object.fromEntries(data),data);form.reset();});};
  }
  const settings=area=><Settings key={lib?.id||area} {...{state,api,refresh,report,area,lib}}/>;
  const access=lib&&<AccessList {...{lib,state}} save={(kind,account,value)=>run(()=>api('libraries/'+id+'/grants/'+kind+'/'+account,'PUT',{enabled:value!=='none',writable:value==='write'}),'Access updated.')}/>;
  const demo=state?.demoSettings;
  async function logout(){try{await api('logout','POST');generation.current++;setState(null);setSecret('');report('');location.hash='';}catch(e){report(e.message);}}
  return <div className="shell"><aside><header><Brand/></header>
    <nav aria-label="Main navigation">{Object.entries(pages).map(([key,label])=><a key={key} href={'#'+key} aria-current={page===key?'page':undefined}><Icon name={key}/>{label}</a>)}</nav>
    <footer><a href="/player.html"><Icon name="player"/>Open player</a>{state&&<button onClick={logout}><Icon name="logout"/>Sign out</button>}</footer></aside>
    <main ref={main} tabIndex="-1">{loading?<p>Loading administration …</p>:!state?<div className="signin"><h1>{title}</h1><h2>Sign in to the admin console</h2><form onSubmit={submit(data=>api('login','POST',data))}><Fields/><button disabled={busy}>Sign in</button></form><a href="/recover.html">Recover account</a><p role="status">{message}</p></div>:<><p className="notice" role="status">{message}</p><fieldset disabled={busy}>
    {page==='libraries'&&(id==='new'||(first&&!id))?<Setup first={first} create={(name,folder)=>run(async()=>{const res=await api('libraries','POST',{name,folders:[folder]});await refresh();location.hash='libraries/'+res.id+'/setup';},'')}/>:
    page==='libraries'&&!id?<><div className="heading"><h1>Libraries</h1><a className="primary" href="#libraries/new">Add library</a></div>
      <div className="listhead">Media inventory</div>{state.libraries.map(l=><a className="library" key={l.id} href={'#libraries/'+l.id+'/inventory'}><div><strong>{l.name}</strong><small>{state.folders.filter(f=>f.library===l.id&&!f.removed).map(f=>f.path).join(' · ')||'No media folder'}</small></div><span>{l.playable} playable {l.playable===1?'video':'videos'}</span><b aria-hidden="true">›</b></a>)}</>:
    page==='libraries'&&lib&&(tabs[tab]||tab==='setup')?<><a className="back" href="#libraries">All libraries</a><h1>{lib.name}</h1>
      {tab==='setup'?<><p className="steps">Step 3 of 3 · Choose access</p><p>The first scan is scheduled. Choose who can access this library. You can change access later.</p>{access}<a className="primary" href={'#libraries/'+id+'/inventory'}>Finish setup</a></>:
      <><nav className="tabs" aria-label="Library sections">{Object.entries(tabs).map(([key,label])=><a key={key} href={'#libraries/'+id+'/'+key} aria-current={tab===key?'page':undefined}>{label}</a>)}</nav>
      {tab==='inventory'?<Inventory {...{state,lib}} scan={()=>run(()=>api('libraries/'+id+'/scan','POST'),'Scan requested.')}/>:tab==='access'?access:settings('folders')}</>}</>:
    page==='users'?<><h1>Users</h1><form onSubmit={submit(data=>api('users','POST',data))}><h2>Add user</h2><Fields password/><button>Create account</button></form>{settings('users')}</>:
    page==='providers'?<><h1>Providers</h1><form onSubmit={submit(async data=>setSecret((await api('providers','POST',data)).token))}><h2>Add provider</h2><label>Provider name<input required name="name"/></label><button>Issue API key</button></form>
    {secret&&<p className="key">Copy the new API key now<br/><code>{secret}</code></p>}
    {state.providers.map(p=><article key={p.id}><h2>{p.name}</h2><p>{p.active?'Active':'Disabled'} · Key {p.keyId} · {p.lastUsed?'Last used on '+new Date(p.lastUsed*1000).toLocaleDateString('en'):'Never used'}</p>
    <button className="quiet" onClick={()=>{if(confirm('Replace the current key for '+p.name+'?'))run(async()=>setSecret((await api('providers/'+p.id+'/rotate','POST')).token));}}>Replace key</button>
    <button className="quiet" onClick={()=>run(()=>api('providers/'+p.id+'/enabled','PUT',{enabled:!p.active}))}>{p.active?'Disable':'Enable'}</button></article>)}</>:
    page==='system'?<><h1>System</h1>{settings('system')}<details><summary>Server address and version</summary><p>{state.baseUrl} · {state.version}</p>{state.baseUrl&&<QRCodeSVG value={state.baseUrl} size={96} marginSize={4} title="Server address"/>}</details>
    <details><summary>Demo mode</summary><form key={demo?.user||'off'} onSubmit={submit((data,fields)=>api('demo','PUT',{enabled:fields.has('enabled'),libraries:fields.getAll('libraries'),intervalSeconds:Number(data.interval)}))}><label><input type="checkbox" name="enabled" defaultChecked={!!demo}/> Enable demo</label>
    <h3>Showcase libraries</h3>{state.libraries.map(l=><label key={l.id}><input name="libraries" type="checkbox" value={l.id} defaultChecked={state.userGrants.some(g=>g.id===demo?.user&&g.library===l.id)}/> {l.name}</label>)}<label>Reset interval in seconds<input type="number" required min="1" name="interval" defaultValue={demo?.interval||86400}/></label><button>Save demo settings</button></form></details></>:
    <><h1>Page not found</h1><a href="#libraries">Go to libraries</a></>}
    </fieldset></>}</main></div>;
}
createRoot(document.getElementById('root')).render(<Console/>);
