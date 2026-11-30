import {Action} from './actions.jsx';
import React,{useState} from 'react';

export function Provider({provider,section,api,run}){
  const [issued,setIssued]=useState(null);
  const keyNotice=issued&&<p className="key">Copy the new API key now<br/><code>{issued.token}</code></p>;
  if(!provider) return issued?<>{keyNotice}<a href={'#providers/'+issued.id+'/keys'}>Open provider keys</a></>:
    <form onSubmit={event=>{
      event.preventDefault();
      const name=new FormData(event.currentTarget).get('name');
      run(async()=>setIssued(await api('providers','POST',{name})),'Provider created.');
    }}>
      <label>Provider name<input required name="name"/></label><Action primary icon="key" label="Issue API key"/>
    </form>;
  const path='providers/'+provider.id;
  if(section==='keys') return <section>
    <p>Key ID · <code>{provider.keyId}</code></p>
    <p>{provider.lastUsed?'Last used on '+new Date(provider.lastUsed*1000).toLocaleDateString('en'):'Never used'}</p>
    <Action icon="key" label="Replace key" onClick={()=>{
      if(confirm('Replace the current key for '+provider.name+'?'))run(async()=>setIssued(await api(path+'/rotate','POST')));
    }}/> {keyNotice}
  </section>;
  return <section><h2>Provider status</h2><p>{provider.active?'Active':'Disabled'}</p>
    <Action icon="power" label={provider.active?'Disable':'Enable'} onClick={()=>run(()=>api(path+'/enabled','PUT',{enabled:!provider.active}))}/>
  </section>;
}
