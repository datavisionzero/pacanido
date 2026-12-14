import {Badge,Button,Duration,formatDate,onSubmit} from './actions.jsx';
import {QRCodeSVG} from 'qrcode.react';
import {PhonePairing,loopback} from './phone-pairing.jsx';
import React,{useState} from 'react';

export const systemSections={server:'Server',processing:'Processing',profiles:'Profiles',errors:'Error log',demo:'Demo mode'};

const available=(ok,yes,no)=>ok?<Badge tone="ok">{yes}</Badge>:<Badge tone="warn">{no}</Badge>;

export function Processing({state,api,run}){
  return <>
    <dl className="facts">
      <div><dt>FFprobe</dt><dd>{available(state.setup.ffprobe,'Available','Missing')}</dd></div>
      <div><dt>FFmpeg</dt><dd>{available(state.setup.ffmpeg,'Available','Missing')}</dd></div>
      <div><dt>Data volume</dt><dd>{available(state.setup.dataWritable,'Writable','Unavailable')}</dd></div>
      <div><dt>Awaiting analysis</dt><dd>{state.pendingJobs} file {state.pendingJobs===1?'version':'versions'}</dd></div>
    </dl>
    <form onSubmit={onSubmit(data=>run(()=>api('processing','PUT',{paused:data.has('paused'),concurrency:Number(data.get('concurrency'))}),'Processing settings saved.'))}>
      <label><input type="checkbox" name="paused" defaultChecked={Boolean(state.worker.paused)}/><span>Pause intensive jobs<small>Analysis and image generation wait until resumed.</small></span></label>
      <label>Concurrent workers<input type="number" min="1" max="32" name="concurrency" defaultValue={state.worker.concurrency}/></label>
      <Button primary icon="save" label="Save processing settings"/>
    </form>
  </>;
}

export function ErrorLog({state,api,run}){
  if(!state.errors.length)return <p className="empty">No failed jobs.</p>;
  return <ul className="cards">{state.errors.map(e=><li key={e.id+e.step+e.reason}>
    <div className="card-main"><strong className="path">{e.rel}</strong><Badge tone="warn">{e.step}</Badge><small>{e.reason}</small></div>
    <Button icon="scan" label="Retry" onClick={()=>run(()=>api('files/'+e.id+'/retry?step='+e.step,'POST'),'Retry scheduled.')}/>
  </li>)}</ul>;
}

export function Server({state,api}){
  // Without a configured base URL other devices reach the server at the address this page uses.
  const address=state.baseUrl||(loopback(location.hostname)?null:location.origin);
  return <>
    <dl className="facts">
      <div><dt>Server address</dt><dd>{state.baseUrl?<code>{state.baseUrl}</code>:<>Automatic <span className="hint">(address of each request)</span></>}</dd></div>
      <div><dt>Media root</dt><dd><code>{state.mediaRoot}</code></dd></div>
      <div><dt>Version</dt><dd>{state.version}</dd></div>
    </dl>
    <section>
      <a className="button quiet" href="/pair.html">Connect a TV or app</a>
      <p>Enter the six digits here, or scan the QR code on the TV with your phone’s camera.</p>
    </section>
    <PhonePairing issue={()=>api('device/phone-code','POST')} revoke={keepalive=>api('device/phone-code','DELETE',undefined,keepalive)}/>
    {address?<figure className="qr"><QRCodeSVG value={address} size={128} marginSize={4} title="Server address"/><figcaption>Scan to open this server on another device.</figcaption></figure>:
      <p className="callout">This page is open at a local-only address. Open it at the address other devices use, such as the server’s LAN IP, to show a QR code for that address.</p>}
  </>;
}

export function Demo({state,api,run}){
  const demo=state.demoSettings;
  const [enabled,setEnabled]=useState(!!demo);
  return <form key={demo?.user||'off'} onSubmit={onSubmit(data=>run(()=>api('demo','PUT',enabled?
    {enabled:true,libraries:data.getAll('libraries'),intervalSeconds:Number(data.get('interval'))}:{enabled:false,libraries:[]}),'Demo settings saved.'))}>
    <label><input type="checkbox" checked={enabled} onChange={e=>setEnabled(e.target.checked)}/><span>Enable demo<small>Creates a guest account that resets on a schedule.</small></span></label>
    {demo&&<p className="hint">Next reset · {formatDate(demo.nextReset)}</p>}
    <fieldset className="options" disabled={!enabled}><legend>Showcase libraries</legend>
      {state.libraries.map(l=><label key={l.id}><input name="libraries" type="checkbox" value={l.id} defaultChecked={state.userGrants.some(g=>g.id===demo?.user&&g.library===l.id)}/><span>{l.name}</span></label>)}
      {!state.libraries.length&&<p className="empty">No libraries yet.</p>}
    </fieldset>
    <fieldset className="plain" disabled={!enabled}><Duration label="Reset every" name="interval" seconds={demo?.interval||86400}/></fieldset>
    <Button primary icon="save" label="Save demo settings"/>
  </form>;
}
