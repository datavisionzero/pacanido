import {Badge,Button,formatDate} from './actions.jsx';
import React,{useEffect,useState} from 'react';

export function Setup({create,mediaRoot='/media'}) {
  const [step,setStep]=useState(1), [name,setName]=useState(''), [folder,setFolder]=useState(mediaRoot);
  return <>
    <p className="steps">Step {step} of 3 · {step===1?'Name your library':'Choose a media folder'}</p>
    <form onSubmit={e=>{e.preventDefault(); if(step===1)setStep(2); else create(name,folder);}}>
      {step===1?<label>Library name<input autoFocus required value={name} onChange={e=>setName(e.target.value)}/></label>:
      <label>Media folder for {name}<input autoFocus required value={folder} onChange={e=>setFolder(e.target.value)}/><small>Use a path inside the server media mount ({mediaRoot}). More folders can be added later.</small></label>}
      <div className="actions">{step===2&&<Button icon="back" label="Back" type="button" onClick={()=>setStep(1)}/>}
      <Button primary icon={step===1?'next':'save'} label={step===1?'Next':'Create library'}/></div>
    </form></>;
}

const levels={user:[['none','No access'],['read','Read']],provider:[['none','No access'],['read','Read'],['write','Read and write']]};

/** One segmented choice per account; every change is saved immediately. */
export function AccessList({lib,state,save}) {
  return <>{['user','provider'].map(kind=>{
    const users=kind==='user', rows=users?state.users:state.providers, grants=users?state.userGrants:state.grants;
    return <section key={kind} className="group"><h2>{users?'Users':'Metadata providers'}</h2>
      <p className="hint">{users?'Users with read access can browse and play this library. Administrators need a grant as well.':
        'Providers with write access can assign discovered files to catalog videos.'}</p>
      {rows.length?<div className="access-list">{rows.map(row=>{
        const grant=grants.find(g=>g.id===row.id&&g.library===lib.id);
        return <AccessRow key={row.id} row={row} kind={kind} value={grant?(grant.writable?'write':'read'):'none'} save={save}/>;
      })}</div>:<p className="empty">No {users?'users':'providers'} yet. <a href={users?'#users/new':'#providers/new'}>{users?'Add user':'Add provider'}</a></p>}
    </section>;
  })}</>;
}

function AccessRow({row,kind,value,save}){
  const [current,setCurrent]=useState(value);
  useEffect(()=>setCurrent(value),[value]);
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

export function folderStatus(f){
  if(f.activeScan)return <Badge tone="accent">Scanning · {f.scanFiles} files checked</Badge>;
  if(!f.lastScan)return <Badge>Scan pending</Badge>;
  return f.reachable?<Badge tone="ok">Reachable</Badge>:<Badge tone="warn">Unavailable</Badge>;
}

export function Overview({state,lib}) {
  const folders=state.folders.filter(f=>f.library===lib.id&&!f.removed);
  return <>
    <dl className="stats">
      <div><dt>Playable videos</dt><dd>{lib.playable}</dd></div>
      <div><dt>Files assigned</dt><dd>{lib.assigned} <small>of {lib.discovered}</small></dd></div>
      <div><dt>Catalog videos</dt><dd>{lib.videoCount}</dd></div>
    </dl>
    {lib.discovered>0&&!lib.playable&&<p className="callout">Discovered files become playable once a metadata provider assigns them to a video. <a href={'#libraries/'+lib.id+'/access'}>Manage provider access</a></p>}
    <section className="group"><div className="heading"><h2>Media folders</h2><a href={'#libraries/'+lib.id+'/folders'}>Manage folders</a></div>
      {folders.length?<ul className="cards">{folders.map(f=><li key={f.id}><strong className="path">{f.path}</strong>{folderStatus(f)}
        {f.lastSuccessfulScan>0&&<small>Last successful scan · {formatDate(f.lastSuccessfulScan)}</small>}</li>)}</ul>:
        <p className="empty">No media folders. <a href={'#libraries/'+lib.id+'/folders'}>Add folder</a></p>}
    </section>
    <p><a href="/player.html">Open library player</a></p>
  </>;
}
