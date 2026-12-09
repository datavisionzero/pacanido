import React,{useState} from 'react';
import {kinds,plural,roleLabel} from './catalog-model.jsx';
import {ConfirmDialog,RecordPicker} from './catalog-controls.jsx';

/** The links the bulk editor changes. People are changed per role; replacing them is not offered, as it would cover both roles. */
const rows=profile=>[
  {key:'studios',kind:'studios',label:'Studios',modes:['add','replace','remove']},
  {key:'Actor',kind:'people',role:'Actor',label:roleLabel(profile,'Actor'),modes:['add','remove']},
  {key:'Director',kind:'people',role:'Director',label:roleLabel(profile,'Director'),modes:['add','remove']},
  {key:'tags',kind:'tags',label:'Tags',modes:['add','replace','remove']},
  {key:'genres',kind:'genres',label:'Genres',modes:['add','replace','remove']},
  {key:'categories',kind:'categories',label:'Categories',modes:['add','replace','remove']}
];
const modeNames={keep:'Keep',add:'Add',replace:'Replace with',remove:'Remove',set:'Set',clear:'Clear'};

function Modes({name,modes,value,onChange}){
  return <div className="segmented bulk-modes" role="radiogroup" aria-label={name}>{['keep',...modes].map(mode=>
    <label key={mode}><input type="radio" name={'bulk-'+name} value={mode} checked={value===mode} onChange={()=>onChange(mode)}/><span>{modeNames[mode]}</span></label>)}</div>;
}

/**
 * Changes the links, the source and the lock of the selected videos. Each row is left alone unless the administrator
 * chooses to add, replace or remove; names without a match become new records when the change is applied.
 */
export function BulkVideoEditor({lib,profile,count,onSave,onClose}){
  const fields=rows(profile);
  const [changes,setChanges]=useState(()=>Object.fromEntries(fields.map(f=>[f.key,{mode:'keep',value:[]}])));
  const [source,setSource]=useState({mode:'keep',value:[]}),[lock,setLock]=useState(true);
  const change=(key,next)=>setChanges(c=>({...c,[key]:{...c[key],...next}}));
  const active=fields.filter(f=>{const c=changes[f.key];return c.mode==='replace'||c.mode!=='keep'&&c.value.length>0;});
  const sourceActive=source.mode==='clear'||source.mode==='set'&&source.value.length>0;
  const ready=active.length>0||sourceActive;
  function body(){
    const add=[],remove=[],replace=[],result={};
    const link=(f,entry)=>({...(entry.id?{recordId:entry.id}:{kind:f.kind,name:entry.name}),...(f.role?{role:f.role}:{})});
    for(const f of active){
      const c=changes[f.key];
      if(c.mode==='replace')replace.push(f.kind);
      if(c.mode==='remove')remove.push(...c.value.map(entry=>({recordId:entry.id,...(f.role?{role:f.role}:{})})));
      else add.push(...c.value.map(entry=>link(f,entry)));
    }
    if(add.length)result.add=add;
    if(remove.length)result.remove=remove;
    if(replace.length)result.replace=replace;
    if(source.mode==='clear')result.sourceId=null;
    else if(sourceActive){const s=source.value[0];if(s.id)result.sourceId=s.id;else result.newSource=s.name;}
    if(lock)result.locked=true;
    return result;
  }
  const summary=[...active.map(f=>modeNames[changes[f.key].mode].toLowerCase()+' '+f.label.toLowerCase()),...(sourceActive?[source.mode==='clear'?'clear source':'set source']:[])];
  return <ConfirmDialog wide title={'Edit '+plural(count,'video','videos')} confirmLabel={'Apply to '+plural(count,'video','videos')} disabled={!ready}
    onClose={onClose} onConfirm={()=>onSave(body(),plural(count,'video','videos')+' changed.')}>
    <p className="hint">Choose what to change. Everything you leave on Keep stays as it is in each video.</p>
    <div className="bulk-fields">
      {fields.map(f=>{const c=changes[f.key],k=kinds[f.kind];return <fieldset key={f.key} className={'bulk-field'+(c.mode!=='keep'?' active':'')}>
        <legend>{f.label}</legend>
        <Modes name={f.label} modes={f.modes} value={c.mode} onChange={mode=>change(f.key,{mode,value:mode==='remove'?c.value.filter(e=>e.id):c.value})}/>
        {c.mode!=='keep'&&<RecordPicker lib={lib} kind={f.kind} label={c.mode==='remove'?f.label+' to remove':c.mode==='replace'?'New '+f.label.toLowerCase():f.label+' to add'}
          value={c.value} onChange={value=>change(f.key,{value})} allowCreate={c.mode!=='remove'}
          placeholder={c.mode==='remove'?'Search '+k.plural.toLowerCase():'Search or add '+(f.kind==='people'?'a person':k.singular)}
          hint={c.mode==='replace'?'Removes the '+f.label.toLowerCase()+' the videos have now'+(c.value.length?' and sets these instead.':'. Leave empty to remove all.'):undefined}/>}
      </fieldset>;})}
      <fieldset className={'bulk-field'+(source.mode!=='keep'?' active':'')}>
        <legend>Source</legend>
        <Modes name="Source" modes={['set','clear']} value={source.mode} onChange={mode=>setSource(s=>({...s,mode}))}/>
        {source.mode==='set'&&<RecordPicker lib={lib} kind="sources" label="Source" multiple={false} value={source.value} onChange={value=>setSource(s=>({...s,value}))} placeholder="Search or add a source"/>}
      </fieldset>
    </div>
    <label className="save-lock bulk-lock"><input type="checkbox" checked={lock} onChange={e=>setLock(e.target.checked)}/><span>Lock the changed videos
      <small>Their owners then keep these corrections instead of overwriting them with their next result. Unchecked, each video keeps its current lock.</small></span></label>
    <p className="hint" aria-live="polite">{ready?'Will '+summary.join(', ')+'.':'Nothing to change yet.'}</p>
  </ConfirmDialog>;
}

