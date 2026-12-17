import React,{useEffect,useId,useRef,useState} from 'react';
import {Action,Badge,Button,Glyph} from './actions.jsx';
import {request,label,codeTable,roleLabel,roles} from './catalog-model.jsx';

const limits={name:255,short:255,external:36};
const placeholders={url:'https://',external:'Up to 36 characters'};

/** Error text below a field, linked to its input. */
function FieldError({id,error}){return error?<small className="field-error" id={id+'-error'}>{error}</small>:null;}

/** One field of a metadata form, chosen by its type and the library's profile. */
export function Field({def,kind,profile,value,onChange,error,hint}){
  const id='field-'+def.key,text=label(profile,kind,def.key),codes=codeTable(profile,kind,def.key);
  const aria={id,'aria-invalid':error?true:undefined,'aria-describedby':error?id+'-error':undefined};
  if(def.type==='aliases')return <fieldset className="field wide"><legend>{text}</legend>
    {value.map((name,index)=><div className="actions" key={index}>
      <input {...aria} id={index?id+'-'+index:id} aria-label={text+' '+(index+1)} required value={name}
        onChange={e=>onChange(value.map((v,i)=>i===index?e.target.value:v))}/>
      <Action type="button" icon="close" label={'Remove '+(name||'alternative')} onClick={()=>onChange(value.filter((_,i)=>i!==index))}/>
    </div>)}
    <Button type="button" id={value.length?undefined:id} disabled={value.length>=50} label="Add alternative" onClick={()=>onChange([...value,''])}/>
    <small>Up to 50 distinct alternatives, 255 characters each.</small><FieldError id={id} error={error}/>
  </fieldset>;
  if(def.type==='boolean')return <fieldset className={'field boolean-field'+(error?' invalid':'')}>
    <legend>{text}</legend>
    <div className="segmented" role="radiogroup">{[['','Not set'],['true','Yes'],['false','No']].map(([option,name])=>
      <label key={option}><input type="radio" name={id} id={option===''?id:undefined} value={option} checked={value===option} onChange={()=>onChange(option)}/><span>{name}</span></label>)}</div>
    <FieldError id={id} error={error}/>
  </fieldset>;
  if(def.type==='integer'&&codes){
    const entries=Object.entries(codes).filter(([code,c])=>!c.deprecated||code===value).sort((a,b)=>Number(a[0])-Number(b[0]));
    return <label className={'field'+(error?' invalid':'')}>{text}
      <select {...aria} value={value} onChange={e=>onChange(e.target.value)}>
        <option value="">Not set</option>
        {entries.map(([code,c])=><option key={code} value={code}>{c.meaning}{c.deprecated?' (deprecated)':''}</option>)}
        {value!==''&&!codes[value]&&<option value={value}>Unknown code {value}</option>}
      </select>{hint&&<small>{hint}</small>}<FieldError id={id} error={error}/></label>;
  }
  const max=limits[def.type];
  const input=def.type==='long'?<textarea {...aria} rows={Math.min(14,Math.max(4,value.split('\n').length+1))} value={value} onChange={e=>onChange(e.target.value)}/>:
    <input {...aria} value={value} required={def.required} maxLength={max} placeholder={placeholders[def.type]}
      type={def.type==='date'?'date':def.type==='url'?'url':def.type==='integer'?'number':'text'}
      {...(def.type==='integer'?{step:1,min:-2147483648,max:2147483647,inputMode:'numeric'}:{})}
      {...(def.type==='url'?{pattern:'https?://.+',title:'An address starting with http:// or https://'}:{})}
      spellCheck={def.type==='name'||def.type==='short'?true:undefined}
      onChange={e=>onChange(e.target.value)}/>;
  return <label className={'field'+(error?' invalid':'')+(def.type==='long'?' wide':'')}>
    <span className="field-label">{text}{def.required&&<span className="required" aria-hidden="true"> *</span>}
      {max&&value.length>max*.8&&<span className="counter" aria-live="polite">{value.length}/{max}</span>}</span>
    {input}{hint&&<small>{hint}</small>}<FieldError id={id} error={error}/>
  </label>;
}

