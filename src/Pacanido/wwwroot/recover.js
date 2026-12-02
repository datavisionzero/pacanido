document.querySelector('form').onsubmit=async event=>{
  event.preventDefault();
  const form=event.target, status=document.querySelector('[role=status]');
  try{
    const response=await fetch('/api/recover',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(Object.fromEntries(new FormData(form)))});
    if(!response.ok) throw new Error((await response.json()).message);
    form.reset();form.hidden=true;status.textContent='Password updated. Sign in with your new passphrase.';
  }catch(error){status.textContent=error.message;}
};
