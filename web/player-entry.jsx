// The player bundle stays small: React and the QR code load only when someone connects a phone.
import {api} from '../src/Pacanido/wwwroot/player.js';

const host=document.getElementById('phone-pairing');
if(host){
  const button=Object.assign(document.createElement('button'),{type:'button',className:'quiet',textContent:'Connect a phone'});
  const status=Object.assign(document.createElement('p'),{role:'status'});
  status.setAttribute('role','status');
  button.onclick=async()=>{
    button.disabled=true;
    try{
      const {mount}=await import('./phone-pairing-mount.jsx');
      button.remove();status.remove();
      mount(host,api);
    }catch{
      button.disabled=false;
      status.textContent='Could not load phone pairing. Check the connection and try again.';
    }
  };
  host.append(button,status);
}
