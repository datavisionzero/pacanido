import React,{useState} from 'react';
import {Action} from './actions.jsx';

export function UserAccount({user,section,api,run}){
  const [recovery,setRecovery]=useState(null);
  const path='users/'+user.id;
  const account='#users';
  const role=user.admin?'Administrator':'Member';

  if(section==='permissions') return <>
    <h2>Edit role</h2>
    <form onSubmit={event=>{
      event.preventDefault();
      const administrator=new FormData(event.currentTarget).get('role')==='Administrator';
      const origin=location.hash;
      run(async()=>{
        await api(path,'PATCH',{administrator});
        if(location.hash===origin)location.hash=account;
      },'');
    }}>
      <label>Account role<select name="role" defaultValue={role}><option>Member</option><option>Administrator</option></select></label>
      <div className="actions"><Action primary icon="save" label="Save role"/><Action icon="close" href={account} label="Cancel"/></div>
    </form>
  </>;

  if(section==='recovery') return <>
    <h2>Recover account</h2>
    {recovery?<section>
      <h2>One-time recovery code</h2><p className="key"><code>{recovery.code}</code></p>
      <p>Expires at {new Date(recovery.expiresAt*1000).toLocaleTimeString('en')}.</p>
      <Action primary icon="save" href={account} label="Done"/>
    </section>:<form onSubmit={event=>{
      event.preventDefault();
      const form=event.currentTarget;
      const password=new FormData(form).get('password');
      run(async()=>{
        const result=await api(path+'/recovery','POST',{password});
        form.reset();
        setRecovery(result);
      },'');
    }}>
      <label>Your administrator password<input type="password" name="password" autoComplete="current-password" required/></label>
      <div className="actions"><Action primary icon="key" label="Issue recovery code"/><Action icon="close" href={account} label="Cancel"/></div>
    </form>}
  </>;

  return <><h2>Account actions</h2><p>{role} · {user.active?'Active':'Disabled'}</p><div className="actions">
      <Action icon="power" label={user.active?'Deactivate account':'Activate account'} onClick={()=>run(()=>api(path,'PATCH',{active:!user.active}))}/>
      <Action danger icon="trash" label="Delete account" onClick={()=>{
        if(confirm('Permanently delete '+user.name+' and their personal data?')){
          run(async()=>{await api(path,'PATCH',{confirmDelete:true});location.hash='users';},'');
        }
      }}/>
    <Action icon="close" href={account} label="Close"/></div>
  </>;
}