let references=0;
const reference=()=>'new-'+(++references)+'-'+Date.now().toString(36);
const describe=(kind,record)=>kind==='categories'&&record.relatedName?record.relatedName+' › '+record.name:record.name;

/**
 * Searches the library's records of a kind and picks one or several. A name without a match can be added as a new
 * record, which is created when the form is saved. Arrow keys move through the suggestions, Enter picks one.
 */
export function RecordPicker({lib,kind,label:text,value,onChange,multiple=true,allowCreate=true,chips=true,placeholder,exclude=[],hint,error,id:given}){
  const generated=useId(),id=given||'picker-'+generated.replace(/:/g,''),listId=id+'-list';
  const [query,setQuery]=useState(''),[open,setOpen]=useState(false),[options,setOptions]=useState([]),[active,setActive]=useState(-1),[loading,setLoading]=useState(false);
  // The search text the options were found for. Enter before the options of the current text arrive waits for them,
  // so it never picks from an older search.
  const [fetchedFor,setFetchedFor]=useState(null);
  const input=useRef(null),pendingEnter=useRef(false);
  useEffect(()=>{
    if(!open)return;
    let live=true;setLoading(true);
    const q=query.trim();
    const timer=setTimeout(()=>request('libraries/'+lib+'/records/'+kind+'?'+new URLSearchParams({q,limit:'12'}))
      .then(result=>{if(live){setOptions(result.items);setFetchedFor(q);setActive(-1);}}).catch(()=>{if(live){setOptions([]);setFetchedFor(q);}}).finally(()=>{if(live)setLoading(false);}),120);
    return ()=>{live=false;clearTimeout(timer);};
  },[query,open,lib,kind]);
  const chosen=new Set(value.filter(v=>v.id).map(v=>v.id)),trimmed=query.trim(),lower=trimmed.toLowerCase();
  const fresh=fetchedFor===trimmed&&!loading;
  const shown=options.filter(o=>!chosen.has(o.id)&&!exclude.includes(o.id));
  const known=kind!=='people'&&(options.some(o=>o.name.toLowerCase()===lower&&(kind!=='categories'||!o.parentId))||value.some(v=>v.name.toLowerCase()===lower));
  const items=[...shown.map(record=>({record})),...(allowCreate&&trimmed&&trimmed.length<=255&&!known?[{create:trimmed}]:[])];
  useEffect(()=>{
    if(!pendingEnter.current||!fresh)return;
    pendingEnter.current=false;
    if(open&&items.length&&trimmed)pick(items[0]);
  },[fresh]);
  function pick(item){
    const entry=item.create?{name:item.create,isNew:true,ref:reference()}:{id:item.record.id,name:item.record.name,detail:describe(kind,item.record)};
    onChange(multiple?[...value,entry]:[entry]);setQuery('');setActive(-1);
    if(!multiple)setOpen(false);
  }
  function key(event){
    if(event.key==='ArrowDown'){event.preventDefault();setOpen(true);setActive(a=>Math.min(items.length-1,a+1));}
    else if(event.key==='ArrowUp'){event.preventDefault();setActive(a=>Math.max(-1,a-1));}
    else if(event.key==='Enter'){
      // A highlighted option is what the viewer sees and chose; otherwise the first option of the current text.
      if(open&&items.length&&active>=0){event.preventDefault();pick(items[active]);}
      else if(trimmed){event.preventDefault();if(!fresh)pendingEnter.current=true;else if(open&&items.length)pick(items[0]);}
    }
    else if(event.key==='Escape'&&open){event.preventDefault();event.stopPropagation();setOpen(false);}
    else if(event.key==='Backspace'&&!query&&multiple&&chips&&value.length)onChange(value.slice(0,-1));
  }
  const single=!multiple&&value.length>0;
  return <div className={'field picker'+(error?' invalid':'')}>
    <label htmlFor={id} className="field-label">{text}</label>
    {chips&&value.length>0&&<ul className="chips" aria-label={"Selected "+text.toLowerCase()}>{value.map((entry,index)=><li key={entry.id||entry.ref}>
      <span>{entry.detail||entry.name}</span>{entry.isNew&&<Badge tone="accent">New</Badge>}
      <button type="button" className="chip-remove" aria-label={'Remove '+entry.name} onClick={()=>{onChange(value.filter((_,i)=>i!==index));input.current?.focus();}}><Glyph icon="close"/></button>
    </li>)}</ul>}
    {!single&&<div className="combobox">
      <Glyph icon="search"/>
      <input ref={input} id={id} role="combobox" aria-expanded={open&&items.length>0} aria-controls={listId} aria-autocomplete="list"
        aria-activedescendant={open&&active>=0?listId+'-'+active:undefined} aria-invalid={error?true:undefined} aria-describedby={error?id+'-error':undefined}
        autoComplete="off" value={query} placeholder={placeholder||'Search or add …'} maxLength={255}
        onChange={e=>{pendingEnter.current=false;setQuery(e.target.value);setOpen(true);}} onFocus={()=>setOpen(true)} onBlur={()=>{if(pendingEnter.current){pendingEnter.current=false;const exact=items.find(i=>i.create||i.record.name.toLowerCase()===lower);if(exact)pick(exact);}setOpen(false);}} onKeyDown={key}/>
      {open&&(items.length>0||loading)&&<ul className="picker-options" id={listId} role="listbox" aria-label={text}>
        {items.map((item,index)=><li key={item.record?.id||'create'} id={listId+'-'+index} role="option" aria-selected={index===active}
          className={(index===active?'active ':'')+(item.create?'create':'')} onMouseDown={e=>e.preventDefault()} onClick={()=>pick(item)}>
          {item.create?<><Glyph icon="add"/><span>Add new{kind==='people'?' person':''} “{item.create}”</span></>:
            <><span>{describe(kind,item.record)}</span>{item.record.alternativeNames?.length>0&&<small>{item.record.alternativeNames.join(' · ')}</small>}{item.record.handle&&<small>@{item.record.handle}</small>}<small>{item.record.videoCount} {item.record.videoCount===1?'video':'videos'}</small></>}
        </li>)}
        {loading&&items.length===0&&<li className="loading" role="presentation">Searching …</li>}
      </ul>}
    </div>}
    {hint&&<small>{hint}</small>}
    {error&&<small className="field-error" id={id+'-error'}>{error}</small>}
  </div>;
}

