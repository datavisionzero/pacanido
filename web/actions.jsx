import React,{useEffect,useLayoutEffect,useRef,useState} from 'react';

const paths={
  file:'M6 3h8l4 4v14H6zM14 3v5h4M9 12h6m-6 4h6', search:'M10 3a7 7 0 1 1 0 14 7 7 0 0 1 0-14m5 12 6 6', play:'m8 4 12 8-12 8z',
  login:'M13 4h7v16h-7M3 12h12m-5-5 5 5-5 5', add:'M12 5v14M5 12h14', role:'M4 16v4h4L20 8l-4-4zM13 7l4 4',
  key:'M14 4a5 5 0 1 1-2 9l-6 6H3v-3l7-7a5 5 0 0 1 4-5zM16 7h.01',
  more:'M4 12h2m5 0h2m5 0h2', save:'m4 12 5 5L20 6', close:'m6 6 12 12M18 6 6 18',
  folder:'M3 7V5h6l2 2h10v12H3z', access:'M12 3l8 3v5c0 5-4 8-8 10-4-2-8-5-8-10V6z',
  settings:'M3 7h8m5 0h5M3 17h3m5 0h10M16 7a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0M11 17a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0',
  trash:'M4 6h16M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7m4-7v7',
  power:'M12 2v10M7 5a8 8 0 1 0 10 0', scan:'M4 11a8 8 0 1 1 2 7M4 4v7h7',
  next:'m9 5 7 7-7 7', back:'m15 5-7 7 7 7', menu:'M3 6h18M3 12h18M3 18h18', edit:'M4 16v4h4L20 8l-4-4z', copy:'M9 9h11v11H9zM5 15H4V4h11v1',
  up:'m6 15 6-6 6 6', down:'m6 9 6 6 6-6', lock:'M6 11h12v10H6zM8 11V7a4 4 0 0 1 8 0v4', unlock:'M6 11h12v10H6zM8 11V7a4 4 0 0 1 7.6-1.7',
  video:'M3 6h13v12H3zM16 10l5-3v10l-5-3', image:'M4 5h16v14H4zM4 16l5-5 4 4 3-3 4 4M15 9h.01', person:'M12 12a4 4 0 1 0 0-8 4 4 0 0 0 0 8M5 21a7 7 0 0 1 14 0',
  tag:'M3 12V4h8l10 10-8 8zM7.5 8h.01', link:'M10 14a4 4 0 0 0 6 0l3-3a4 4 0 0 0-6-6l-1 1M14 10a4 4 0 0 0-6 0l-3 3a4 4 0 0 0 6 6l1-1', hand:'M7 11V6a1.5 1.5 0 0 1 3 0v4m0-1V4.5a1.5 1.5 0 0 1 3 0V10m0-4.5a1.5 1.5 0 0 1 3 0V11m0-3a1.5 1.5 0 0 1 3 0v6a7 7 0 0 1-7 7 6 6 0 0 1-5-3l-3-5a1.5 1.5 0 0 1 2.5-1.6L7 14'
};

export function Glyph({icon}){
  return <svg aria-hidden="true" width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round"><path d={paths[icon]}/></svg>;
}

/** Icon-only control, reserved for closing and repeated row affordances. */
export function Action({icon,label,href,primary=false,danger=false,...props}){
  const Tag=href?'a':'button';
  return <Tag {...props} href={href} aria-label={label} title={label}
    className={'icon-action '+(primary?'primary':danger?'danger':'quiet')}><Glyph icon={icon}/></Tag>;
}

/** Labelled control for form submissions, navigation steps and destructive actions. */
export function Button({icon,label,href,primary=false,danger=false,className='',...props}){
  const Tag=href?'a':'button';
  return <Tag {...props} href={href} className={['button',primary?'primary':danger?'danger':'quiet',className].filter(Boolean).join(' ')}>
    {icon&&<Glyph icon={icon}/>}<span>{label}</span></Tag>;
}

export function Badge({tone='neutral',children}){
  return <span className={'badge '+tone}>{children}</span>;
}

/** Message after an action. On a page it floats above the content; in a drawer it stays in the flow. */
export function Notice({notice}){
  return <div className={'notice status '+notice.tone} role="status">{notice.text&&<><span>{notice.text}</span>
    {notice.close&&<button type="button" className="notice-close quiet" aria-label="Dismiss message" onClick={notice.close}><Glyph icon="close"/></button>}</>}</div>;
}

/** A titled block of a settings page. `actions` sit beside the title; `danger` marks destructive blocks. */
export function Section({title,hint,actions,danger=false,level=2,className='',children,...props}){
  const Heading='h'+level;
  return <section {...props} className={['group',danger&&'danger-zone',className].filter(Boolean).join(' ')}>
    <div className="heading"><Heading>{title}</Heading>{actions&&<div className="actions">{actions}</div>}</div>
    {hint&&<p className="hint">{hint}</p>}
    {children}
  </section>;
}

let openConfirm=null;
/** Ask before a consequential action. Resolves to true when the user confirms.
 *  `title` is the question, `body` names the consequences, `confirm` labels the confirming button. */
