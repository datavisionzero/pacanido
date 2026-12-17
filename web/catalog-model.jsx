import {failure} from './actions.jsx';

/** Admin request with an optional revision for If-Match. Errors carry status, code and the affected field. */
export async function request(path,{method='GET',body,etag}={}){
  const binary=body instanceof Blob;
  const headers={'Content-Type':binary?(body.type||'application/octet-stream'):'application/json','X-Pacanido-Request':'admin'};
  if(etag!=null)headers['If-Match']='"'+etag+'"';
  const r=await fetch('/admin/'+path,{method,headers,body:binary?body:body===undefined?undefined:JSON.stringify(body)});
  if(!r.ok)throw await failure(r);
  const text=await r.text();
  return text?JSON.parse(text):null;
}

/** A message for the next page, shown once after navigating there (the console clears notices on navigation). */
let pendingFlash='';
export function flash(text){pendingFlash=text;}
export function takeFlash(){const text=pendingFlash;pendingFlash='';return text;}

export function catalogHash(lib,...parts){
  return '#catalog/'+lib+(parts.length?'/'+parts.map(part=>encodeURIComponent(part)).join('/'):'');
}
// The last list address per library and view, so that "back" returns to the same filters and page.
const lists=new Map();
export function rememberList(lib,view,hash){lists.set(lib+'/'+view,hash);}
export function listHash(lib,view=''){return lists.get(lib+'/'+view)||catalogHash(lib,...(view?[view]:[]));}
// Scroll positions of list addresses, restored when returning from a detail page.
const scrolls=new Map();
export function saveScroll(){scrolls.set(location.hash,window.scrollY);}
export function takeScroll(hash){const y=scrolls.get(hash);scrolls.delete(hash);return y;}
// Where the editor returns to: history.back() when it was opened from the read view, so the history stays clean.
let editOrigin=null;
export function openedFrom(hash){editOrigin=hash;}
export function leaveEditor(target){
  if(editOrigin===target){editOrigin=null;history.back();}
  else{editOrigin=null;location.replace(target);}
}

export const kinds={
  people:{plural:'People',singular:'person',icon:'person'},
  studios:{plural:'Studios',singular:'studio',icon:'video'},
  categories:{plural:'Categories',singular:'category',icon:'folder'},
  genres:{plural:'Genres',singular:'genre',icon:'tag'},
  tags:{plural:'Tags',singular:'tag',icon:'tag'},
  sources:{plural:'Sources',singular:'source',icon:'link'}
};
export const linkKinds=['studios','genres','tags','categories'];
export const roles=['Actor','Director'];

const range=(count,make)=>Array.from({length:count},(_,i)=>make(i+1));
const custom=integers=>[
  ...range(5,i=>({key:'customString'+i,type:'short',group:'profile',custom:true})),
  ...range(integers,i=>({key:'customInteger'+i,type:'integer',group:'profile',custom:true})),
  ...range(5,i=>({key:'customBoolean'+i,type:'boolean',group:'profile',custom:true}))];
const external=range(2,i=>({key:'externalId'+i,type:'external',group:'identifiers'}));
const socials=range(3,i=>({key:'customSocialUrl'+i,type:'url',group:'links'}));
const name={key:'name',type:'name',group:'basics',required:true};
const names={key:'alternativeNames',type:'aliases',group:'basics'};
const description={key:'description',type:'long',group:'basics'};
/** Every editable field of each kind, in display order. Types: name, text, short (255), long, date, url, external (36), integer, boolean, person, parent. */
export const schemas={
  videos:[{key:'title',type:'name',group:'basics',required:true},{key:'alternativeTitles',type:'aliases',group:'basics'},description,{key:'recordedOn',type:'date',group:'basics'},{key:'publishedOn',type:'date',group:'basics'},
    {key:'sourceUrl',type:'url',group:'source'},...external,...custom(5)],
  people:[name,names,{key:'handle',type:'text',group:'basics'},description,{key:'birthDate',type:'date',group:'basics'},
    {key:'genderId',type:'integer',group:'basics'},{key:'countryId',type:'integer',group:'basics'},{key:'orientationId',type:'integer',group:'basics'},
    {key:'websiteUrl',type:'url',group:'links'},...socials,...external,...custom(15)],
  studios:[name,names,{key:'handle',type:'text',group:'basics'},description,{key:'ownerPersonId',type:'person',group:'basics'},
    {key:'websiteUrl',type:'url',group:'links'},...socials,...external,...custom(5)],
  sources:[name,description,{key:'websiteUrl',type:'url',group:'links'}],
  genres:[name,description],
  tags:[name,description],
  categories:[name,{key:'parentId',type:'parent',group:'basics'},description,...external]
};
export const groups={basics:'Basics',source:'Source',links:'Links',profile:'Profile fields',identifiers:'Identifiers'};

