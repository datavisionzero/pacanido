import React from 'react';
import {createRoot} from 'react-dom/client';
import {PhonePairing,revokeShown} from './phone-pairing.jsx';

export function mount(host,api,signOutTasks){
  signOutTasks.add(revokeShown);
  const root=createRoot(host);
  root.render(
    <PhonePairing autoStart issue={()=>api('/api/device/phone-code','POST')} revoke={keepalive=>api('/api/device/phone-code','DELETE',undefined,keepalive)}/>
  );
  return ()=>{root.unmount();signOutTasks.delete(revokeShown);};
}
