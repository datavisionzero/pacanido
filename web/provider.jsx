import {Badge,Button,formatDate} from './actions.jsx';
import React,{useState} from 'react';

function IssuedKey({token}){
  const [copied,setCopied]=useState(false);
  return <div className="key"><p><strong>Copy the new API key now.</strong> It is shown only once.</p><code>{token}</code>
    <div className="actions"><Button type="button" icon="copy" label={copied?'Copied':'Copy key'} onClick={async()=>{
      try{await navigator.clipboard.writeText(token);setCopied(true);}catch{setCopied(false);}
    }}/></div></div>;
}

export function NewProvider({api,run}){
  const [issued,setIssued]=useState(null);
  if(issued)return <><IssuedKey token={issued.token}/>
    <div className="actions"><Button primary icon="next" label="Open provider" href={'#providers/'+issued.id}/></div></>;
  return <form onSubmit={event=>{
    event.preventDefault();
    const name=new FormData(event.currentTarget).get('name');
    run(async()=>setIssued(await api('providers','POST',{name})),'Provider created.');
  }}>
    <label>Provider name<input required name="name"/><small>For example the name of the metadata agent or script.</small></label>
    <Button primary icon="key" label="Issue API key"/>
  </form>;
}

export function Provider({provider,section,api,run}){
  const [issued,setIssued]=useState(null);
  const path='providers/'+provider.id;
  if(section==='keys')return <>
    <dl className="facts">
      <div><dt>Key ID</dt><dd><code>{provider.keyId}</code></dd></div>
      <div><dt>Last used</dt><dd>{provider.lastUsed?formatDate(provider.lastUsed):'Never'}</dd></div>
    </dl>
    {issued&&<IssuedKey token={issued.token}/>}
    <section className="group danger-zone"><h2>Replace key</h2><p>The current key stops working immediately. Update the provider with the new key afterwards.</p>
      <Button danger icon="key" label="Replace key…" onClick={()=>{
        if(confirm('Replace the current key for '+provider.name+'?'))run(async()=>setIssued(await api(path+'/rotate','POST')),'Key replaced.');
      }}/></section>
  </>;
  return <>
    <dl className="facts"><div><dt>Status</dt><dd>{provider.active?<Badge tone="ok">Active</Badge>:<Badge tone="warn">Disabled</Badge>}</dd></div></dl>
    <section className="group"><h2>{provider.active?'Disable provider':'Enable provider'}</h2>
      <p>{provider.active?'Requests with this provider\'s API key are rejected while it is disabled.':'Enabling restores the access granted in each library.'}</p>
      <Button icon="power" label={provider.active?'Disable provider':'Enable provider'} onClick={()=>run(()=>api(path+'/enabled','PUT',{enabled:!provider.active}),provider.active?'Provider disabled.':'Provider enabled.')}/>
    </section>
  </>;
}
