document.querySelector('form').onsubmit=async event=>{
  event.preventDefault();
  const form=event.target, status=document.querySelector('[role=status]');
  try{
    const response=await fetch('/api/recover',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(Object.fromEntries(new FormData(form)))});
    if(!response.ok){
      const problem=response.headers.get('Content-Type')?.includes('json')?await response.json().catch(()=>null):null;
      throw new Error(problem?.message??'Request failed ('+response.status+').');
    }
    form.reset();form.hidden=true;status.textContent='Password updated. Sign in with your new passphrase.';
  }catch(error){status.textContent=error.message;}
};
