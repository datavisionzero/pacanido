let token,review,account;
const form=document.querySelector('form'),submit=form.querySelector('button');
const credentials=document.querySelector('#credentials'),switchAccount=document.querySelector('#switch');
const section=document.querySelector('section'),confirm=document.querySelector('#confirm');
const code=form.elements.code;
const scanned=new URLSearchParams(location.hash.slice(1)).get('code');
if(location.hash)history.replaceState(null,'',location.pathname);
if(/^[0-9]{6}$/.test(scanned))code.value=scanned;
const status=document.querySelector('[role=status]');
async function post(endpoint,body,keepalive=false){
  const headers={'Content-Type':'application/json'};
  if(token) headers.Authorization='Bearer '+token;
  if(account)headers['X-Pacanido-Request']='admin';
  const r=await fetch((account?'/admin/':'/api/')+endpoint,{method:'POST',headers,body:JSON.stringify(body),keepalive});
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
function identify(username){
  account=username;
  credentials.hidden=!!account;
  for(const field of credentials.querySelectorAll('input'))field.disabled=!!account;
  switchAccount.hidden=!account;
  const label=document.querySelector('#account');
  label.hidden=!account;
  label.textContent=account?'Signed in as '+account:'';
  section.hidden=true;
  form.hidden=false;
  if(!account||!code.value)(account?code:form.elements.username).focus();
}
function reset(){
  review=undefined;
  signOut(true);
  identify(account);
}
window.addEventListener('pagehide',reset);
document.querySelector('dialog').addEventListener('close',reset);
switchAccount.onclick=()=>identify(null);
document.querySelector('#back').onclick=reset;
form.onsubmit=async event=>{
  event.preventDefault();
  if(submit.disabled)return;
  submit.disabled=switchAccount.disabled=true;
  status.textContent='';
  const {username,password}=Object.fromEntries(new FormData(form));
  const userCode=code.value.replace(/[ -]/g,'');
  try {
    if(!account)token=(await post('login',{username,password,deviceName:'Device confirmation'})).token;
    const info=await post('device/inspect',{userCode});
    review={userCode,reviewId:info.reviewId};
    const digits=userCode.replace(/^([0-9]{3})([0-9]{3})$/,'$1 $2');
    document.querySelector('#description').textContent='Connect '+info.deviceName+' to '+info.username+' with code '+digits+'?';
    form.elements.password.value='';
    form.hidden=true;
    section.hidden=false;
    confirm.focus();
  }catch(e){
    await signOut();
    status.textContent=e.message;
    code.select();
  }finally{submit.disabled=switchAccount.disabled=false;}
};
confirm.onclick=async()=>{
  if(confirm.disabled||!review)return;
  confirm.disabled=true;
  document.querySelector('#back').disabled=true;
  try{
    await post('device/confirm',review);
    status.textContent='Device connected. You can close this page.';
    form.reset();
    section.hidden=true;
    review=undefined;
  }catch(e){
    status.textContent=e.message;
    reset();
  }finally{
    await signOut();
    confirm.disabled=false;
    document.querySelector('#back').disabled=false;
  }
};
// A scan can skip typing and sign-in, never the explicit approval.
async function start(){
  submit.disabled=true;
  let session;
  try{
    const response=await fetch('/admin/device/account');
    if(response.status===200)session=await response.json();
  }catch{/* Manual sign-in remains available. */}
  identify(session?.username);
  submit.disabled=false;
  if(account&&scanned&&code.value===scanned)form.requestSubmit();
}
start();
window.addEventListener('hashchange',()=>{if(location.hash.startsWith('#code='))location.reload();});
