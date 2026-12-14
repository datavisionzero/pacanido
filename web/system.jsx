import {Badge,Button,Duration,Section,formatDate,onSubmit} from './actions.jsx';
import {QRCodeSVG} from 'qrcode.react';
import {PhonePairing,loopback} from './phone-pairing.jsx';
import React,{useState} from 'react';

export const systemSections={server:'Server',processing:'Processing',profiles:'Profiles',demo:'Demo mode'};
// Old addresses of system pages and where they lead now.
export const systemRedirects={errors:'processing'};

/** The Processing tab label with the number of failed jobs, if any. */
export function processingLabel(failed){
  return failed?<>Processing<span className="suggestion-count"><span aria-hidden="true">{failed}</span><span className="visually-hidden"> · {failed} failed {failed===1?'job':'jobs'}</span></span></>:'Processing';
}

const available=(ok,yes,no)=>ok?<Badge tone="ok">{yes}</Badge>:<Badge tone="warn">{no}</Badge>;

export function Processing({state,api,run}){
  return <>
    <Section title="Status">
      <dl className="facts">
        <div><dt>FFprobe</dt><dd>{available(state.setup.ffprobe,'Available','Missing')}</dd></div>
        <div><dt>FFmpeg</dt><dd>{available(state.setup.ffmpeg,'Available','Missing')}</dd></div>
        <div><dt>Data folder</dt><dd>{available(state.setup.dataWritable,'Writable','Not writable')}</dd></div>
        <div><dt>Media folder</dt><dd>{available(state.setup.mediaReadable,'Readable','Not readable')}</dd></div>
        {state.setup.uid!=null&&<div><dt>Runs as</dt><dd>UID {state.setup.uid}, GID {state.setup.gid}</dd></div>}
        <div><dt>Awaiting analysis</dt><dd>{state.pendingJobs} file {state.pendingJobs===1?'version':'versions'}</dd></div>
      </dl>
      {(!state.setup.dataWritable||!state.setup.mediaReadable)&&<p className="callout">Set <code>PUID</code> and <code>PGID</code> in the container configuration to a user and group that can {state.setup.dataWritable?'read the media folder':'write the data folder'}, then restart the container.</p>}
    </Section>
    <Section title="Settings" hint="Analysis and image generation run in the background.">
      <form onSubmit={onSubmit(data=>run(()=>api('processing','PUT',{paused:data.has('paused'),concurrency:Number(data.get('concurrency'))}),'Processing settings saved.'))}>
        <label><input type="checkbox" name="paused" defaultChecked={Boolean(state.worker.paused)}/><span>Pause intensive jobs<small>Analysis and image generation wait until resumed.</small></span></label>
        <label>Concurrent workers<input type="number" min="1" max="32" name="concurrency" defaultValue={state.worker.concurrency}/></label>
        <Button primary icon="save" label="Save processing settings"/>
      </form>
    </Section>
    <Section title="Failed jobs" hint={state.errors.length?'Fix the cause, such as a damaged file or a missing tool, then retry the job.':null}>
      {state.errors.length?<ul className="cards">{state.errors.map(e=><li key={e.id+e.step+e.reason}>
        <div className="card-main"><strong className="path">{e.rel}</strong><Badge tone="warn">{e.step}</Badge><small>{e.reason}</small></div>
        <Button icon="scan" label="Retry" onClick={()=>run(()=>api('files/'+e.id+'/retry?step='+e.step,'POST'),'Retry scheduled.')}/>
      </li>)}</ul>:<p className="empty">No failed jobs.</p>}
    </Section>
  </>;
}

export function Server({state,api}){
  // Without a configured base URL other devices reach the server at the address this page uses.
  const address=state.baseUrl||(loopback(location.hostname)?null:location.origin);
  return <>
    <Section title="Server">
      <dl className="facts">
        <div><dt>Server address</dt><dd>{state.baseUrl?<code>{state.baseUrl}</code>:<>Automatic <span className="hint">(address of each request)</span></>}</dd></div>
        <div><dt>Media root</dt><dd><code>{state.mediaRoot}</code></dd></div>
        <div><dt>Version</dt><dd>{state.version}</dd></div>
      </dl>
    </Section>
    <Section title="Connect devices" hint="Sign in a TV, an app or a phone without typing a password, or open this server on another device.">
      <div className="connect-ways">
        <div className="connect-way">
          <div><h3>TV or app</h3><p>The TV or app shows six digits. Enter them on the pairing page, or scan the QR code on the TV with your phone’s camera.</p></div>
          <a className="button quiet" href="/pair.html">Connect a TV or app</a>
        </div>
        <div className="connect-way">
          <div><h3>Phone</h3><p>Shows a one-time QR code. Scan it in Pacanido on your phone to sign the phone in to your account.</p></div>
          <PhonePairing issue={()=>api('device/phone-code','POST')} revoke={keepalive=>api('device/phone-code','DELETE',undefined,keepalive)}/>
        </div>
        <div className="connect-way">
          <div><h3>Another device</h3><p>{address?'Scan to open this server on another device.':'This page is open at a local-only address. Open it at the address other devices use, such as the server’s LAN IP, to show a QR code for that address.'}</p></div>
          {address&&<figure className="qr"><QRCodeSVG value={address} size={128} marginSize={4} title="Server address"/><figcaption><code>{address}</code></figcaption></figure>}
        </div>
      </div>
    </Section>
  </>;
}

export function Demo({state,api,run}){
  const demo=state.demoSettings;
  const [enabled,setEnabled]=useState(!!demo);
  return <form key={demo?.user||'off'} className="stack" onSubmit={onSubmit(data=>run(()=>api('demo','PUT',enabled?
    {enabled:true,libraries:data.getAll('libraries'),intervalSeconds:Number(data.get('interval'))}:{enabled:false,libraries:[]}),'Demo settings saved.'))}>
    <Section title="Guest account">
      <label><input type="checkbox" checked={enabled} onChange={e=>setEnabled(e.target.checked)}/><span>Enable demo<small>Creates a guest account that resets on a schedule.</small></span></label>
      {demo&&enabled&&<p className="hint">Next reset · {formatDate(demo.nextReset)}</p>}
    </Section>
    {enabled&&<>
      <Section title="Showcase libraries" hint="The guest account can browse and play these libraries.">
        <fieldset className="options"><legend className="visually-hidden">Showcase libraries</legend>
          {state.libraries.map(l=><label key={l.id}><input name="libraries" type="checkbox" value={l.id} defaultChecked={state.userGrants.some(g=>g.id===demo?.user&&g.library===l.id)}/><span>{l.name}</span></label>)}
          {!state.libraries.length&&<p className="empty">No libraries yet.</p>}
        </fieldset>
      </Section>
      <Section title="Reset" hint="Each reset signs guests out and clears their watch progress, lists and preferences.">
        <fieldset className="plain"><Duration label="Reset every" name="interval" seconds={demo?.interval||86400}/></fieldset>
      </Section>
    </>}
    <div className="actions"><Button primary icon="save" label="Save demo settings"/></div>
  </form>;
}
