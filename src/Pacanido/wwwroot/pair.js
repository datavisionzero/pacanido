let token,code;
const status=document.querySelector('[role=status]');
async function post(endpoint,body,keepalive=false){
  const headers={'Content-Type':'application/json'};
  if(token) headers.Authorization='Bearer '+token;
  const r=await fetch('/api/'+endpoint,{method:'POST',headers,body:JSON.stringify(body),keepalive});
  if(!r.ok){
    // A proxy error page is not JSON.
    const problem=r.headers.get('Content-Type')?.includes('json')?await r.json().catch(()=>null):null;
    throw new Error(problem?.message??'Request failed ('+r.status+').');
  }
  return r.status===204?null:r.json();
}
// The sign-in here exists only to confirm one device. End it whenever confirmation does not
// complete, so a mistyped code or an abandoned page does not leave a session behind.
function signOut(keepalive=false){
  if(!token)return;
  const ending=post('logout',{},keepalive).catch(()=>{});
  token=undefined;
  return ending;
}
window.addEventListener('pagehide',()=>signOut(true));
document.querySelector('form').onsubmit=async event=>{
  event.preventDefault();
  const form=event.currentTarget, submit=form.querySelector('button');
  // A second submit would sign in again and leave the first session behind.
  if(submit.disabled)return;
  submit.disabled=true;
  const {username,password,code:entered}=Object.fromEntries(new FormData(form));
  try {
    token=(await post('login',{username,password,deviceName:'Device confirmation'})).token;
    code=entered;
    const info=await post('device/inspect',{userCode:code});
    document.querySelector('#description').textContent='Connect '+info.deviceName+' with code '+code+'?';
    form.reset();form.hidden=true;
    document.querySelector('section').hidden=false;
    status.textContent='';
  }catch(e){await signOut();status.textContent=e.message;}
  finally{submit.disabled=false;}
};
document.querySelector('#confirm').onclick=async event=>{
  // A second confirmation of the same code fails and would hide that the first one succeeded.
  const button=event.currentTarget;
  if(button.disabled)return;
  button.disabled=true;
  try{
    await post('device/confirm',{userCode:code});
    status.textContent='Device connected. You can close this page.';
  }catch(e){
    status.textContent=e.message+' Sign in again to retry.';
    document.querySelector('form').hidden=false;
  }finally{
    await signOut();
    document.querySelector('section').hidden=true;
    button.disabled=false;
  }
};
