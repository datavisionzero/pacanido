import {Badge,Button,Section,formatDate,shortPath} from './actions.jsx';
import {FolderBrowser} from './folder-browser.jsx';
import {AccessRow} from './access.jsx';
import React,{useState} from 'react';

export const librarySections={overview:'Overview',folders:'Folders & scan',metadata:'Metadata',access:'Access',general:'Settings'};
// Tabs that were merged into others keep working as addresses.
export const libraryRedirects={plugins:'metadata',scan:'folders'};
const plural=(n,one,many)=>n+' '+(n===1?one:many);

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


/** One segmented choice per account; every change is saved immediately. */
export function AccessList({lib,state,save}) {
  return <>{['user','provider'].map(kind=>{
    const users=kind==='user', rows=users?state.users:state.providers, grants=users?state.userGrants:state.grants;
    return <Section key={kind} title={users?'Users':'API keys'} hint={users?'Users with read access can browse and play this library. Administrators need a grant as well.':
        'Scripts and agents with write access create videos and assign discovered files. Connect services and enable plugins under Metadata sources.'}>
      {rows.length?<div className="access-list">{rows.map(row=>{
        const grant=grants.find(g=>g.id===row.id&&g.library===lib.id);
        return <AccessRow key={row.id} row={row} kind={kind} value={grant?(grant.writable?'write':'read'):'none'} save={save}/>;
      })}</div>:<p className="empty">No {users?'users':'API keys'} yet. <a href={users?'#users/new':'#providers/new'}>{users?'Add user':'Add API key'}</a></p>}
    </Section>;
  })}</>;
}

export function folderStatus(f){
  if(f.activeScan)return <Badge tone="accent">Scanning · {f.scanFiles} files checked</Badge>;
  if(!f.lastScan)return <Badge>Scan pending</Badge>;
  return f.reachable?<Badge tone="ok">Reachable</Badge>:<Badge tone="warn">Unavailable</Badge>;
}

/** A folder path relative to the media root, with the full path on hover. */
export function FolderPath({path,root}){
  return <strong className="path" title={path}>{shortPath(path,root)}</strong>;
}

export function Overview({state,lib}) {
  const folders=state.folders.filter(f=>f.library===lib.id&&!f.removed);
  const base='#libraries/'+lib.id, unassigned=lib.discovered-lib.assigned;
  const unreachable=folders.filter(f=>f.lastScan&&!f.reachable&&!f.activeScan);
  const attention=[
    unassigned>0&&['unassigned',<>{plural(unassigned,'discovered file is','discovered files are')} not assigned to a video yet.
      {!lib.pluginCount&&' The file name plugin creates videos from folder and file names; other sources and API keys add richer metadata.'}</>,
      [['#catalog/'+lib.id+'/unassigned','Show files without video'],...lib.pluginCount?[]:[[base+'/metadata','Set up metadata sources']]]],
    lib.unowned>0&&['unowned',<>{plural(lib.unowned,'video has','videos have')} no owner.</>,[[base+'/metadata','Hand them to a source']]],
    unreachable.length>0&&['unreachable',<>{plural(unreachable.length,'media folder is','media folders are')} unavailable: {unreachable.map(f=>shortPath(f.path,state.mediaRoot)).join(', ')}.</>,
      [[base+'/folders','Check folders']]]
  ].filter(Boolean);
  return <>
    <Section title="Videos" actions={<Button icon="video" label="Browse catalog" href={'#catalog/'+lib.id}/>}>
      <dl className="stats">
        <div><dt>Playable videos</dt><dd>{lib.playable}</dd></div>
        <div><dt>Files assigned</dt><dd>{lib.assigned} <small>of {lib.discovered}</small></dd></div>
        <div><dt>Catalog videos</dt><dd>{lib.videoCount}</dd></div>
      </dl>
    </Section>
    {attention.length>0&&<Section title="Needs attention" className="attention">
      <ul className="cards">{attention.map(([key,text,links])=><li key={key}><span className="card-main">{text}</span>
        <span className="links">{links.map(([href,label])=><a key={href} href={href}>{label}</a>)}</span></li>)}</ul>
    </Section>}
    <Section title="Media folders" actions={<a href={base+'/folders'}>Manage folders</a>}>
      {folders.length?<ul className="cards">{folders.map(f=><li key={f.id}><div className="card-main"><FolderPath path={f.path} root={state.mediaRoot}/>{folderStatus(f)}
        <small>{f.lastSuccessfulScan>0?'Last successful scan · '+formatDate(f.lastSuccessfulScan):'Not scanned yet'}</small></div></li>)}</ul>:
        <p className="empty">No media folders. <a href={base+'/folders'}>Add folder</a></p>}
    </Section>
  </>;
}
