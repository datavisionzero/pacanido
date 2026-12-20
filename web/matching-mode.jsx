import React,{useState} from 'react';
import {ask} from './actions.jsx';

const modes={
  off:['Reference only','No file matching. You can still sync collections and browse their records.'],
  remote:['Remote lookup','Sends supported file hashes to the service. Every match is imported, and importing may also request artwork.'],
  index:['Local hash index','Sync the hash index first. Only a unique match sends a video ID to fetch metadata. File hashes stay here. Artwork is skipped.'],
  offline:['Offline copy','Sync Videos and versions first. Matching and import use local data only. Schedules become manual. Explicit sync, verification and live searches still contact the service.']
};

export function MatchingMode({label,available=Object.keys(modes),value,onChange,disable=false}){
  const [selected,setSelected]=useState('off');
  const mode=value??selected;
  const change=onChange?async e=>{
    const mode=e.target.value;
    if(mode==='remote'&&!await ask({title:'Use remote lookup?',body:'Supported file hashes from this library are sent to the service for matching.',confirm:'Use remote lookup'}))return;
    if(mode==='offline'&&!await ask({title:'Switch to offline matching?',body:'This pauses active syncs and sets all updates for this source and library to manual.',confirm:'Switch to offline'}))return;
    onChange(mode);
  }:e=>setSelected(e.target.value);
  return <label>{label}
    <select name="matchMode" value={mode} onChange={change}>
      {disable&&<option value="">Disabled</option>}
      {available.map(key=><option key={key} value={key}>{modes[key][0]}</option>)}
    </select>
    {mode&&<small>{modes[mode][1]}</small>}
  </label>;
}

/** The short name of a matching mode, such as "Remote lookup". */
export const modeName=mode=>modes[mode]?.[0]??mode;