export function ask({title,body,confirm='Confirm',danger=false}){
  return new Promise(resolve=>{
    if(openConfirm)openConfirm({title,body,confirm,danger,resolve});
    else resolve(window.confirm([title,body].filter(Boolean).join('\n\n')));
  });
}
/** Renders the dialog for `ask`. Mounted once, outside any disabled fieldset. */
export function ConfirmHost(){
  const [request,setRequest]=useState(null),dialog=useRef(null);
  useEffect(()=>{openConfirm=setRequest;return ()=>{openConfirm=null;};},[]);
  useLayoutEffect(()=>{
    if(!request)return;
    const trigger=document.activeElement;
    dialog.current.showModal();
    return ()=>{if(trigger?.isConnected)trigger.focus({preventScroll:true});};
  },[request]);
  if(!request)return null;
  const answer=value=>{request.resolve(value);setRequest(null);};
  return <dialog className="confirm-dialog" ref={dialog} aria-labelledby="ask-title" onCancel={event=>{event.preventDefault();answer(false);}}>
    <h2 id="ask-title">{request.title}</h2>
    {request.body&&<p>{request.body}</p>}
    <div className="actions"><Button type="button" danger={request.danger} primary={!request.danger} label={request.confirm} onClick={()=>answer(true)}/>
      <Button type="button" label="Cancel" onClick={()=>answer(false)}/></div>
  </dialog>;
}

/** A folder path as shown in lists: relative to the media root when it lies inside it. */
export function shortPath(path,root){
  if(!root||path===root)return path;
  const separator=root.includes('\\')?'\\':'/',base=root.endsWith(separator)?root:root+separator;
  return path.startsWith(base)?path.slice(base.length):path;
}
export function Drawer({title,busy,close,notice,tabs,children,wide=false}){
  const dialog=useRef(null);
  useLayoutEffect(()=>{
    const node=dialog.current;
    node.showModal();
    return ()=>node.close();
  },[]);
  useEffect(()=>{
    if(notice.tone==='error')dialog.current?.scrollTo(0,0);
  },[notice]);
  return <dialog className={wide?'editor wide':'editor'} aria-labelledby="editor-title" ref={dialog}
    onCancel={event=>{event.preventDefault();if(!busy)close();}}>
    <header className="drawer-heading"><h2 id="editor-title">{title}</h2>
      <Action type="button" icon="close" label="Close" disabled={busy} onClick={close}/></header>
    {tabs}<Notice notice={notice}/><div className="stack">{children}</div>
  </dialog>;
}

function revealCurrent(nav){
  const link=nav?.querySelector('[aria-current]');
  if(link&&(link.offsetLeft<nav.scrollLeft||link.offsetLeft+link.offsetWidth>nav.scrollLeft+nav.clientWidth))
    nav.scrollLeft=link.offsetLeft-(nav.clientWidth-link.offsetWidth)/2;
}
export function Tabs({label,items,current,className=''}){
  const nav=useRef(null);
  useEffect(()=>{revealCurrent(nav.current);},[current]);
  return <nav className={'tabs '+className} aria-label={label} ref={nav}>{items.map(([href,name,key])=>
    <a key={key} href={href} aria-current={current===key?'page':undefined}>{name}</a>)}</nav>;
}

/** Disclosure menu of labelled links for a table row. */
export function RowMenu({label,items}){
  const [open,setOpen]=useState(false), root=useRef(null), toggle=useRef(null);
  useEffect(()=>{
    if(!open)return;
    function outside(event){if(!root.current?.contains(event.target))setOpen(false);}
    document.addEventListener('pointerdown',outside);
    return ()=>document.removeEventListener('pointerdown',outside);
  },[open]);
  return <div className="row-menu" ref={root} onKeyDown={event=>{
    if(event.key==='Escape'&&open){event.stopPropagation();setOpen(false);toggle.current?.focus();}
  }}>
    <button type="button" ref={toggle} className="icon-action quiet" aria-label={label} title={label} aria-expanded={open}
      onClick={()=>setOpen(!open)}><Glyph icon="more"/></button>
    {open&&<ul>{items.map(([href,name,icon])=><li key={href}><a href={href} onClick={()=>{setOpen(false);toggle.current?.focus();}}><Glyph icon={icon}/>{name}</a></li>)}</ul>}
  </div>;
}

const units=[['days',86400],['hours',3600],['minutes',60],['seconds',1]];
/** Number and unit inputs that submit the total as seconds under `name`. */
export function Duration({label,name,seconds}){
  const initial=units.find(([,size])=>seconds%size===0)||units[3];
  const [value,setValue]=useState(String(seconds/initial[1])),[unit,setUnit]=useState(initial[1]);
  const total=Math.round(Number(value)*unit);
  return <fieldset className="duration"><legend>{label}</legend>
    <input type="number" min="1" step="1" required aria-label={label+' value'} value={value} onChange={e=>setValue(e.target.value)}/>
    <select aria-label={label+' unit'} value={unit} onChange={e=>setUnit(Number(e.target.value))}>
      {units.map(([unitName,size])=><option key={size} value={size}>{unitName}</option>)}
    </select>
    <input type="hidden" name={name} value={Number.isFinite(total)?total:''}/>
  </fieldset>;
}

export function formatDate(seconds,withTime=true){
  const date=new Date(seconds*1000);
  return withTime?date.toLocaleString(undefined,{dateStyle:'medium',timeStyle:'short'}):date.toLocaleDateString(undefined,{dateStyle:'medium'});
}

/** The error for a failed response. A proxy error page is not JSON, so the status keeps the message meaningful. */
export async function failure(response){
  const problem=response.headers.get('Content-Type')?.includes('json')?await response.json().catch(()=>null):null;
  return Object.assign(new Error(problem?.message??'Request failed ('+response.status+').'),{status:response.status,code:problem?.code,field:problem?.field});
}

export function onSubmit(handler){return event=>{event.preventDefault();handler(new FormData(event.currentTarget),event.currentTarget);};}