const describe=(kind,record)=>[kind==='categories'&&record.relatedName?'in '+record.relatedName:null,plural(record.videoCount,'video','videos')].filter(Boolean).join(' · ');

/** Merges the selected records into the one the administrator keeps. */
export function RecordMerge({kind,records,onMerge,onClose}){
  const k=kinds[kind];
  const [target,setTarget]=useState(()=>[...records].sort((a,b)=>b.videoCount-a.videoCount)[0]?.id);
  const kept=records.find(r=>r.id===target);
  return <ConfirmDialog title={'Merge '+plural(records.length,k.singular,kind==='people'?'people':k.plural.toLowerCase())} confirmLabel={kept?'Keep '+kept.name:'Merge'} disabled={!kept}
    onClose={onClose} onConfirm={()=>onMerge(kept)}>
    <p>Choose the {k.singular} to keep. The videos{kind==='people'?', credits and studios':kind==='categories'?' and subcategories':''} of the others move to it, then the others are deleted. Their own fields are not copied.</p>
    <fieldset className="merge-choice"><legend className="visually-hidden">Keep</legend>{records.map(r=><label key={r.id} className={r.id===target?'selected':undefined}>
      <input type="radio" name="merge-target" checked={r.id===target} onChange={()=>setTarget(r.id)}/>
      <span><strong>{r.name}</strong><small>{describe(kind,r)}</small></span>
    </label>)}</fieldset>
  </ConfirmDialog>;
}

const consequences={
  people:'Their credits are removed and they are cleared as owners of studios. The videos stay.',
  studios:'The videos stay; they just no longer name these studios.',
  categories:'The videos stay in the library. Subcategories that are not selected must be moved or deleted first.',
  sources:'The videos stay; their source is cleared.',
  genres:'The videos stay; they just lose these genres.',
  tags:'The videos stay; they just lose these tags.'
};

export function RecordDelete({kind,records,onDelete,onClose}){
  const k=kinds[kind],many=kind==='people'?'people':k.plural.toLowerCase();
  const shown=records.slice(0,8);
  return <ConfirmDialog danger title={'Delete '+plural(records.length,k.singular,many)+'?'} confirmLabel={'Delete '+plural(records.length,k.singular,many)}
    onClose={onClose} onConfirm={onDelete}>
    <ul className="delete-list">{shown.map(r=><li key={r.id}>{r.name} <small className="hint">{describe(kind,r)}</small></li>)}
      {records.length>shown.length&&<li className="hint">and {records.length-shown.length} more</li>}</ul>
    <p>{consequences[kind]}</p>
  </ConfirmDialog>;
}
