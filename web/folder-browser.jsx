import React,{useEffect,useRef,useState} from 'react';
import {Action,Button,Glyph} from './actions.jsx';

export function FolderBrowser({api,root,initialPath=root,children}){
  const [path,setPath]=useState(initialPath),[folders,setFolders]=useState(null),[error,setError]=useState('');
  const [filter,setFilter]=useState(''),[editing,setEditing]=useState(false);
  const location=useRef(null),generation=useRef(0);

  // Invalidate the selection immediately. Only the latest successful listing can enable saving.
  async function open(next){
    const seq=++generation.current;
    setPath(next);setFolders(null);setError('');setFilter('');setEditing(false);
    location.current?.focus();
    try{
      const rows=await api('folders?path='+encodeURIComponent(next));
      if(seq===generation.current)setFolders(rows);
    }catch(e){if(seq===generation.current)setError(e.message);}
  }
  useEffect(()=>{open(initialPath);return ()=>{generation.current++;};},[initialPath]);

  const separator=root.includes('/')?'/':'\\';
  const base=root.endsWith(separator)?root:root+separator;
  const parts=path.slice(base.length).split(separator).filter(Boolean);
  function go(event){
    event.preventDefault();
    const input=event.currentTarget.elements.path;
    const value=input.value;
    if((value!==root&&!value.startsWith(base))||value.split(separator).includes('..')){
      input.setCustomValidity('Enter a folder inside '+root+'.');input.reportValidity();return;
    }
    const names=value.slice(base.length).split(separator).filter(name=>name&&name!=='.');
    open(names.length?base+names.join(separator):root);
  }
  const query=filter.toLowerCase();
  const visible=query?folders?.filter(d=>d.name.toLowerCase().includes(query)):folders;
  const loading=!folders&&!error;
  return <section className="browser" aria-label="Folder browser">
    <div className="folder-panel">
      <div className="folder-location" tabIndex="-1" ref={location}>
        {editing?<form onSubmit={go}>
          <label>Server folder path<input name="path" autoFocus required defaultValue={path} onInput={e=>e.target.setCustomValidity('')}/></label>
          <div className="actions"><Button primary icon="folder" label="Open folder"/>
            <Button type="button" label="Cancel edit" onClick={()=>{setEditing(false);location.current.focus();}}/></div>
        </form>:<>
          <div><small>{folders?'Selected folder':'Folder path'}</small>
            <nav className="crumbs" aria-label="Folder location">{[root,...parts].map((part,index)=>{
              const target=index===0?root:base+parts.slice(0,index).join(separator);
              return <span className="crumb" key={target}>{index>0&&<Glyph icon="next"/>}
                {target===path?<span aria-current="location">{part}</span>:<button type="button" className="link" onClick={()=>open(target)}>{part}</button>}
              </span>;
            })}</nav>
          </div>
          <Action type="button" icon="edit" label="Enter path" onClick={()=>setEditing(true)}/>
        </>}
      </div>
      {!editing&&<>
        {folders?.length>6&&<input className="folder-filter" type="search" aria-label="Filter subfolders" placeholder="Filter subfolders" value={filter} onChange={e=>setFilter(e.target.value)}/>}
        <div className="visually-hidden" role="status">{loading?'Loading folders…':folders&&path+', '+visible.length+(visible.length===1?' subfolder':' subfolders')}</div>
        {error?<div className="folder-error"><p role="alert">{error}</p><Button type="button" icon="scan" label="Try again" onClick={()=>open(path)}/></div>:
        <ul className="folder-list" aria-label="Subfolders" aria-busy={loading}>
          {visible?.map(d=><li key={d.path}><button type="button" className="row-button" onClick={()=>open(d.path)}>
            <Glyph icon="folder"/><span>{d.name}</span><Glyph icon="next"/>
          </button></li>)}
          {!visible?.length&&<li className="empty">{loading?'Loading folders…':filter?'No matching subfolders.':'No subfolders.'}</li>}
        </ul>}
      </>}
    </div>
    <div className="actions">{children(path,!!folders&&!editing)}</div>
  </section>;
}