const defaults={alternativeNames:'Alternative names',alternativeTitles:'Alternative titles',title:'Title',name:'Name',description:'Description',recordedOn:'Recorded on',publishedOn:'Published on',sourceId:'Source',sourceUrl:'Source page',
  handle:'Handle',birthDate:'Born',genderId:'Gender',countryId:'Country',orientationId:'Orientation',websiteUrl:'Website',ownerPersonId:'Owner',parentId:'Main category'};
const definition=profile=>profile?.definition||{};
export const codeTable=(profile,kind,key)=>definition(profile).codes?.[kind+'.'+key];
export const externalSource=(profile,kind,key)=>definition(profile).externalIds?.[kind+'.'+key];
/** A field is documented when the library's profile labels it or defines its codes. */
export const documented=(profile,kind,key)=>!!(definition(profile).labels?.[kind+'.'+key]||codeTable(profile,kind,key)||externalSource(profile,kind,key));
export function label(profile,kind,key){
  const own=definition(profile).labels?.[kind+'.'+key];
  if(own)return own;
  if(defaults[key])return defaults[key];
  const [,base,number]=/^(\w+?)(\d+)$/.exec(key)||[];
  if(base==='externalId'){const source=externalSource(profile,kind,key);return source?source+' ID':'External ID '+number;}
  return ({customString:'Text ',customInteger:'Number ',customBoolean:'Yes/no ',customSocialUrl:'Social link '}[base]||key)+(number||'');
}
export function roleLabel(profile,role){return definition(profile).labels?.['credits.'+role]||(role==='Actor'?'Cast':'Director');}
export function codeMeaning(profile,kind,key,value){
  const code=codeTable(profile,kind,key)?.[String(value)];
  return code?code.meaning+(code.deprecated?' (deprecated)':''):String(value);
}

/** Form state for a field value: strings for inputs, '' when unset, booleans as 'true'/'false'. */
export function toInput(value){return Array.isArray(value)?value.join(' · '): value==null?'':String(value);}
/** The stored value of a form input, or undefined to leave the field out (which clears it). */
export function fromInput(def,value){
  if(def.type==='aliases')return value;
  if(value==null||value==='')return undefined;
  if(def.type==='integer')return Number(value);
  if(def.type==='boolean')return value==='true';
  return def.type==='long'?value:value.trim()||undefined;
}

export function duration(ms){
  if(ms==null)return null;
  const seconds=Math.floor(Number(ms)/1000),minutes=Math.floor(seconds/60),hours=Math.floor(minutes/60);
  return (hours?hours+':'+String(minutes%60).padStart(2,'0'):minutes)+':'+String(seconds%60).padStart(2,'0');
}
export function size(bytes){
  if(bytes==null)return null;
  const units=['B','KB','MB','GB','TB'];let n=Number(bytes),i=0;
  while(n>=1024&&i<units.length-1){n/=1024;i++;}
  return n.toLocaleString(undefined,{maximumFractionDigits:i?1:0})+' '+units[i];
}
export function resolution(height){return height?height+'p':null;}
export function day(value){
  if(!value)return null;
  const [y,m,d]=value.split('-').map(Number);
  return new Date(y,m-1,d).toLocaleDateString(undefined,{dateStyle:'medium'});
}
export const fileName=path=>path.split('/').pop();
export const directory=path=>path.includes('/')?path.slice(0,path.lastIndexOf('/')):'';
export const count=value=>Number(value||0).toLocaleString();
export const plural=(n,one,many)=>count(n)+' '+(Number(n)===1?one:many);
