import {Action} from './actions.jsx';
import React,{useState} from 'react';

export function Setup({first,create}) {
  const [step,setStep]=useState(1), [name,setName]=useState(''), [folder,setFolder]=useState('/media');
  return <><h1>{first?'Create your first library':'Add library'}</h1>
    <p className="steps">Step {step} of 3 · {step===1?'Name your library':'Choose a media folder'}</p>
    <form onSubmit={e=>{e.preventDefault(); if(step===1)setStep(2); else create(name,folder);}}>
      {step===1?<label>Library name<input autoFocus required value={name} onChange={e=>setName(e.target.value)}/></label>:
      <label>Media folder for {name}<input autoFocus required value={folder} onChange={e=>setFolder(e.target.value)}/><small>Use the path mounted on the server, such as /media.</small></label>}
      <div className="actions">{step===2&&<Action icon="back" label="Back" type="button" onClick={()=>setStep(1)}/> }
      <Action primary icon={step===1?"next":"save"} label={step===1?"Next":"Create library"}/></div>
    </form></>;
}

export function AccessList({lib,state,save}) {
  return <>{['user','provider'].map(kind=>{
    const users=kind==='user', rows=users?state.users:state.providers, grants=users?state.userGrants:state.grants;
    return <section key={kind}><h2>{users?'User access':'Provider access'}</h2>
      {rows.map(row=>{
        const grant=grants.find(g=>g.id===row.id&&g.library===lib.id);
        const value=grant?(grant.writable?'write':'read'):'none';
        return <form className="accessrow" key={row.id+value} onSubmit={e=>{e.preventDefault();save(kind,row.id,new FormData(e.currentTarget).get('access'));}}>
          <label>{row.name}{!row.active&&' (disabled)'}<select aria-label={row.name} name="access" defaultValue={value}><option value="none">No access</option><option value="read">Read</option>{!users&&<option value="write">Read and write</option>}</select></label>
          <Action icon="save" label="Save"/></form>;
      })}
      {!rows.length&&<p>No {users?'users':'providers'} yet. <a href={users?'#users/new':'#providers/new'}>{users?'Add user':'Add provider'}</a></p>}
    </section>;
  })}</>;
}

export function Inventory({state,lib,scan}) {
  const folders=state.folders.filter(f=>f.library===lib.id&&!f.removed);
  return <><p className="summary"><strong>{lib.playable}</strong> playable {lib.playable===1?'video':'videos'} · {lib.assigned} of {lib.discovered} files assigned</p>
    <div className="heading"><h2>Media folders</h2><Action icon="scan" label="Start scan" onClick={scan}/></div>
    {folders.map(f=><article key={f.id}><strong>{f.path}</strong><p>{f.activeScan?'Scanning · '+f.scanFiles+' files checked':!f.lastScan?'Scan pending':f.reachable?'Reachable':'Unavailable'}</p>
      {f.lastSuccessfulScan>0&&<small>Last successful scan · {new Date(f.lastSuccessfulScan*1000).toLocaleString('en')}</small>}</article>)}
    {!folders.length&&<p>No media folders mounted. <a href={'#libraries/'+lib.id+'/folders'}>Add folder</a></p>}
    {lib.discovered>0&&!lib.playable&&<p>A metadata provider can assign discovered files to a video. <a href={'#libraries/'+lib.id+'/access'}>Manage provider access</a></p>}
    <p><a href="/player.html">Open library player</a></p><small>Library ID · <code>{lib.id}</code></small></>;
}
