import React,{useEffect,useState} from 'react';
import {QRCodeSVG} from 'qrcode.react';

export function PhonePairing({issue}){
  const [code,setCode]=useState(null), [busy,setBusy]=useState(false), [message,setMessage]=useState('');
  useEffect(()=>{
    if(!code)return;
    const timer=setTimeout(()=>{
      setCode(null);
      setMessage('Code expired. Create another to connect your phone.');
    },Math.max(0,code.deadline-Date.now()));
    return ()=>clearTimeout(timer);
  },[code]);
  async function show(){
    setBusy(true);
    setMessage('');
    try{
      const {deviceCode,expiresIn,baseUrl}=await issue();
      const loopback=host=>['localhost','[::1]'].includes(host)||host.endsWith('.localhost')||host.startsWith('127.');
      const server=loopback(location.hostname)&&baseUrl?new URL(baseUrl):new URL(location.origin);
      if(loopback(server.hostname))throw new Error('Open this page using the LAN address or hostname your phone can reach.');
      setCode({payload:JSON.stringify({pacanido:'pair-v1',server:server.origin,code:deviceCode}),deadline:Date.now()+expiresIn*1000});
    }catch(error){setMessage(error.message);}
    finally{setBusy(false);}
  }
  return <section aria-label="Connect a phone">
    {code?<><figure className="qr">
      <QRCodeSVG value={code.payload} size={224} marginSize={4} title="One-time phone sign-in code"/>
      <figcaption>In Pacanido on your phone, choose Scan QR code. This signs the phone in to your account.</figcaption>
    </figure><button type="button" className="quiet" onClick={()=>setCode(null)}>Hide code</button></>:
      <button type="button" className="quiet" disabled={busy} onClick={show}>Connect a phone</button>}
    {message&&<p role="status">{message}</p>}
  </section>;
}
