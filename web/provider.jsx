import {Badge,Button,Section,formatDate,ask} from './actions.jsx';
import {LibraryAccess} from './access.jsx';
import React,{useState} from 'react';

function IssuedKey({token}){
  const [copied,setCopied]=useState(false);
  return <div className="key"><p><strong>Copy the new API key now.</strong> It is shown only once.</p><code>{token}</code>
    <div className="actions"><Button type="button" icon="copy" label={copied?'Copied':'Copy key'} onClick={async()=>{
      try{await navigator.clipboard.writeText(token);setCopied(true);}catch{setCopied(false);}
    }}/></div></div>;
}

export function NewProvider({state,api,run}){
  const [issued,setIssued]=useState(null);
  if(issued)return <><IssuedKey token={issued.token}/>
    <div className="actions"><Button primary icon="next" label="Open API key" href={'#providers/'+issued.id}/></div></>;
  return <form onSubmit={event=>{
    event.preventDefault();
    const form=new FormData(event.currentTarget);
    const libraries=state.libraries.filter(l=>form.get('lib-'+l.id)!=='none').map(l=>({id:l.id,writable:form.get('lib-'+l.id)==='write'}));
    run(async()=>setIssued(await api('providers','POST',{name:form.get('name'),libraries})),'API key created.');
  }}>
    <label>Name<input required name="name"/><small>For example the name of the script or agent that uses the key.</small></label>
    {state.libraries.length>0&&<fieldset className="options"><legend>Libraries</legend>
      {state.libraries.map(l=><label key={l.id}>{l.name}<select name={'lib-'+l.id} defaultValue="write"><option value="none">No access</option><option value="read">Read</option><option value="write">Read and write</option></select></label>)}
      <small>Videos the key creates belong to it. It changes videos of other owners only when it takes them over explicitly.</small></fieldset>}
    <Button primary icon="key" label="Issue API key"/>
  </form>;
}

/** One page for an API key: its facts, library access, key replacement and status. */
export function Provider({provider,state,api,run,saveGrant}){
  const [issued,setIssued]=useState(null);
  const path='providers/'+provider.id;
  return <>
    <Section title="Key">
      <dl className="facts">
        <div><dt>Status</dt><dd>{provider.active?<Badge tone="ok">Active</Badge>:<Badge tone="warn">Disabled</Badge>}</dd></div>
        <div><dt>Key ID</dt><dd><code>{provider.keyId}</code></dd></div>
        <div><dt>Last used</dt><dd>{provider.lastUsed?formatDate(provider.lastUsed):'Never'}</dd></div>
      </dl>
    </Section>
    <Section title="Library access" hint="Read lets the key read metadata. Read and write lets it create videos and assign discovered files.">
      <LibraryAccess kind="provider" account={provider.id} state={state} grants={state.grants}
        save={(library,level)=>saveGrant(library,'provider',provider.id,level)}/>
    </Section>
    <Section title={provider.active?'Disable API key':'Enable API key'}
      hint={provider.active?'Requests with this key are rejected while it is disabled. Its videos keep their metadata but lose their owner, so plugins can take them over.':'Enabling restores the access granted in each library. Videos it owned before stay without owner until it takes them over again.'}>
      <Button icon="power" label={provider.active?'Disable API key':'Enable API key'} onClick={async()=>{if(!provider.active||await ask({title:'Disable '+provider.name+'?',body:'Requests with this key are rejected and its videos lose their owner.',confirm:'Disable API key',danger:true}))run(()=>api(path+'/enabled','PUT',{enabled:!provider.active}),provider.active?'API key disabled.':'API key enabled.');}}/>
    </Section>
    <Section danger title="Replace key" hint="The current key stops working immediately. Update the script or agent with the new key afterwards.">
      {issued&&<IssuedKey token={issued.token}/>}
      <Button danger icon="key" label="Replace key…" onClick={async()=>{
        if(await ask({title:'Replace the key of '+provider.name+'?',body:'The current key stops working immediately.',confirm:'Replace key',danger:true}))run(async()=>setIssued(await api(path+'/rotate','POST')),'Key replaced.');
      }}/>
    </Section>
  </>;
}
