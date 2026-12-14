import React,{useEffect,useRef,useState} from 'react';
import {QRCodeSVG} from 'qrcode.react';

export const loopback=host=>['localhost','[::1]'].includes(host)||host.endsWith('.localhost')||host.startsWith('127.');

// The address the phone stores as its server. Playback links use PACANIDO_BASE_URL, so it wins
// whenever it is set; the server refuses to issue a code while it points at a loopback address.
export function pairingServer(baseUrl,page){
  if(baseUrl)return baseUrl.replace(/\/+$/,'');
  if(loopback(page.hostname))throw new Error('Open this page using the LAN address or hostname your phone can reach.');
  return page.origin;
}

// Revocations of the codes on screen. Signing out runs them first, since they need the session.
const visible=new Set();
export function revokeShown(){return Promise.all(Array.from(visible,end=>end()));}

export function PhonePairing({issue,revoke,autoStart=false}){
  const [code,setCode]=useState(null), [busy,setBusy]=useState(false), [message,setMessage]=useState('');
  const shown=useRef(false), alive=useRef(true), mounted=useRef(false), hideButton=useRef(null), showButton=useRef(null);
  // The code stays redeemable on the server until it expires, so hiding it revokes it.
  // keepalive lets the request outlive a page that is being closed.
  function end(keepalive=false){
    if(!shown.current)return Promise.resolve();
    shown.current=false;
    return revoke(keepalive).catch(()=>{});
  }
  function hide(text=''){
    setCode(null);
    setMessage(text);
    end();
  }
  useEffect(()=>{
    if(!code)return;
    const timer=setTimeout(()=>{
      shown.current=false;
      setCode(null);
      setMessage('Code expired. Create another to connect your phone.');
    },Math.max(0,code.deadline-Date.now()));
    return ()=>clearTimeout(timer);
  },[code]);
  useEffect(()=>{
    alive.current=true;
    const leave=()=>{if(shown.current){end(true);setCode(null);}};
    window.addEventListener('pagehide',leave);
    visible.add(end);
    if(autoStart)show();
    return ()=>{alive.current=false;window.removeEventListener('pagehide',leave);visible.delete(end);end();};
  },[]);
  // Keep keyboard focus on the control that replaced the one just used.
  useEffect(()=>{
    if(mounted.current)(code?hideButton:showButton).current?.focus({preventScroll:true});
    mounted.current=true;
  },[code]);
  async function show(){
    setBusy(true);
    setMessage('');
    try{
      const {deviceCode,expiresIn,baseUrl}=await issue();
      shown.current=true;
      // Closed while the code was being issued: nobody can see it, so it must not stay valid.
      if(!alive.current){end();return;}
      let server;
      try{server=pairingServer(baseUrl,location);}
      catch(error){hide(error.message);return;}
      setCode({payload:JSON.stringify({pacanido:'pair-v1',server,code:deviceCode}),deadline:Date.now()+expiresIn*1000});
    }catch(error){setMessage(error.message);}
    finally{setBusy(false);}
  }
  return <section aria-label="Connect a phone" className="phone-pairing">
    {code?<><figure className="qr">
      <QRCodeSVG value={code.payload} size={224} marginSize={4} title="One-time phone sign-in code"/>
      <figcaption>In Pacanido on your phone, choose Scan QR code. This signs the phone in to your account.</figcaption>
    </figure><button type="button" className="quiet" ref={hideButton} onClick={()=>hide()}>Hide code</button></>:
      <button type="button" className="quiet" ref={showButton} disabled={busy} onClick={show}>Connect a phone</button>}
    <p role="status">{message}</p>
  </section>;
}
