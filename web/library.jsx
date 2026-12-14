import {Badge,Button,formatDate} from './actions.jsx';
import {FolderBrowser} from './folder-browser.jsx';
import React,{useEffect,useState} from 'react';

export const librarySections={overview:'Overview',plugins:'Metadata sources',folders:'Media folders',scan:'Scan & previews',access:'Access',general:'Settings'};

export function Setup({api,create,profiles=[],mediaRoot='/media'}) {
  const [step,setStep]=useState(1), [name,setName]=useState(''), [folder,setFolder]=useState(mediaRoot), [profile,setProfile]=useState('org.pacanido.standard');
  return <>
    <p className="steps">Step {step} of 3 · {step===1?'Name your library':'Choose a media folder'}</p>
    {step===1?<form onSubmit={e=>{e.preventDefault();setStep(2);}}>
      <label>Library name<input autoFocus required value={name} onChange={e=>setName(e.target.value)}/></label>
      {profiles.length>1&&<label>Profile<select value={profile} onChange={e=>setProfile(e.target.value)}>{profiles.map(p=><option key={p.id} value={p.id}>{p.name}</option>)}</select>
        <small>The metadata standard of the library. The standard profile suits most libraries; plugins can bring their own.</small></label>}
      <Button primary icon="next" label="Next"/>
    </form>:<div className="folder-step">
      <h3>Media folder for {name}</h3>
      <p className="hint">Open a folder to select it. Pacanido will scan it and all its subfolders.</p>
      <FolderBrowser api={api} root={mediaRoot} initialPath={folder}>{(path,ready)=><>
        <Button icon="back" label="Back" type="button" onClick={()=>{setFolder(path);setStep(1);}}/>
        <Button primary icon="save" label="Create library" type="button" disabled={!ready} onClick={()=>create(name,path,profile)}/>
      </>}</FolderBrowser>
    </div>}</>;
}

const levels={user:[['none','No access'],['read','Read']],provider:[['none','No access'],['read','Read'],['write','Read and write']]};

/** One segmented choice per account; every change is saved immediately. */
export function AccessList({lib,state,save}) {
  return <>{['user','provider'].map(kind=>{
    const users=kind==='user', rows=users?state.users:state.providers, grants=users?state.userGrants:state.grants;
    return <section key={kind} className="group"><h2>{users?'Users':'API keys'}</h2>
      <p className="hint">{users?'Users with read access can browse and play this library. Administrators need a grant as well.':
        'Scripts and agents with write access create videos and assign discovered files. Connect services and enable plugins under Metadata sources.'}</p>
      {rows.length?<div className="access-list">{rows.map(row=>{
        const grant=grants.find(g=>g.id===row.id&&g.library===lib.id);
        return <AccessRow key={row.id} row={row} kind={kind} value={grant?(grant.writable?'write':'read'):'none'} save={save}/>;
      })}</div>:<p className="empty">No {users?'users':'API keys'} yet. <a href={users?'#users/new':'#providers/new'}>{users?'Add user':'Add API key'}</a></p>}
    </section>;
  })}</>;
}

function AccessRow({row,kind,value,save}){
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
    <p className="overview-links"><a href={"#catalog/"+lib.id}>Browse the catalog</a>{lib.discovered>lib.assigned&&<> · <a href={"#catalog/"+lib.id+"/unassigned"}>{lib.discovered-lib.assigned} without video</a></>}</p>
    {lib.discovered>lib.assigned&&!lib.pluginCount&&<p className="callout">{lib.discovered-lib.assigned} discovered {lib.discovered-lib.assigned===1?'file is':'files are'} not assigned to a video yet. The file name plugin creates videos from folder and file names; other sources and API keys add richer metadata. <a href={'#libraries/'+lib.id+'/plugins'}>Set up metadata sources</a></p>}
    {lib.unowned>0&&<p className="hint">{lib.unowned} {lib.unowned===1?'video has':'videos have'} no owner. <a href={'#libraries/'+lib.id+'/plugins'}>Hand them to a source</a></p>}
    <section className="group"><div className="heading"><h2>Media folders</h2><a href={'#libraries/'+lib.id+'/folders'}>Manage folders</a></div>
      {folders.length?<ul className="cards">{folders.map(f=><li key={f.id}><strong className="path">{f.path}</strong>{folderStatus(f)}
        {f.lastSuccessfulScan>0&&<small>Last successful scan · {formatDate(f.lastSuccessfulScan)}</small>}</li>)}</ul>:
        <p className="empty">No media folders. <a href={'#libraries/'+lib.id+'/folders'}>Add folder</a></p>}
    </section>
    <p><a href="/player.html">Open library player</a></p>
  </>;
}
