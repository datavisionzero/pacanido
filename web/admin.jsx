import React,{useEffect,useRef,useState} from 'react';
import {createRoot} from 'react-dom/client';
import {QRCodeSVG} from 'qrcode.react';
import {UserAccount} from './user.jsx';
import {Directory} from './directory.jsx';
import {Action} from './actions.jsx';
import {Provider} from './provider.jsx';
import {Settings} from './settings.jsx';
import {Setup,AccessList,Inventory} from './library.jsx';

const pages={libraries:'Libraries',users:'Users',providers:'Providers',system:'System'};
const librarySections={inventory:'Inventory',folders:'Media folders',scan:'Scan & previews',access:'Access',general:'General'};
const userSections={details:'Account',permissions:'Edit role',recovery:'Recover account'};
const providerSections={overview:'Overview',keys:'API keys'};
const systemSections={server:'Server',processing:'Processing',errors:'Error log',demo:'Demo mode'};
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
function showDrawer(node){if(node&&!node.open)node.showModal();}
function Drawer({title,busy,close,message,children}){
  return <dialog className="editor" aria-labelledby="editor-title" ref={showDrawer}
    onCancel={event=>{event.preventDefault();if(!busy)close();}}>
    <header className="drawer-heading"><h2 id="editor-title">{title}</h2>
      <Action type="button" icon="close" label="Close" disabled={busy} onClick={close}/></header>
    <p className="notice" role="status">{message}</p>{children}
  </dialog>;
}
function Console(){
  const [state,setState]=useState(null),[loading,setLoading]=useState(true),[route,setRoute]=useState(location.hash.slice(1));
  const [message,report]=useState(''),[busy,setBusy]=useState(false),[menuOpen,setMenuOpen]=useState(false);
  const returnTo=useRef(null);
  const [signInOpen,setSignInOpen]=useState(true);
  const lock=useRef(false), generation=useRef(0), main=useRef(null),menuButton=useRef(null);
  async function refresh(){
    const seq=++generation.current;
    try{const result=await api('status');if(seq===generation.current)setState(result);}
    catch(e){if(seq===generation.current&&[401,403].includes(e.status))setState(null);throw e;}
  }
  useEffect(()=>{
    refresh().catch(e=>{if(![401,403].includes(e.status))report(e.message);}).finally(()=>setLoading(false));
    function change(event){
      const next=location.hash||'#libraries',previous=new URL(event.oldURL).hash||'#libraries';
      setRoute(location.hash.slice(1));report('');setMenuOpen(false);
      const base=next.split('/')[0];
      if(next.startsWith(base+'/')&&previous===base){
        returnTo.current={href:next,scroll:window.scrollY};
      }else if(next===base&&previous.startsWith(base+'/')){
        const target=returnTo.current||{href:previous,scroll:0};
        requestAnimationFrame(()=>{
          const link=main.current?.querySelector('a[href="'+CSS.escape(target.href)+'"]')||main.current?.querySelector('.directory a');
          link?.focus({preventScroll:true});window.scrollTo(0,target.scroll);
        });
        returnTo.current=null;
      }else if(!previous.startsWith(base+'/')){
        returnTo.current=null;main.current?.focus();window.scrollTo(0,0);
      }
    }
    window.addEventListener('hashchange',change);return ()=>window.removeEventListener('hashchange',change);
  },[]);
  const [page='libraries',id,child,...extra]=route.split('/').filter(Boolean);
  const lib=page==='libraries'&&state?.libraries.find(row=>row.id===id);
  const user=page==='users'&&state?.users.find(row=>row.id===id);
  const provider=page==='providers'&&state?.providers.find(row=>row.id===id);
  const entity=lib||user||provider;
  const sections=lib?librarySections:user?userSections:provider?providerSections:page==='system'?systemSections:{};
  const tab=page==='system'?(id||'server'):(child||Object.keys(sections)[0]);
  const first=state?.libraries.length===0;
  const creating=(page!=='system'&&id==='new')||(page==='libraries'&&!route&&first);
  const valid=Object.hasOwn(pages,page)&&!extra.length&&(page==='system'?
    !child&&Object.hasOwn(sections,tab):creating?!child:!id||entity&&(Object.hasOwn(sections,tab)||lib&&tab==='setup'));
  const createTitle={libraries:first?'Create your first library':'Add library',users:'Add user',providers:'Add provider'}[page];
  const subtitle=!valid?'Page not found':creating?createTitle:sections[tab]||(lib&&tab==='setup'?'Choose access':pages[page]);
  const prefix='#'+page+(entity?'/'+id:'');
  useEffect(()=>{
    if(!lib||tab!=='inventory')return;
    const timer=setInterval(()=>{if(!document.hidden&&!lock.current)refresh().catch(e=>report(e.message));},4000);
    return ()=>clearInterval(timer);
  },[lib?.id,tab]);
  const title=state?[entity?.name,id||creating?subtitle:pages[page]||subtitle].filter(Boolean).join(' · '):'Administration';
  useEffect(()=>{document.title=title+' · pacanido';},[title]);
  async function run(work,success='Saved.'){
    if(lock.current)return;
    lock.current=true;setBusy(true);report('');
    try{await work();await refresh();report(success);}
    catch(e){report(e.message);}
    finally{lock.current=false;setBusy(false);}
  }
  function submit(work, success){
    return e=>{e.preventDefault();const form=e.currentTarget,data=new FormData(form);
      run(async()=>{await work(Object.fromEntries(data),data);form.reset();}, success);};
  }
  const settings=area=><Settings key={route} {...{state,api,refresh,report,area,lib}}/>;
  const access=lib&&<AccessList {...{lib,state}} save={(kind,account,value)=>run(()=>api('libraries/'+id+'/grants/'+kind+'/'+account,'PUT',{enabled:value!=='none',writable:value==='write'}),'Access updated.')}/>;
  const demo=state?.demoSettings;
  async function logout(){try{await api('logout','POST');generation.current++;setState(null);setSignInOpen(true);setMenuOpen(false);report('');location.hash='';}catch(e){report(e.message);}}
  function closeMenu(){
    setMenuOpen(false);
    menuButton.current?.focus();
  }
  return <div className="shell"><aside data-open={menuOpen} onKeyDown={e=>{if(e.key==='Escape'&&menuOpen)closeMenu();}}>
    <header><Brand/><span className="mobile-path">{state?(pages[page]||'Administration'):'Administration'}</span>
      <button className="menu-toggle" ref={menuButton} aria-expanded={menuOpen} aria-controls="menu" onClick={()=>setMenuOpen(!menuOpen)}>Menu</button></header>
    <div id="menu" onClick={e=>{if(e.target.closest('a')){setMenuOpen(false);main.current?.focus();}}}>
      <nav aria-label="Main navigation">{Object.entries(pages).map(([key,label])=><div key={key}>
        <a href={'#'+key} className={page===key?'current-group':undefined} aria-current={page===key&&(id||creating)?'location':page===key&&!entity&&!creating?'page':undefined}><Icon name={key}/>{label}</a>
      </div>)}</nav>
      <footer><a href="/player.html"><Icon name="player"/>Open player</a>{state&&<button onClick={logout}><Icon name="logout"/>Sign out</button>}</footer>
    </div></aside>
    <main ref={main} tabIndex="-1">{loading?<p>Loading administration …</p>:!state?<>
      <div className="heading"><h1>Administration</h1><Action icon="login" label="Open sign-in form" onClick={()=>setSignInOpen(true)}/></div>
      {signInOpen&&<Drawer title="Sign in to the admin console" busy={busy} close={()=>setSignInOpen(false)} message={message}>
        <form onSubmit={submit(data=>api('login','POST',data),'')}><Fields/><Action primary icon="login" label="Sign in" disabled={busy}/></form>
        <a href="/recover.html">Recover account</a></Drawer>}</>:
      !valid?<><h1>Page not found</h1><a href="#libraries">Go to libraries</a></>:
      <><fieldset disabled={busy}>{page==='system'?<div className="directory"><h1>System</h1><nav className="system-list" aria-label="System settings">
        {Object.entries(systemSections).map(([slug,label])=><a key={slug} href={'#system/'+slug}>{label}</a>)}
      </nav></div>:<Directory page={page} state={state} selected={id}/>}
      {(id||creating)&&<Drawer key={route} title={creating?createTitle:((user&&tab==='details'?'Account actions':subtitle)+(entity?' · '+entity.name:''))}
        busy={busy} close={()=>{location.hash=page;}} message={message}>
        {entity&&!user&&tab!=='setup'&&<nav className="drawer-sections" aria-label="Sections">
          {Object.entries(sections).map(([slug,label])=><a key={slug} href={prefix+'/'+slug} aria-current={tab===slug?'page':undefined}>{label}</a>)}</nav>}
        {page==='libraries'?creating?<Setup create={(name,folder)=>run(async()=>{
          const res=await api('libraries','POST',{name,folders:[folder]});await refresh();location.hash='libraries/'+res.id+'/setup';
        },'')}/>:tab==='setup'?<><p>Step 3 of 3 · Choose access</p>{access}<a className="primary" href={prefix+'/inventory'}>Finish setup</a></>:
          tab==='inventory'?<Inventory {...{state,lib}} scan={()=>run(()=>api('libraries/'+id+'/scan','POST'),'Scan requested.')}/>:tab==='access'?access:settings(tab):
        page==='users'?creating?<form onSubmit={submit(async data=>{
          await api('users','POST',data);if(location.hash==='#users/new')location.hash='users';
        },'')}><Fields password/><Action primary icon="add" label="Create account"/></form>:<UserAccount {...{user,api,run}} section={tab}/>:
        page==='providers'?<Provider {...{provider,api,run}} section={tab}/>:
        tab==='server'?<section><h2>Server address</h2><p>{state.baseUrl}</p>
      {state.baseUrl&&<QRCodeSVG value={state.baseUrl} size={96} marginSize={4} title="Server address"/>}<p>Version · {state.version}</p></section>:
      tab==='demo'?<form key={demo?.user||'off'} onSubmit={submit((data,fields)=>api('demo','PUT',{enabled:fields.has('enabled'),libraries:fields.getAll('libraries'),intervalSeconds:Number(data.interval)}))}><label><input type="checkbox" name="enabled" defaultChecked={!!demo}/> Enable demo</label>
    <h3>Showcase libraries</h3>{state.libraries.map(l=><label key={l.id}><input name="libraries" type="checkbox" value={l.id} defaultChecked={state.userGrants.some(g=>g.id===demo?.user&&g.library===l.id)}/> {l.name}</label>)}<label>Reset interval in seconds<input type="number" required min="1" name="interval" defaultValue={demo?.interval||86400}/></label><Action primary icon="save" label="Save demo settings"/></form>:settings(tab)}</Drawer>}
      </fieldset></>}</main></div>;
}
createRoot(document.getElementById('root')).render(<Console/>);
