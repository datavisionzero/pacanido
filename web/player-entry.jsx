import React from 'react';
import {createRoot} from 'react-dom/client';
import {api} from '../src/Pacanido/wwwroot/player.js';
import {PhonePairing} from './phone-pairing.jsx';

createRoot(document.getElementById('phone-pairing')).render(
  <PhonePairing issue={()=>api('/api/device/phone-code','POST')} revoke={()=>api('/api/device/phone-code','DELETE')}/>
);
