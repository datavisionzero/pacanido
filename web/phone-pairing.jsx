import React,{useEffect,useRef,useState} from 'react';
import {QRCodeSVG} from 'qrcode.react';

const loopback=host=>['localhost','[::1]'].includes(host)||host.endsWith('.localhost')||host.startsWith('127.');

// The address the phone stores as its server. Playback links use PACANIDO_BASE_URL, so it wins
// whenever it is set; the server refuses to issue a code while it points at a loopback address.
export function pairingServer(baseUrl,page){
  if(baseUrl)return baseUrl.replace(/\/+$/,'');
  if(loopback(page.hostname))throw new Error('Open this page using the LAN address or hostname your phone can reach.');
  return page.origin;
}

export function PhonePairing({issue,revoke,autoStart=false}){
  const [code,setCode]=useState(null), [busy,setBusy]=useState(false), [message,setMessage]=useState('');
  const shown=useRef(false), mounted=useRef(false), hideButton=useRef(null), showButton=useRef(null);
  // The code stays redeemable on the server until it expires, so hiding it revokes it.
  function hide(text=''){
    setCode(null);
    setMessage(text);
    if(shown.current){shown.current=false;revoke().catch(()=>{});}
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
    if(autoStart)show();
    return ()=>{if(shown.current)revoke().catch(()=>{});};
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
