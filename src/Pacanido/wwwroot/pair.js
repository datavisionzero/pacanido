let token,code;
const status=document.querySelector('[role=status]');
async function post(endpoint,body){
  const headers={'Content-Type':'application/json'};
  if(token) headers.Authorization='Bearer '+token;
  const r=await fetch('/api/'+endpoint,{method:'POST',headers,body:JSON.stringify(body)});
  if(!r.ok) throw new Error((await r.json()).message);
  return r.status===204?null:r.json();
}
document.querySelector('form').onsubmit=async event=>{
  event.preventDefault();
  const form=event.currentTarget;
  const {username,password,code:entered}=Object.fromEntries(new FormData(form));
  try {
    token=(await post('login',{username,password,deviceName:'Device confirmation'})).token;
    code=entered;
    const info=await post('device/inspect',{userCode:code});
    document.querySelector('#description').textContent='Connect '+info.deviceName+' with code '+code+'?';
    form.reset();form.hidden=true;
    document.querySelector('section').hidden=false;
    status.textContent='';
  }catch(e){status.textContent=e.message;}
};
document.querySelector('#confirm').onclick=async()=>{
  try{
    await post('device/confirm',{userCode:code});
    await post('logout',{});
    document.querySelector('section').hidden=true;
    status.textContent='Device connected. You can close this page.';
  }catch(e){status.textContent=e.message;}
};
