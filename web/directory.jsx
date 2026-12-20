import React from 'react';
import {Badge,Button,RowMenu,formatDate,shortPath} from './actions.jsx';
import {libraryCount} from './access.jsx';

const lists={
  libraries:{title:'Libraries',name:'Library',add:'Add library',empty:'No libraries yet.',
    columns:[['Playable videos',(row)=>row.playable],['Files assigned',row=>row.assigned+' of '+row.discovered]],
    menu:[['','Overview','next'],['/folders','Folders & scan','folder'],['/metadata','Metadata','tag'],['/access','Access','access'],['/general','Settings','settings']]},
  users:{title:'Users',name:'User',add:'Add user',empty:'No users yet.',
    columns:[['Role',row=>row.admin?<Badge tone="accent">Administrator</Badge>:<Badge>Member</Badge>],
      ['Status',row=>row.active?<Badge tone="ok">Active</Badge>:<Badge tone="warn">Disabled</Badge>],
      ['Libraries',(row,state)=>libraryCount(state,state.userGrants,row.id)]],
    menu:[['','Manage account','settings']]},
  providers:{title:'API keys',name:'Name',add:'Add API key',empty:'No API keys yet. An API key lets a script read the library and optionally upload sprite sheets.',
    columns:[['Status',row=>row.active?<Badge tone="ok">Active</Badge>:<Badge tone="warn">Disabled</Badge>],
      ['Libraries',(row,state)=>libraryCount(state,state.grants,row.id)],
      ['Last used',row=>row.lastUsed?formatDate(row.lastUsed,false):'Never']],
    menu:[['','Manage API key','key']]}
};

export function Directory({page,state,selected}){
  const config=lists[page];
  const href=row=>'#'+page+'/'+row.id;
  return <div className="directory"><header className="heading"><h1>{config.title}</h1>
    {!state.readOnly&&<Button primary icon="add" label={config.add} href={'#'+page+'/new'}/>}</header>
    {state[page].length?<table><thead><tr><th scope="col">{config.name}</th>{config.columns.map(([name])=><th scope="col" key={name}>{name}</th>)}
      <th scope="col" className="row-actions"><span className="visually-hidden">Actions</span></th></tr></thead>
      <tbody>{state[page].map(row=>{
        const base='#'+page+'/'+row.id;
        return <tr key={row.id} className={row.id===selected?'selected':undefined} onClick={event=>{
          if(!event.target.closest('a, button, .row-menu'))location.hash=href(row);
        }}>
          <th scope="row"><a href={href(row)}>{row.name}</a>
            {page==='libraries'&&<small>{state.folders.filter(f=>f.library===row.id&&!f.removed).map(f=><span key={f.id} className="folder" title={f.path}>{shortPath(f.path,state.mediaRoot)}</span>)}
              {!state.folders.some(f=>f.library===row.id&&!f.removed)&&'No media folder'}</small>}</th>
          {config.columns.map(([name,value])=><td key={name} data-label={name}>{value(row,state)}</td>)}
          <td className="row-actions"><RowMenu label={'Actions · '+row.name} items={config.menu.map(([suffix,name,icon])=>[base+suffix,name,icon])}/></td>
        </tr>;
      })}</tbody></table>:<p className="empty">{config.empty}</p>}
  </div>;
}