/** People credited on a video, per role, in order. */
export function Credits({lib,profile,value,onChange,error}){
  return <div className="credits">{roles.map(role=>{
    const entries=value[role]||[],name=roleLabel(profile,role);
    // A new person added under both roles is one person: the second entry shares the first one's reference.
    const set=next=>onChange({...value,[role]:next.map(entry=>{
      if(!entry.isNew)return entry;
      const twin=roles.filter(r=>r!==role).flatMap(r=>value[r]||[]).find(o=>o.isNew&&o.name.toLowerCase()===entry.name.toLowerCase());
      return twin?{...entry,ref:twin.ref}:entry;
    })});
    const move=(from,to)=>{const next=[...entries];next.splice(to,0,next.splice(from,1)[0]);set(next);};
    return <fieldset key={role} className="credit-role"><legend>{name}</legend>
      {entries.length?<ol className="credit-list">{entries.map((entry,index)=><li key={entry.id||entry.ref}>
        <span className="credit-position" aria-hidden="true">{index+1}</span>
        <span className="credit-name">{entry.reference?entry.detail:entry.name}{entry.isNew&&<Badge tone="accent">New</Badge>}</span>
        <span className="credit-actions">
          <Action type="button" icon="up" label={'Move '+entry.name+' up'} disabled={index===0} onClick={()=>move(index,index-1)}/>
          <Action type="button" icon="down" label={'Move '+entry.name+' down'} disabled={index===entries.length-1} onClick={()=>move(index,index+1)}/>
          <Action type="button" icon="close" label={'Remove '+entry.name+' from '+name} onClick={()=>set(entries.filter((_,i)=>i!==index))}/>
        </span>
      </li>)}</ol>:<p className="hint">Nobody yet.</p>}
      <RecordPicker lib={lib} kind="people" label={'Add to '+name} chips={false} value={entries} onChange={set} placeholder="Search people or add a new person"/>
    </fieldset>;
  })}{error&&<p className="field-error" role="alert">{error}</p>}</div>;
}

