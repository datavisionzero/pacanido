// The player bundle stays small: React and the QR code load only when someone connects a phone.
import {api,signOutTasks} from '../src/Pacanido/wwwroot/player.js';

// Keep native controls until the first stream needs the enhanced player.
const video=document.querySelector('video');
video.addEventListener('loadstart',async()=>{
  try{
    await import('./player-controls.jsx');
    video.controls=false;
  }catch{
    // Playback still works with the browser's own controls if the chunk failed to load.
  }
},{once:true});

const profile=document.getElementById('profile');
const trigger=document.getElementById('profile-button');
const panel=document.getElementById('profile-panel');
const host=document.getElementById('phone-pairing');
const button=Object.assign(document.createElement('button'),{type:'button',className:'quiet',textContent:'Connect a phone'});
const status=document.createElement('p');
status.setAttribute('role','status');
host.append(button,status);

let unmount, opening=0;
function setOpen(open){
  opening++;
  trigger.setAttribute('aria-expanded',String(open));
  panel.hidden=!open;
  if(!open){
    // Unmounting revokes any visible code, including one still being issued.
    unmount?.();
    unmount=undefined;
    status.textContent='';
    host.replaceChildren(button,status);
  }
}
trigger.onclick=()=>setOpen(panel.hidden);
function dismissOutside(event){
  if(!panel.hidden&&!profile.contains(event.target))setOpen(false);
}
document.addEventListener('click',dismissOutside);
document.addEventListener('focusin',dismissOutside);
document.addEventListener('keydown',event=>{
  if(event.key==='Escape'&&!panel.hidden){
    setOpen(false);
    trigger.focus();
  }
});
button.onclick=async()=>{
  const current=opening;
  button.disabled=true;
  try{
    const {mount}=await import('./phone-pairing-mount.jsx');
    if(current!==opening)return;
    const container=document.createElement('div');
    host.replaceChildren(container);
    unmount=mount(container,api,signOutTasks);
  }catch{
    if(current!==opening)return;
    host.replaceChildren(button,status);
    status.textContent='Could not load phone pairing. Check the connection and try again.';
  }finally{
    button.disabled=false;
  }
};
