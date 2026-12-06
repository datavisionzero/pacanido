import React from 'react';
import {createRoot} from 'react-dom/client';
import {PhonePairing} from './phone-pairing.jsx';

export function mount(host,api){
  createRoot(host).render(
    <PhonePairing autoStart issue={()=>api('/api/device/phone-code','POST')} revoke={()=>api('/api/device/phone-code','DELETE')}/>
  );
}
