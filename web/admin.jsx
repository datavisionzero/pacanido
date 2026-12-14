import React,{useEffect,useRef,useState} from 'react';
import {createRoot} from 'react-dom/client';
import {UserAccount} from './user.jsx';
import {Directory} from './directory.jsx';
import {Button,ConfirmHost,Drawer,Glyph,Notice,Tabs,failure} from './actions.jsx';
import {revokeShown} from './phone-pairing.jsx';
import {Provider,NewProvider} from './provider.jsx';
import {Folders,ScanSettings,GeneralSettings,LibraryProfile} from './library-settings.jsx';
import {Processing,Server,Demo,systemSections,systemRedirects,processingLabel} from './system.jsx';
import {Setup,AccessList,Overview,librarySections,libraryRedirects} from './library.jsx';
import {Catalog,CatalogNav,suggestionsChanged} from './catalog.jsx';
import {Plugins,pluginSections,sourceTabs,suggestionsHash} from './plugins.jsx';
import {ProfileCatalog} from './profiles.jsx';
import {LibraryPlugins} from './library-plugins.jsx';

const pages={libraries:'Libraries',catalog:'Catalog',users:'Users',providers:'API keys',plugins:'Metadata sources',system:'System'};
// Each area defines its own sections next to the components that render them.
const sections={libraries:librarySections,plugins:pluginSections,system:systemSections};
// Users and API keys are one view each; their former tabs lead there.
const formerTabs={users:['details','permissions','recovery'],providers:['overview','keys']};
const detailPages=new Set(['libraries','providers']);
async function api(path,method='GET',body,keepalive=false) {
  const r=await fetch('/admin/'+path,{method,headers:{'Content-Type':'application/json','X-Pacanido-Request':'admin'},body:JSON.stringify(body),keepalive});
  if(!r.ok)throw await failure(r);
  const text=await r.text();
  return text?JSON.parse(text):null;
}
const icons={
  libraries:'M3 4h4v16H3z M10 4h4v16h-4z M16 5l4-1 3 15-4 1z',
  catalog:'M3 5h18v14H3z M7 5v14 M17 5v14 M3 9.5h4 M3 14.5h4 M17 9.5h4 M17 14.5h4',
  users:'M16 20v-2a5 5 0 0 0-5-5H9a5 5 0 0 0-5 5v2 M14 7a4 4 0 1 1-8 0 4 4 0 0 1 8 0 M17 4a4 4 0 0 1 0 7m1 3c2 0 3 2 3 4v2',
  providers:'M14 4a5 5 0 1 1-2 9l-6 6H3v-3l7-7a5 5 0 0 1 4-5zM16 7h.01',
  plugins:'M9 3v4M15 3v4M6 7h12v4a6 6 0 0 1-12 0zM12 17v4',
  system:'M3 6h8m5 0h5M3 17h3m5 0h10 M15 6a2 2 0 1 1-4 0 2 2 0 0 1 4 0 M10 17a2 2 0 1 1-4 0 2 2 0 0 1 4 0',
  player:'M6 3l14 9-14 9z',logout:'M10 3H4v18h6m4-14 5 5-5 5m-6-5h11'
};
function Icon({name}){return <svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round"><path d={icons[name]}/></svg>;}
function Brand({ compact = false }) {
  return <picture className="brand">
    {compact && <source media="(max-width: 700px)" srcSet="/brand/bildfenster.svg"/>}
    <img src="/brand/pacanido.svg" alt="pacanido Server"/>
  </picture>;
}
function Fields({password=false}){return <><label>Username<input required name="username" autoComplete="username"/></label>
  <label>{password?'Passphrase':'Password'}<input required name="password" type="password" minLength={password?15:1} autoComplete={password?'new-password':'current-password'}/>
    {password&&<small>At least 15 characters.</small>}</label></>;}
// The library the catalog showed last, so that the Catalog menu item returns to it.
let catalogLibrary=null;
/** Resolve the hash route into the list, detail page or drawer that it addresses. */
function resolve(route,state){
  const [routePath,query='']=route.split('?');
  const [page='libraries',id,child,...extra]=routePath.split('/').filter(Boolean);
  const none={page,valid:false},search=query?'?'+query:'';
  // The catalog used to be a tab of each library: its addresses lead to the Catalog page.
  if(page==='libraries'&&id&&(child==='catalog'||(child==='files'||child==='inventory')&&!extra.length)){
    const rest=child==='catalog'?extra.length?extra:new URLSearchParams(query).get('filter')==='unassigned'?['unassigned']:[]:['files'];
    return {page:'catalog',valid:true,redirect:'#catalog/'+id+(rest.length?'/'+rest.join('/'):'')+search};
  }
  if(page==='catalog'){
    if(state.readOnly)return none;
    if(!id){
      const lib=state.libraries.find(l=>l.id===catalogLibrary)||state.libraries[0];
      return lib?{page,valid:true,redirect:'#catalog/'+lib.id+search}:{page,valid:true,view:'page',empty:true};
    }
    const entity=state.libraries.find(l=>l.id===id);
    if(!entity)return none;
    try{return {page,id,entity,valid:true,view:'page',query,catalogPath:[child,...extra].filter(Boolean).map(decodeURIComponent)};}catch{return none;}
  }
  if(!Object.hasOwn(pages,page)||extra.length)return none;
  if(page==='system'&&Object.hasOwn(systemRedirects,id)&&!child)return {page,valid:true,redirect:'#system/'+systemRedirects[id]};
  if(page==='system'){const tab=id||'server';return Object.hasOwn(sections.system,tab)&&!child?{page,tab,valid:true,view:'page'}:none;}
  if(page==='plugins'){
    if(state.readOnly)return none;
    if(!id)return {page,tab:'sources',valid:true,view:'page'};
    // Former sections: installed sources and plugins share one list, suggestions live in the catalog, profiles under System.
    const moved={installed:'#plugins',packages:'#plugins',profiles:'#system/profiles',
      suggestions:suggestionsHash((state.libraries.find(l=>l.id===catalogLibrary)||state.libraries[0])?.id)}[id];
    if(moved)return child?none:{page,valid:true,redirect:moved};
    if(id==='catalog')return child?none:{page,tab:'catalog',valid:true,view:'page'};
    if(child&&!Object.hasOwn(sourceTabs,child))return none;
    // A malformed escape such as #plugins/% would otherwise throw during render.
    try{return {page,tab:'detail',pluginId:decodeURIComponent(id),sourceTab:child||'overview',valid:true,view:'page'};}catch{return none;}
  }
  if(state.readOnly&&(id==='new'||child==='setup'))return none;
  const first=!state.readOnly&&page==='libraries'&&state.libraries.length===0&&!route;
  if(id==='new'||first)return child?none:{page,valid:true,view:'list',drawer:'create',first:page==='libraries'&&state.libraries.length===0};
  if(!id)return {page,valid:true,view:'list'};
  const entity=state[page].find(row=>row.id===id);
  if(!entity)return none;
  if(page==='libraries'&&child==='setup')return {page,id,entity,tab:'setup',valid:true,view:'list',drawer:'setup'};
  if(Object.hasOwn(formerTabs,page)){
    if(!child)return page==='providers'?{page,id,entity,valid:true,view:'page'}:{page,id,entity,valid:true,view:'list',drawer:'edit'};
    return formerTabs[page].includes(child)?{page,valid:true,redirect:'#'+page+'/'+id}:none;
  }
  if(page==='libraries'&&Object.hasOwn(libraryRedirects,child))return {page,valid:true,redirect:'#libraries/'+id+'/'+libraryRedirects[child]};
  const tab=child||Object.keys(sections[page])[0];
  if(!Object.hasOwn(sections[page],tab))return none;
  return detailPages.has(page)?{page,id,entity,tab,valid:true,view:'page'}:{page,id,entity,tab,valid:true,view:'list',drawer:'edit'};
}
function isPageRoute(hash){
  const [page,id,child]=hash.split('/');
  return !!id&&(page==='system'||page==='plugins'||page==='catalog'||detailPages.has(page)&&id!=='new'&&child!=='setup');
}
function Console(){
  const [state,setState]=useState(null),[loading,setLoading]=useState(true),[route,setRoute]=useState(location.hash.slice(1));
  const [notice,setNotice]=useState({text:'',tone:'ok'}),[busy,setBusy]=useState(false),[menuOpen,setMenuOpen]=useState(false);
  const [showMain,setShowMain]=useState(false);
  const lastCatalog=useRef(null),menu=useRef(null);
  function switchNavigation(show){
    setShowMain(show);
    requestAnimationFrame(()=>menu.current?.querySelector('nav [aria-current]')?.focus());
  }
  const [demo,setDemo]=useState(null);
  // Set while the server has no administrator yet: the console then offers to create one.
  const [setup,setSetup]=useState(null);
  function checkSetup(){return api('setup').then(info=>setSetup(info.required?info:null)).catch(()=>{});}
  useEffect(()=>{if(!loading&&!state)checkSetup();},[loading,!state]);
  useEffect(()=>{
    fetch('/api/discovery').then(r=>r.json()).then(info=>{if(info.demo)setDemo({adminPreview:info.demoAdminPreview,...info.demo});}).catch(()=>{});
  },[]);
  const clearNotice=()=>setNotice({text:'',tone:'ok'});
  const report=(text,tone='ok')=>setNotice({text,tone,close:text?clearNotice:undefined});
  // A confirmation disappears by itself. An error stays until it is dismissed or the next action starts.
  useEffect(()=>{
    if(!notice.text||notice.tone==='error')return;
    const timer=setTimeout(()=>setNotice(current=>current===notice?{text:'',tone:'ok'}:current),6000);
    return ()=>clearTimeout(timer);
  },[notice]);
  const returnTo=useRef(null);
  const lock=useRef(false), generation=useRef(0), main=useRef(null),menuButton=useRef(null);
  async function refresh(){
    const seq=++generation.current;
    try{const result=await api('status');if(seq===generation.current)setState(result);}
    catch(e){if(seq===generation.current&&[401,403].includes(e.status))setState(null);throw e;}
  }
  useEffect(()=>{
    refresh().catch(e=>{if(![401,403].includes(e.status))report(e.message,'error');}).finally(()=>setLoading(false));
    function change(event){
      const next=location.hash.slice(1)||'libraries',previous=new URL(event.oldURL).hash.slice(1)||'libraries';
      const trigger=document.activeElement;
      setRoute(location.hash.slice(1));report('');setMenuOpen(false);
      const [nextPage,nextId]=next.split('?')[0].split('/'),[previousPage,previousId]=previous.split('?')[0].split('/');
      setShowMain(false);
      if(location.hash&&previousPage==='catalog'&&nextPage!=='catalog'&&previousId){
        // Lists update their filters with replaceState, so use the actual departing URL.
        lastCatalog.current={id:previousId,href:new URL(event.oldURL).hash};
      }
      if(nextPage!==previousPage||nextPage==='plugins'&&nextId!==previousId){
        returnTo.current=null;main.current?.focus();window.scrollTo(0,0);
      }else if(nextId&&!previousId){
        returnTo.current={id:nextId,scroll:window.scrollY,trigger:main.current?.contains(trigger)?trigger:null};
        if(isPageRoute(next)){main.current?.focus();window.scrollTo(0,0);}
      }else if(!nextId&&previousId){
        const target=returnTo.current||{id:previousId,scroll:0};
        requestAnimationFrame(()=>{
          const fallback=main.current?.querySelector('a[href^="#'+CSS.escape(nextPage)+'/'+CSS.escape(target.id)+'"]')||main.current?.querySelector('.directory a');
          (target.trigger?.isConnected?target.trigger:fallback)?.focus({preventScroll:true});
          window.scrollTo(0,target.scroll);
        });
        returnTo.current=null;
      }
    }
    window.addEventListener('hashchange',change);return ()=>window.removeEventListener('hashchange',change);
  },[]);
  const view=state?resolve(route,state):{page:'libraries'};
  const {page,id,entity,tab}=view;
  useEffect(()=>{if(view.redirect)location.replace(view.redirect);},[view.redirect]);
  // Open suggestions across all libraries, shown on the Catalog item. Updated on navigation and after each decision.
  const [openSuggestions,setOpenSuggestions]=useState(0),signedIn=!!state&&!state.readOnly;
  useEffect(()=>{
    if(!signedIn){setOpenSuggestions(0);return;}
    let live=true;
    const load=()=>api('plugins').then(data=>{if(live)setOpenSuggestions(data.suggestions||0);}).catch(()=>{});
    load();
    window.addEventListener(suggestionsChanged,load);
    return ()=>{live=false;window.removeEventListener(suggestionsChanged,load);};
  },[route,signedIn]);
  // The Catalog menu item opens the library last shown, in the catalog or under Libraries.
  if((page==='catalog'||page==='libraries')&&entity)catalogLibrary=id;
  useEffect(()=>{
    if(page!=='libraries'||!entity||tab!=='overview')return;
    const timer=setInterval(()=>{if(!document.hidden&&!lock.current)refresh().catch(e=>report(e.message,'error'));},4000);
    return ()=>clearInterval(timer);
  },[page,entity?.id,tab]);
  const createTitle={libraries:view.first?'Create your first library':'Add library',users:'Add user',providers:'Add API key'}[page];
  const title=!state?setup?'Set up':'Sign in':!view.valid?'Page not found':page==='catalog'?['Catalog',entity?.name].filter(Boolean).join(' · '):[entity?.name,view.drawer==='create'?createTitle:tab?sections[page][tab]||(view.pluginId?sourceTabs[view.sourceTab]+' · Metadata source':'Choose access'):pages[page]].filter(Boolean).join(' · ');
  useEffect(()=>{document.title=title+' · pacanido';},[title]);
  async function run(work,success='Saved.'){
    if(lock.current)return;
    lock.current=true;setBusy(true);report('');
    try{await work();await refresh();if(success)report(success);}
    catch(e){report(e.message,'error');}
    finally{lock.current=false;setBusy(false);}
  }
  function submit(work,success){
    return e=>{e.preventDefault();const form=e.currentTarget,data=new FormData(form);
      run(async()=>{await work(Object.fromEntries(data),data);form.reset();},success);};
  }
  async function logout(){try{await revokeShown();await api('logout','POST');generation.current++;lastCatalog.current=null;setState(null);setMenuOpen(false);report('');location.hash='';}catch(e){report(e.message,'error');}}
  function closeMenu(){setMenuOpen(false);menuButton.current?.focus();}
  const props={state,api,run,report,busy};
  const tabsFor=(base,current)=>sections[page]&&<Tabs label={entity?entity.name+' sections':pages[page]+' sections'} current={current}
    items={Object.entries(sections[page]).map(([slug,label])=>[base+'/'+slug,label,slug])}/>;
  const access=entity&&page==='libraries'&&<AccessList lib={entity} state={state}
    save={async(kind,account,value)=>{
      try{await api('libraries/'+id+'/grants/'+kind+'/'+account,'PUT',{enabled:value!=='none',writable:value==='write'});report('Access updated.');await refresh();}
      catch(e){report(e.message,'error');throw e;}
    }}/>;
  // Access of one account to one library, saved from the account's own view.
  async function saveGrant(library,kind,account,value){
    try{await api('libraries/'+library+'/grants/'+kind+'/'+account,'PUT',{enabled:value!=='none',writable:value==='write'});report('Access updated.');await refresh();}
    catch(e){report(e.message,'error');throw e;}
  }

  if(loading)return <main className="signin-page" ref={main} tabIndex="-1"><p>Loading administration …</p></main>;
  if(!state&&setup){
    const closes=setup.expiresAt&&new Date(setup.expiresAt*1000).toLocaleTimeString([],{hour:'2-digit',minute:'2-digit'});
    const create=submit(async data=>{
      if(data.password!==data.repeat)throw new Error('The passphrases do not match.');
      try{await api('setup','POST',{username:data.username,password:data.password,setupCode:data.setupCode});setSetup(null);}
      catch(e){if(['setup_complete','setup_expired'].includes(e.code))await checkSetup();throw e;}
    },'Administrator created.');
    return <main className="signin-page" ref={main} tabIndex="-1">
      <div className="signin-card">
        <section className="signin-form" aria-labelledby="setup-heading">
          <Brand/>
          <h1 id="setup-heading">Set up pacanido</h1>
          {!setup.open?<p className="callout">Setup closed 30 minutes after the server started. Restart the server or its container, then open this page again within 30 minutes.</p>:<>
            <p className="hint">Create the administrator account for this server.{setup.codeRequired?' The setup code is the value of PACANIDO_SETUP_CODE in the server configuration.':' Until it exists, anyone who can open this page can do this. Setup stays open until '+closes+'.'}</p>
            <Notice notice={notice}/>
            <form onSubmit={create}>
              {setup.codeRequired&&<label>Setup code<input required name="setupCode" autoComplete="off" spellCheck="false"/></label>}
              <Fields password/>
              <label>Repeat passphrase<input required name="repeat" type="password" minLength={15} autoComplete="new-password"/></label>
              <Button primary icon="login" label="Create administrator" disabled={busy}/>
            </form></>}
        </section>
      </div>
    </main>;
  }
  if(!state)return <main className="signin-page" ref={main} tabIndex="-1">
    <div className={'signin-card'+(demo?' with-demo':'')}>
      <section className="signin-form" aria-labelledby="signin-heading">
        <Brand/>
        <h1 id="signin-heading">Sign in to the admin console</h1>
        <Notice notice={notice}/>
        <form onSubmit={submit(data=>api('login','POST',data),'')}>
          <Fields/><Button primary icon="login" label="Sign in" disabled={busy}/>
        </form>
        <p className="aside-link">Forgot your password? <a href="/recover.html">Recover account</a></p>
      </section>
      {demo&&<section className="demo-entry" aria-labelledby="demo-heading">
        <div className="demo-content">
          <h2 id="demo-heading">Explore the demo</h2>
          <Button icon="next" label="Open demo player" href="/player.html#demo"/>
          {demo.adminPreview&&<button type="button" className="demo-console" disabled={busy}
            onClick={()=>run(()=>api('login','POST',{username:demo.username,password:demo.password}),'')}>Explore read-only demo</button>}
        </div>
      </section>}
    </div>
  </main>;

  function pageContent(){
    if(page==='catalog')return <>
      <header className="page-heading"><div className="heading"><h1>Catalog</h1>
        {view.empty?null:state.libraries.length>1?<label className="library-switch">Library<select value={id} onChange={e=>{location.hash='catalog/'+e.target.value;}}>
          {state.libraries.map(l=><option key={l.id} value={l.id}>{l.name}</option>)}</select></label>:<span className="hint">{entity.name}</span>}</div></header>
      <Notice notice={notice}/>
      {view.empty?<p className="callout">The catalog lists the videos of a library. <a href="#libraries/new">Add a library</a> first.</p>:
        <div className="stack catalog-stack"><Catalog key={id} lib={entity} api={api} path={view.catalogPath} query={view.query} onChanged={refresh} report={report}/></div>}</>;
    if(page==='system')return <>
      <header className="page-heading"><h1>System</h1></header>
      <Tabs label="System sections" current={tab} items={Object.entries(systemSections).map(([slug,label])=>['#system/'+slug,slug==='processing'?processingLabel(state.errors.length):label,slug])}/><Notice notice={notice}/>
      <div className="stack">{{server:<Server state={state} api={api}/>,processing:<Processing {...props}/>,profiles:state.readOnly?<p className="empty">Profiles are not shown in the read-only demo.</p>:<ProfileCatalog {...props} notice={notice}/>,demo:<Demo {...props}/>}[tab]}</div></>;
    if(page==='plugins')return <Plugins key={view.pluginId||tab} id={view.pluginId} tab={tab} sourceTab={view.sourceTab} notice={notice} {...props}/>;
    if(page==='libraries')return <>
      <header className="page-heading"><a className="back" href="#libraries"><Glyph icon="back"/>Libraries</a><div className="heading"><h1>{entity.name}</h1>
        <Button icon="scan" label="Scan now" onClick={()=>run(()=>api('libraries/'+id+'/scan','POST'),'Scan requested.')}/></div></header>
      {tabsFor('#libraries/'+id,tab)}<Notice notice={notice}/>
      <div className="stack">{{overview:<Overview state={state} lib={entity}/>,
        folders:<><Folders {...props} lib={entity}/><ScanSettings {...props} lib={entity}/></>,
        metadata:<><LibraryPlugins key={id} {...props} lib={entity} notice={notice}/><LibraryProfile {...props} lib={entity}/></>,
        access,general:<GeneralSettings {...props} lib={entity}/>}[tab]}</div></>;
    return <>
      <header className="page-heading"><a className="back" href="#providers"><Glyph icon="back"/>API keys</a><h1>{entity.name}</h1></header>
      <Notice notice={notice}/>
      <div className="stack"><Provider {...props} provider={entity} saveGrant={saveGrant}/></div></>;
  }
  function drawer(){
    const close=()=>{location.hash=page;};
    if(view.drawer==='create')return <Drawer title={createTitle} busy={busy} close={close} notice={notice}>
      {page==='libraries'?<Setup api={api} profiles={state.profiles} create={(name,folder,profileId)=>run(async()=>{
        const res=await api('libraries','POST',{name,folders:[folder],profileId});
        // Administrators need a grant to play a library too, so the one setting it up can read it right away.
        await api('libraries/'+res.id+'/grants/user/'+state.account,'PUT',{enabled:true,writable:false}).catch(()=>{});
        await refresh();location.hash='libraries/'+res.id+'/setup';
      },'')} mediaRoot={state.mediaRoot}/>:
      page==='users'?<form onSubmit={submit(async data=>{
        await api('users','POST',data);if(location.hash==='#users/new')location.hash='users';
      },'')}><Fields password/><Button primary icon="add" label="Create account"/></form>:
      <NewProvider {...props}/>}</Drawer>;
    if(view.drawer==='setup')return <Drawer title={entity.name} busy={busy} close={close} notice={notice}>
      <p className="steps">Step 3 of 3 · Choose who can use this library</p>
      <p className="hint">Administrators also need access to play a library, so your account can already read this one.</p>{access}
      <div className="actions"><Button primary icon="save" label="Finish setup" href={'#libraries/'+id}/></div></Drawer>;
    return <Drawer title={entity.name} busy={busy} close={close} notice={notice}>
      <fieldset className="stack" disabled={state.readOnly}><UserAccount {...props} user={entity} saveGrant={saveGrant}/></fieldset></Drawer>;
  }
  const inCatalog=page==='catalog'&&!!view.catalogPath;
  const catalogHref=lastCatalog.current?.id===catalogLibrary&&state.libraries.some(l=>l.id===catalogLibrary)
    ?lastCatalog.current.href:'#catalog';
  return <div className="shell"><aside data-open={menuOpen} onKeyDown={e=>{if(e.key==='Escape'&&menuOpen)closeMenu();}}>
    <header><Brand compact/><span className="mobile-path">{pages[page]||'Administration'}</span>
      <button className="menu-toggle quiet" ref={menuButton} aria-expanded={menuOpen} aria-controls="menu" onClick={()=>setMenuOpen(!menuOpen)}><Glyph icon={menuOpen?'close':'menu'}/>Menu</button></header>
    <div id="menu" ref={menu} onClick={e=>{if(e.target.closest('a')){setMenuOpen(false);main.current?.focus();}}}>
      {inCatalog&&!showMain?<CatalogNav lib={id} path={view.catalogPath} onMain={()=>switchNavigation(true)}/>:
      <nav aria-label="Main navigation">{Object.entries(pages).filter(([key])=>!(state.readOnly&&(key==='plugins'||key==='catalog'))).map(([key,label])=>
        key==='catalog'&&inCatalog?<button key={key} className="quiet" type="button" aria-current="location" onClick={()=>switchNavigation(false)}><Icon name={key}/>{label}</button>:
        <a key={key} href={key==='catalog'?catalogHref:'#'+key} aria-current={page===key?(id?'location':'page'):undefined}
          aria-describedby={key==='catalog'&&openSuggestions>0?'open-suggestions':undefined}><Icon name={key}/>{label}
          {key==='catalog'&&openSuggestions>0&&<><span className="suggestion-count" aria-hidden="true">{openSuggestions}</span>
            <span id="open-suggestions" hidden>{openSuggestions===1?'1 open suggestion':openSuggestions+' open suggestions'}</span></>}</a>)}</nav>}
      <footer><a href={state.readOnly?"/player.html#demo":"/player.html"}><Icon name="player"/>Open player</a><button className="quiet" onClick={logout}><Icon name="logout"/>Sign out</button></footer>
    </div></aside>
    <main ref={main} tabIndex="-1" className={page==='catalog'?'wide':undefined}>{state.readOnly&&<p className="callout">Demo · Read-only administration</p>}{view.redirect?null:!view.valid?<div className="empty-page"><h1>Page not found</h1><p>This item may have been removed. <a href={'#'+(pages[page]?page:'libraries')}>Back to {pages[page]||'Libraries'}</a></p></div>:
      <fieldset disabled={busy}>{view.view==='page'?<fieldset disabled={state.readOnly}>{pageContent()}</fieldset>:<Directory page={page} state={state} selected={view.drawer==='edit'?id:undefined}/>}
        {view.drawer&&drawer()}</fieldset>}</main><ConfirmHost/></div>;
}
createRoot(document.getElementById('root')).render(<Console/>);
