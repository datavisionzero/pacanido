import {Action} from './actions.jsx';
import React,{useState} from 'react';

export function Settings({state,api,refresh,report,area,lib}) {
  const [folder,setFolder]=useState('/media'),[children,setChildren]=useState([]);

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
  if(area==='processing') return <>
      <p>Media tools · FFprobe {state.setup.ffprobe?'available':'missing'} · FFmpeg {state.setup.ffmpeg?'available':'missing'} · Data volume {state.setup.dataWritable?'writable':'unavailable'}</p>
      <p>{state.pendingJobs} file versions awaiting analysis</p>
      <form onSubmit={run(async event=>{const data=new FormData(event.currentTarget);await api('processing','PUT',{paused:data.has('paused'),concurrency:Number(data.get('concurrency'))});})}>
        <label>Pause intensive jobs<input type="checkbox" name="paused" defaultChecked={Boolean(state.worker.paused)}/></label>
        <label>Concurrent workers<input type="number" min="1" max="32" name="concurrency" defaultValue={state.worker.concurrency}/></label><Action primary icon="save" label="Save processing settings"/>
      </form>
  </>;
  if(area==='errors') return state.errors.length ? state.errors.map(e=>
    <article className="actions" key={e.id+e.reason}>{e.rel} · {e.step} · {e.reason}
      <Action icon="scan" label="Retry" onClick={run(()=>api('files/'+e.id+'/retry?step='+e.step,'POST'))}/>
    </article>) : <p>No failed jobs.</p>;

  if(area==='folders') return <>
        <label>Folder browser<input value={folder} onChange={e=>setFolder(e.target.value)}/></label><div className="actions"><Action icon="folder" label="Show subfolders" onClick={run(()=>browse(folder))}/>
        {children.map(d=><button className="quiet" key={d.path} onClick={run(()=>browse(d.path))}>{d.name}</button>)}
        <Action primary icon="add" label="Add folder" onClick={run(()=>api('libraries/'+lib.id+'/folders','POST',{path:folder}))}/></div>
        {state.folders.filter(f=>f.library===lib.id&&!f.removed).map(f=><form key={f.id} onSubmit={run(async event=>{
          const data=new FormData(event.currentTarget);
          await api('libraries/'+lib.id+'/folders/'+f.id,'PUT',{path:data.get('path'),exclude:data.get('exclude').split('\n').map(s=>s.trim()).filter(Boolean)});
        })}><label>Folder path<input name="path" defaultValue={f.path}/></label><label>Excluded subdirectories (one path per line)<textarea name="exclude" defaultValue={JSON.parse(f.exclusions).join('\n')}/></label><div className="actions"><Action primary icon="save" label="Save folder"/>
        <Action icon="trash" label="Remove folder" danger type="button" onClick={run(()=>api('libraries/'+lib.id+'/folders/'+f.id,'DELETE'))}/></div></form>)}
  </>;

  if(area==='scan') return <form onSubmit={run(async event=>{
    const data=new FormData(event.currentTarget);
    await api('libraries/'+lib.id+'/processing','PATCH',{
      scanIntervalSeconds:Number(data.get('interval')),sha256:data.has('sha256'),
      generatePreviews:data.has('preview'),generateSprites:data.has('sprites')
    });
  })}>
    <label>Scan interval in seconds<input type="number" min="1" name="interval" defaultValue={lib.scanInterval}/></label>
    {Object.entries({sha256:['Compute SHA-256',lib.sha256],preview:['Generate previews',lib.previewEnabled],sprites:['Generate sprite sheets',lib.spritesEnabled]}).map(([name,[label,value]])=>
      <label key={name}>{label}<input type="checkbox" name={name} defaultChecked={Boolean(value)}/></label>)}
    <Action primary icon="save" label="Save scan settings"/>
  </form>;

  if(area==='general') return <>
    <form onSubmit={run(event=>api('libraries/'+lib.id+'/processing','PATCH',{name:new FormData(event.currentTarget).get('name')}))}>
      <label>Display name<input name="name" required defaultValue={lib.name}/></label><Action primary icon="save" label="Save name"/>
    </form>
    <section><h2>Delete library</h2><p>Original media files stay on disk.</p>
      <Action icon="trash" label="Delete library" danger onClick={run(async()=>{
        if(confirm('Delete '+lib.name+' with '+lib.discovered+' files and '+lib.videoCount+' catalog videos?')){
          await api('libraries/'+lib.id+'?confirm=true','DELETE');location.hash='libraries';
        }
      })}/>
    </section>
  </>;
  return null;
}
