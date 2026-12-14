import React,{useState} from 'react';
import {Badge,Button,ask} from './actions.jsx';

export const userSections={details:'Account',permissions:'Edit role',recovery:'Recover account'};

export function UserAccount({user,section,api,run}){
  const [recovery,setRecovery]=useState(null);
  const path='users/'+user.id;
  const role=user.admin?'Administrator':'Member';

  if(section==='permissions') return <form onSubmit={event=>{
    event.preventDefault();
    const administrator=new FormData(event.currentTarget).get('role')==='Administrator';
    run(()=>api(path,'PATCH',{administrator}),'Role saved.');
  }}>
    <label>Account role<select name="role" defaultValue={role} key={role}><option>Member</option><option>Administrator</option></select>
      <small>Administrators can manage libraries, users, providers and system settings.</small></label>
    <Button primary icon="save" label="Save role"/>
  </form>;

  if(section==='recovery') return recovery?<section className="group">
    <h3>One-time recovery code</h3><p className="key"><code>{recovery.code}</code></p>
    <p>Give this code to {user.name}. It expires at {new Date(recovery.expiresAt*1000).toLocaleTimeString(undefined,{timeStyle:'short'})}.</p>
    <Button primary icon="save" href="#users" label="Done"/>
  </section>:<form onSubmit={event=>{
    event.preventDefault();
    const form=event.currentTarget;
    const password=new FormData(form).get('password');
    run(async()=>{const result=await api(path+'/recovery','POST',{password});form.reset();setRecovery(result);},'');
  }}>
    <p className="hint">{user.name} can set a new passphrase on the recovery page with a one-time code.</p>
    <label>Your administrator password<input type="password" name="password" autoComplete="current-password" required/></label>
    <Button primary icon="key" label="Issue recovery code"/>
  </form>;

  return <>
    <dl className="facts">
      <div><dt>Role</dt><dd>{user.admin?<Badge tone="accent">Administrator</Badge>:<Badge>Member</Badge>}</dd></div>
      <div><dt>Status</dt><dd>{user.active?<Badge tone="ok">Active</Badge>:<Badge tone="warn">Disabled</Badge>}</dd></div>
    </dl>
    <section className="group"><h3>{user.active?'Deactivate account':'Activate account'}</h3>
      <p>{user.active?'Signs the user out everywhere and blocks new sign-ins.':'Allows the user to sign in again.'}</p>
      <Button icon="power" label={user.active?'Deactivate account':'Activate account'} onClick={()=>run(()=>api(path,'PATCH',{active:!user.active}),user.active?'Account deactivated.':'Account activated.')}/>
    </section>
    <section className="group danger-zone"><h3>Delete account</h3><p>Permanently removes the account with its history and personal data.</p>
      <Button danger icon="trash" label="Delete account…" onClick={async()=>{
        if(await ask({title:'Delete '+user.name+'?',body:'Permanently removes the account with its history and personal data.',confirm:'Delete account',danger:true}))
          run(async()=>{await api(path,'PATCH',{confirmDelete:true});location.hash='users';},'');
      }}/></section>
  </>;
}
