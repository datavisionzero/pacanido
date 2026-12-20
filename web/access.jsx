import React,{useEffect,useState} from 'react';
import {Badge} from './actions.jsx';

export const levels={user:[['none','No access'],['read','Read']],provider:[['none','No access'],['read','Read'],['write','Read and upload sprites']]};

/** One segmented access choice. `row` names what the choice is for; every change is saved immediately. */
export function AccessRow({row,kind,value,save}){
  const [current,setCurrent]=useState(value);
  useEffect(()=>{setCurrent(value);},[value]);
  async function choose(level){
    setCurrent(level);
    try{await save(kind,row.id,level);}catch{setCurrent(value);}
  }
  return <fieldset className="access-row">
    <legend className="visually-hidden">{row.name}</legend>
    <div className="access-name"><span aria-hidden="true">{row.name}</span>{kind==='user'&&row.admin?<Badge tone="accent">Administrator</Badge>:null}{!row.active&&<Badge tone="warn">Disabled</Badge>}</div>
    <div className="segmented">{levels[kind].map(([level,label])=><label key={level}>
      <input type="radio" name={'access-'+kind+'-'+row.id} value={level} checked={current===level}
        onChange={()=>choose(level)}/><span>{label}</span></label>)}</div>
  </fieldset>;
}

/** One access row per library for an account. `grants` holds `{library,id,writable}` rows. */
export function LibraryAccess({kind,account,state,grants,save}){
  if(!state.libraries.length)return <p className="empty">No libraries yet. <a href="#libraries/new">Add library</a></p>;
  return <div className="access-list">{state.libraries.map(lib=>{
    const grant=grants.find(g=>g.id===account&&g.library===lib.id);
    // Library rows have no account status, so they never show the Disabled badge.
    return <AccessRow key={lib.id} row={{id:lib.id,name:lib.name,active:true}} kind={kind}
      value={grant?(grant.writable?'write':'read'):'none'} save={(_,library,level)=>save(library,level)}/>;
  })}</div>;
}

/** How many libraries an account may use, for list columns. */
export function libraryCount(state,grants,account){
  const count=state.libraries.filter(lib=>grants.some(g=>g.id===account&&g.library===lib.id)).length;
  if(!state.libraries.length)return <span className="hint">No libraries</span>;
  return count?count+' of '+state.libraries.length:<span className="no-access">None</span>;
}
