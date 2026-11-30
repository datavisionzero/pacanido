import React from 'react';
import {Action} from './actions.jsx';

const lists={
  libraries:{title:'Libraries',name:'Library',metric:'Playable videos',add:'Add library',actions:[['folders','folder','Media folders'],['access','access','Access'],['general','settings','General']]},
  providers:{title:'Providers',name:'Provider',metric:'Status',add:'Add provider',actions:[['keys','key','API keys'],['overview','settings','Provider settings']]},
  users:{title:'Users',name:'User',metric:'Role',add:'Add user',actions:[['permissions','role','Edit role'],['recovery','key','Recover account'],['details','more','More actions']]}
};

export function Directory({page,state,selected}){
  const config=lists[page];
  const users=page==='users', libraries=page==='libraries';
  return <div className="directory"><header className="heading"><h1>{config.title}</h1>
    <Action primary icon="add" label={config.add} href={'#'+page+'/new'}/></header>
    <table><thead><tr><th>{config.name}</th><th>{config.metric}</th>{users&&<th>Status</th>}<th className="row-actions">Actions</th></tr></thead>
      <tbody>{state[page].map(row=>{
        const path='#'+page+'/'+row.id+'/';
        return <tr key={row.id} className={row.id===selected?'selected':undefined}>
          <th scope="row">{users?row.name:<a href={path+(libraries?'inventory':'overview')}>{row.name}</a>}
            {libraries&&<small>{state.folders.filter(f=>f.library===row.id&&!f.removed).map(f=>f.path).join(' · ')||'No media folder'}</small>}</th>
          <td>{libraries?row.playable:users?(row.admin?'Administrator':'Member'):(row.active?'Active':'Disabled')}</td>
          {users&&<td>{row.active?'Active':'Disabled'}</td>}
          <td className="row-actions"><div>{config.actions.map(([section,icon,name])=><Action key={section} href={path+section} icon={icon} label={name+' · '+row.name}/>)}</div></td>
        </tr>;
      })}</tbody></table>
    {!state[page].length&&<p>No {page} yet.</p>}
  </div>;
}
