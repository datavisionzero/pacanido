import React,{useState} from 'react';

export function Settings({state,api,refresh,report,area,lib}) {
  const [folder,setFolder]=useState('/media'),[children,setChildren]=useState([]),[secret,setSecret]=useState('');
  const [account,setAccount]=useState(state.users[0]?.id||'');

  function run(work){
    return async event=>{
      event.preventDefault();
      try {await work(event);await refresh();report('Changes saved.');}
      catch(e){report(e.message);}
    };
  }
  async function browse(path) {
    const results=await api('folders?path='+encodeURIComponent(path));
    setFolder(path);setChildren(results);
  }
  return <>
    {area==='system' && <section><h2>Processing</h2>
      <p>Media tools · FFprobe {state.setup.ffprobe?'available':'missing'} · FFmpeg {state.setup.ffmpeg?'available':'missing'} · Data volume {state.setup.dataWritable?'writable':'unavailable'}</p>
      <p>{state.pendingJobs} file versions awaiting analysis</p>
      <form onSubmit={run(async event=>{const data=new FormData(event.currentTarget);await api('processing','PUT',{paused:data.has('paused'),concurrency:Number(data.get('concurrency'))});})}>
        <label>Pause intensive jobs<input type="checkbox" name="paused" defaultChecked={Boolean(state.worker.paused)}/></label>
        <label>Concurrent workers<input type="number" min="1" max="32" name="concurrency" defaultValue={state.worker.concurrency}/></label><button>Save processing settings</button>
      </form>
      {state.errors.map(e=><article key={e.id+e.reason}>{e.rel} · {e.step} · {e.reason}<button onClick={run(()=>api('files/'+e.id+'/retry?step='+e.step,'POST'))}>Retry</button></article>)}
    </section>}
    {area==='folders' && <section><h2>Folder settings</h2>
      {lib&&<><form key={lib.id} onSubmit={run(async event=>{
        const data=new FormData(event.currentTarget);
        await api('libraries/'+lib.id+'/processing','PATCH',{name:data.get('name'),scanIntervalSeconds:Number(data.get('interval')),sha256:data.has('sha256'),generatePreviews:data.has('preview'),generateSprites:data.has('sprites')});
      })}>
        <label>Display name<input name="name" required defaultValue={lib.name}/></label><label>Scan interval in seconds<input type="number" min="1" name="interval" defaultValue={lib.scanInterval}/></label>
        {Object.entries({sha256:['Compute SHA-256',lib.sha256],preview:['Generate previews',lib.previewEnabled],sprites:['Generate sprite sheets',lib.spritesEnabled]}).map(([name,[label,value]])=><label key={name}>{label}<input type="checkbox" name={name} defaultChecked={Boolean(value)}/></label>)}
        <button>Save library</button></form>
        <label>Folder browser<input value={folder} onChange={e=>setFolder(e.target.value)}/></label><button onClick={run(()=>browse(folder))}>Show subfolders</button>
        {children.map(d=><button key={d.path} onClick={run(()=>browse(d.path))}>{d.name}</button>)}
        <button onClick={run(()=>api('libraries/'+lib.id+'/folders','POST',{path:folder}))}>Add folder</button>
        {state.folders.filter(f=>f.library===lib.id&&!f.removed).map(f=><form key={f.id} onSubmit={run(async event=>{
          const data=new FormData(event.currentTarget);
          await api('libraries/'+lib.id+'/folders/'+f.id,'PUT',{path:data.get('path'),exclude:data.get('exclude').split('\n').map(s=>s.trim()).filter(Boolean)});
        })}><label>Folder path<input name="path" defaultValue={f.path}/></label><label>Excluded subdirectories (one path per line)<textarea name="exclude" defaultValue={JSON.parse(f.exclusions).join('\n')}/></label><button>Save folder</button>
        <button type="button" onClick={run(()=>api('libraries/'+lib.id+'/folders/'+f.id,'DELETE'))}>Remove folder</button></form>)}
        <button onClick={run(async()=>{if(confirm('Delete '+lib.name+' with '+lib.discovered+' files and '+lib.videoCount+' catalog videos? Original media files stay on disk.')) {await api('libraries/'+lib.id+'?confirm=true','DELETE');location.hash='libraries';}})}>Delete library</button></>}
    </section>}
    {area==='users' && <section><h2>Manage account</h2>
      <label>User<select aria-label="User" value={account} onChange={e=>{setAccount(e.target.value);setSecret('');}}>{state.users.map(u=><option key={u.id} value={u.id}>{u.name}</option>)}</select></label>
      <form onSubmit={run(async event=>{const data=new FormData(event.currentTarget);event.currentTarget.reset();setSecret((await api('users/'+account+'/recovery','POST',{password:data.get('password')})).code);})}>
        <label>Your administrator password<input type="password" name="password" autoComplete="current-password" required/></label><button>Issue recovery code</button>
        {secret&&<p>Recovery code · <code>{secret}</code></p>}</form>
      {state.users.filter(u=>u.id===account).map(u=><section key={u.id}><button onClick={run(()=>api('users/'+account,'PATCH',{active:!u.active}))}>{u.active?'Deactivate account':'Activate account'}</button>
      <button onClick={run(()=>api('users/'+account,'PATCH',{administrator:!u.admin}))}>{u.admin?'Revoke administrator access':'Grant administrator access' }</button>
      <button onClick={run(async()=>{if(confirm('Permanently delete '+u.name+' and their personal data?')) await api('users/'+account,'PATCH',{confirmDelete:true});})}>Delete account</button></section>)}
    </section>}
  </>;
}