/** A modal confirmation with its own busy state and error. */
export function ConfirmDialog({title,children,confirmLabel,danger=false,disabled=false,wide=false,onConfirm,onClose}){
  const dialog=useRef(null),[busy,setBusy]=useState(false),[error,setError]=useState('');
  useEffect(()=>{const trigger=document.activeElement;dialog.current?.showModal();return ()=>{if(trigger?.isConnected)trigger.focus({preventScroll:true});};},[]);
  async function confirm(){
    setBusy(true);setError('');
    try{await onConfirm();}catch(e){setError(e.message);setBusy(false);}
  }
  return <dialog className={'confirm-dialog'+(wide?' wide':'')} ref={dialog} aria-labelledby="confirm-title" onCancel={e=>{e.preventDefault();if(!busy)onClose();}}>
    <h2 id="confirm-title">{title}</h2>
    {children}
    {error&&<p className="notice error" role="alert">{error}</p>}
    <div className="actions"><Button type="button" danger={danger} primary={!danger} label={busy?'Working …':confirmLabel} disabled={busy||disabled} onClick={confirm}/>
      <Button type="button" label="Cancel" disabled={busy} onClick={onClose}/></div>
  </dialog>;
}

/** Thumbnail of a stored preview image, with a symbol when there is none or it cannot be loaded. */
export function Thumb({lib,image,icon='video',large=false}){
  const [failed,setFailed]=useState(false);
  useEffect(()=>{setFailed(false);},[image]);
  return <span className={'thumb'+(large?' large':'')}>{image&&!failed?
    <img src={'/admin/libraries/'+lib+'/previews/'+image+'?size='+(large?1280:320)} alt="" loading="lazy" onError={()=>setFailed(true)}/>:<Glyph icon={icon}/>}</span>;
}

/** Status line for messages after actions, announced to screen readers. */
export function Status({message}){
  return <p className={'notice'+(message?.tone==='error'?' error':'')} role="status">{message?.text||''}</p>;
}

/**
 * Asks before leaving a form with unsaved changes, by link or by closing the page. Set the returned ref to true
 * before navigating away on purpose, such as after saving.
 */
export function useLeaveGuard(dirty,message){
  const leaving=useRef(false);
  useEffect(()=>{
    if(!dirty)return;
    const unload=event=>{event.preventDefault();event.returnValue='';};
    const click=event=>{
      // Modified or non-primary clicks open a new tab or window and leave this page as it is.
      if(event.button!==0||event.ctrlKey||event.metaKey||event.shiftKey||event.altKey)return;
      const link=event.target.closest?.('a[href]');
      if(!link||leaving.current||link.target==='_blank'||event.defaultPrevented)return;
      if(confirm(message))leaving.current=true;
      else{event.preventDefault();event.stopPropagation();}
    };
    window.addEventListener('beforeunload',unload);document.addEventListener('click',click,true);
    return ()=>{window.removeEventListener('beforeunload',unload);document.removeEventListener('click',click,true);};
  },[dirty]);
  return leaving;
}
