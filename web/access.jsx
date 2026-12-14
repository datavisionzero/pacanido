import React,{useEffect,useState} from 'react';
import {Badge} from './actions.jsx';

export const levels={user:[['none','No access'],['read','Read']],provider:[['none','No access'],['read','Read'],['write','Read and write']]};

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
