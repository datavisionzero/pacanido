import React,{useState} from 'react';
import {Badge,Button,Section,ask} from './actions.jsx';
import {LibraryAccess} from './access.jsx';

/** Everything about one account in a single drawer view. */
export function UserAccount({user,state,api,run,saveGrant}){
  const [recovery,setRecovery]=useState(null);
  const path='users/'+user.id;
  const role=user.admin?'Administrator':'Member';
  return <>
    <p className="status-line">{user.admin?<Badge tone="accent">Administrator</Badge>:<Badge>Member</Badge>}
      {user.active?<Badge tone="ok">Active</Badge>:<Badge tone="warn">Disabled</Badge>}
      {state.account===user.id&&<span className="hint">Your account</span>}</p>

    <Section title="Role" level={3}>
      <form onSubmit={event=>{
        event.preventDefault();
        const administrator=new FormData(event.currentTarget).get('role')==='Administrator';
        run(()=>api(path,'PATCH',{administrator}),'Role saved.');
      }}>
        <label>Account role<select name="role" defaultValue={role} key={role}><option>Member</option><option>Administrator</option></select>
          <small>Administrators can manage libraries, users, API keys and system settings.</small></label>
        <Button primary icon="save" label="Save role"/>
      </form>
    </Section>

    <Section title="Library access" level={3} hint={'Read access lets '+user.name+' browse and play a library. Administrators need a grant as well.'}>
      <LibraryAccess kind="user" account={user.id} state={state} grants={state.userGrants}
        save={(library,level)=>saveGrant(library,'user',user.id,level)}/>
    </Section>

    <Section title="Recover account" level={3} hint={recovery?null:user.name+' can set a new passphrase on the recovery page with a one-time code.'}>
      {recovery?<>
        <p className="key"><code>{recovery.code}</code></p>
        <p>Give this one-time code to {user.name}. It expires at {new Date(recovery.expiresAt*1000).toLocaleTimeString(undefined,{timeStyle:'short'})}.</p>
        <Button type="button" icon="save" label="Done" onClick={()=>setRecovery(null)}/>
      </>:<form onSubmit={event=>{
        event.preventDefault();
        const form=event.currentTarget;
        const password=new FormData(form).get('password');
        run(async()=>{const result=await api(path+'/recovery','POST',{password});form.reset();setRecovery(result);},'');
      }}>
        <label>Your administrator password<input type="password" name="password" autoComplete="current-password" required/></label>
        <Button primary icon="key" label="Issue recovery code"/>
      </form>}
    </Section>

    <Section title={user.active?'Deactivate account':'Activate account'} level={3}
      hint={user.active?'Signs the user out everywhere and blocks new sign-ins.':'Allows the user to sign in again.'}>
      <Button icon="power" label={user.active?'Deactivate account':'Activate account'} onClick={()=>run(()=>api(path,'PATCH',{active:!user.active}),user.active?'Account deactivated.':'Account activated.')}/>
    </Section>

    <Section danger title="Delete account" level={3} hint="Permanently removes the account with its history and personal data.">
      <Button danger icon="trash" label="Delete account…" onClick={async()=>{
        if(await ask({title:'Delete '+user.name+'?',body:'Permanently removes the account with its history and personal data.',confirm:'Delete account',danger:true}))
          run(async()=>{await api(path,'PATCH',{confirmDelete:true});location.hash='users';},'');
      }}/>
    </Section>
  </>;
}
