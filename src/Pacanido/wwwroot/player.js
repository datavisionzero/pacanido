import {createCards} from './player-cards.js';
import {createDetails} from './player-details.js';
import {createDirectories} from './player-directories.js';
import {createFolders} from './player-folders.js';
import {createSaved} from './player-saved.js';

const el = id => document.getElementById(id);
const status = document.querySelector('[role=status]');
const video = document.querySelector('video');
let token, playback, intervalStart, lastPosition=0, username, serverId, selectionKey, activeFile, preferences, recoveredAt=0;
// The server's duration of the active file, which bounds the positions it accepts.
let activeDurationMs=Infinity;
// The audio and subtitle choice in effect as JSON, so that only changes by the viewer are saved;
// null while a source loads and the browser applies its own default tracks.
let trackState=null, audioChoice=null;
// Work that needs the session and runs before signing out, such as revoking a phone pairing code.
export const signOutTasks=new Set();
// A stream ticket lasts this long after the last playback request or progress report.
const ticketLifetime=1800;
const pending=[];
let sending;
function flush(){
  if(sending) return sending;
  sending=(async()=>{
    while(pending.length){
      const item=pending[0], sentAt=Date.now();
      try {
        await api('/api/media/playback/'+item.session+'/progress','PUT',item.report);
        if(playback?.sessionId===item.session) playback.expiresAt=Math.max(playback.expiresAt,Math.floor(sentAt/1000)+ticketLifetime);
      } catch (error) {
        // A rejected report fails again on every retry; keep only those that may still succeed,
        // so that one bad report does not hold back later reports, leaving the video or signing out.
        if(!(error.status>=400 && error.status<500) || [401,408,429].includes(error.status)) throw error;
      }
      if(pending[0]===item) pending.shift();
    }
  })().finally(()=>{sending=null;});
  return sending;
}
window.addEventListener('online',()=>flush().catch(error=>{status.textContent=error.message;}));
const authorization = () => token ? {Authorization:'Bearer '+token} : {};
export async function api(path, method = 'GET', body, keepalive = false) {
  const response = await fetch(path, {method, headers: {'Content-Type':'application/json', ...authorization()}, body:JSON.stringify(body), keepalive});
  if (!response.ok) {
    // A proxy error page is not JSON; keep the status so that the message stays meaningful.
    const problem = response.headers.get('Content-Type')?.includes('json')
      ? await response.json().catch(() => ({})) : {};
    problem.message ??= 'Request failed (' + response.status + ').';
    // The server ended this session (sign-out elsewhere, password change, demo reset or expiry).
    if (response.status === 401 && problem.code === 'invalid_session' && token) {
      const catalogOpen = el('login').hidden;
      forget();
      token = undefined;
      // Return to the sign-in form; while a saved session is being resumed it is still shown.
      if (catalogOpen) location.reload();
    }
    throw Object.assign(new Error(problem.message), {status: response.status, code: problem.code});
  }
  return response.status === 204 ? null : response.json();
}
// The session is kept in this browser so that reloading the page, a discarded mobile tab or
// a new player version does not require signing in again. Signing out removes it.
const sessionKey = 'pacanido.session';
function remember() { try { localStorage.setItem(sessionKey, JSON.stringify({token, username, serverId})); } catch { /* storage unavailable */ } }
function stored(key) { try { return localStorage.getItem(key); } catch { return null; } }
function forget() { try { localStorage.removeItem(sessionKey); } catch { /* storage unavailable */ } }
async function resume() {
  let saved;
  try { saved = JSON.parse(localStorage.getItem(sessionKey)); } catch { return; }
  if (!saved?.token) return;
  const discovery = await api('/api/discovery');
  if (discovery.serverId !== saved.serverId) { forget(); return; }
  ({token, username, serverId} = saved);
  try { await openCatalog(); }
  catch (error) {
    token = undefined;
    if (error.code !== 'invalid_session') throw error;
  }
}
function action(fn) {
  return async event => {
    event.preventDefault();
    status.textContent = '';
    try { await fn(event); } catch (error) { status.textContent = error.message; }
  };
}
function prefix() { return '/api/media/libraries/'+el('libraries').value; }
function versionOption(file, index) {
  const tracks = file.analysis?.streams ?? [];
  const picture = tracks.find(track => track.type === 'video');
  const languages = new Set(tracks.filter(track => track.type === 'audio').map(track => track.language).filter(lang => lang && lang !== 'und'));
  const name = file.versionLabel?.trim();
  const guid = /^\{?[0-9a-f]{8}(?:-?[0-9a-f]{4}){3}-?[0-9a-f]{12}\}?$/i;
  const seconds = Math.round(file.durationMs / 1000);
  const label = [
    name && name !== file.id && !guid.test(name) ? name : 'Version ' + (index + 1),
    picture?.width && picture.height && picture.width + '×' + picture.height,
    picture?.codec?.toUpperCase(),
    seconds && Math.floor(seconds / 60) + ':' + String(seconds % 60).padStart(2, '0'),
    [...languages].join(', ')
  ].filter(Boolean).join(' · ');
  const option = new Option(label, file.id);
  if (file.durationMs > 0) option.dataset.durationMs = file.durationMs;
  return option;
}

async function versions(id,resumeFile) {
  const files=await api(prefix()+'/videos/'+id+'/versions');
  const available=files.filter(file=>file.availability==='available');
  const select=el('versions');
  select.replaceChildren(...available.map(versionOption));
  document.querySelector('.version-bar').hidden=available.length<2;
  video.closest('media-controller').hidden=!available.length;
  el('version-status').hidden=available.length>0;
  el('play').disabled=!available.length;
  if(!available.length)return;
  selectionKey=JSON.stringify(['pacanido.version',serverId,username,id]);
  const saved=resumeFile || stored(selectionKey);
  const mime={vp9:'video/webm; codecs="vp9"',vp8:'video/webm; codecs="vp8"',h264:'video/mp4; codecs="avc1.42E01E"'};
  const preferred=available.find(file=>file.id===saved) || available.find(file=>{
    const codec=file.analysis?.streams?.find(stream=>stream.type==='video')?.codec;
    return mime[codec]&&video.canPlayType(mime[codec]);
  });
  select.value=(preferred||available[0]).id;
}
async function signIn(credentials, discovery) {
  serverId=discovery.serverId;
  username=credentials.username.toLowerCase();
  token=(await api('/api/login','POST',credentials)).token;
  remember();
  await openCatalog();
}
async function openCatalog() {
  preferences=await api('/api/media/preferences');
  setLibrary((await api('/api/media/libraries?limit=1'))[0]);
  setResumeExpanded(stored(resumeKey())!=='collapsed');
  await changeLibrary();
  el('login').reset();
  el('login').hidden=true;
  el('demo-login').hidden=true;
  el('library').hidden=false;
  document.querySelector('[data-open-drawer]').hidden=true;
  el('profile-name').textContent=username;
  el('player-nav').hidden=false;
  document.querySelector('dialog.editor').close();
  (el('sections').hidden ? el('profile-button') : document.querySelector('[data-page="'+page+'"]')).focus({preventScroll:true});
}
async function enterPlayer(credentials) {
  const demoButton=el('demo-login'), submit=el('login').querySelector('button');
  if(submit.disabled)return;
  submit.disabled=demoButton.disabled=true;
  try {
    const discovery=await api('/api/discovery');
    if(!credentials&&!discovery.demo)throw new Error('Demo access is unavailable.');
    const {username,password}=credentials||discovery.demo;
    await signIn({username,password},discovery);
    if(!credentials)status.textContent='Demo visitors share activity until '+new Date(discovery.demo.nextReset*1000).toLocaleString()+'.';
  } finally {
    submit.disabled=demoButton.disabled=false;
  }
}
el('login').onsubmit=action(event=>enterPlayer(Object.fromEntries(new FormData(event.target))));
el('demo-login').onclick=action(()=>enterPlayer());

async function save() {
  if(!playback || !Number.isFinite(video.currentTime)) return;
  // The server rejects positions past the end, which `ended` can report by a few milliseconds.
  // The browser's duration can also exceed the one the server measured for the file.
  const limit=Math.min(Number.isFinite(video.duration)?Math.floor(video.duration*1000):Infinity,activeDurationMs);
  const position=Math.min(Math.round(video.currentTime*1000),limit);
  const end=Math.min(video.seeking?lastPosition:position,limit);
  const intervals=intervalStart!=null && end>intervalStart?[{startMs:intervalStart,endMs:end}]:[];
  intervalStart=video.paused || video.seeking || video.readyState<3?null:position;
  const reportId=Array.from(crypto.getRandomValues(new Uint32Array(4)),n=>n.toString(16).padStart(8,'0')).join('');
  pending.push({session:playback.sessionId,report:{positionMs:position,reportId,actionAt:new Date().toISOString(),intervals}});
  await flush();
}
// Autoplay may be refused until the viewer interacts with the page; the controls start playback then.
const play=()=>video.play().catch(error=>{if(!['NotAllowedError','AbortError'].includes(error.name))throw error;});
// The player is served by this server, so a same-origin path keeps subtitle tracks working without
// CORS when PACANIDO_BASE_URL names another origin.
function subtitleSource(url){
  const source=new URL(url,location.href);
  source.searchParams.set('webvtt','true');
  return source.pathname+source.search;
}
function selectAudio(id){
  const audio=Array.from(video.audioTracks||[]), chosen=audio.find(t=>t.id===id);
  if(chosen) for(const t of audio)t.enabled=t===chosen;
}
function tracksNow(){
  const showing=Array.from(video.querySelectorAll('track')).find(t=>t.track.mode==='showing');
  return JSON.stringify({audio:Array.from(video.audioTracks||[]).find(t=>t.enabled)?.id??audioChoice??null,subtitle:showing?.dataset.id??'off'});
}
function saveChoice(){
  if(!playback || trackState===null) return;
  const state=tracksNow();
  if(state===trackState) return;
  trackState=state;
  api(activeFile+'/tracks','PUT',JSON.parse(state)).catch(e=>status.textContent=e.message);
}
video.textTracks.onchange=saveChoice;
if(video.audioTracks) video.audioTracks.onchange=saveChoice;
async function startPlayback() {
  const selectedFile=prefix()+'/files/'+el('versions').value;
  const selectedDurationMs=Number(el('versions').selectedOptions[0]?.dataset.durationMs)||Infinity;
  if(selectedFile===activeFile && video.hasAttribute('src') && !video.error){
    // A pending metadata handler will seek to the saved position and start playback.
    if(playback && video.paused)await play();
    return;
  }
  video.pause();
  await save().catch(()=>{});
  const current = await api(selectedFile+'/play','POST');
  try { localStorage.setItem(selectionKey,el('versions').value); } catch { /* storage unavailable */ }
  const choice=await api(selectedFile+'/tracks');
  const selected=choice.subtitle==='off'?null:current.subtitles.find(t=>t.id===choice.subtitle)||
    current.subtitles.find(t=>t.language && t.language===preferences.subtitleLanguage && (preferences.subtitleMode==='preferred'||preferences.subtitleMode==='forced'&&t.forced));
  trackState=null;
  audioChoice=choice.audio;
  recoveredAt=0;
  video.replaceChildren();
  for(const subtitle of current.subtitles.filter(track=>track.url)){
    const track=document.createElement('track');
    track.kind='subtitles';
    track.dataset.id=subtitle.id;
    track.default=subtitle.id===selected?.id;
    track.srclang=subtitle.language||'und';
    track.label=(subtitle.language||'Unknown language')+(subtitle.forced?' (forced)':'');
    track.src=subtitleSource(subtitle.url);
    video.append(track);
  }
  playback=null;
  activeFile=selectedFile;
  activeDurationMs=selectedDurationMs;
  video.src = current.url;
  video.hidden = false;
  video.onloadedmetadata = action(async () => {
    const audio=Array.from(video.audioTracks||[]);
    const chosen=audio.find(t=>t.id===choice.audio)||audio.find(t=>t.language===preferences.audioLanguage && t.enabled)||
      audio.find(t=>t.language===preferences.audioLanguage)||audio.find(t=>t.enabled)||audio[0];
    selectAudio(chosen?.id);
    // A position saved at or within a second of the end, in the units save() reports, means the
    // video was watched to the end; start it again from the beginning.
    const endMs=Math.min(Number.isFinite(video.duration)?Math.floor(video.duration*1000):Infinity,activeDurationMs);
    video.currentTime = current.positionMs >= endMs-1000 ? 0 : current.positionMs/1000;
    playback = current;
    trackState=JSON.stringify({audio:chosen?.id??choice.audio??null,subtitle:selected?.url?selected.id:'off'});
    await play();
  });
}
el('play').onclick=action(()=>withPlayerLock(startPlayback));
// Replace the stream ticket of the current session, keeping the position and the chosen tracks.
async function renew(position,resume){
  const session=playback, known=trackState;
  const renewed=await api('/api/media/playback/'+session.sessionId+'/renew','POST');
  if(playback!==session) return;
  playback=renewed;
  trackState=null;
  video.onloadedmetadata=action(async()=>{
    if(known) selectAudio(JSON.parse(known).audio);
    trackState=known;
    video.currentTime=position;
    if(resume) await play();
  });
  for(const track of video.querySelectorAll('track')){
    const url=renewed.subtitles.find(t=>t.id===track.dataset.id)?.url;
    if(url)track.src=subtitleSource(url);
  }
  video.src=renewed.url;
}
video.onplay=action(async()=>{
  if(!playback || Date.now()<playback.expiresAt*1000) return;
  await renew(video.currentTime,true);
});
video.onplaying=()=>{intervalStart=Math.round(video.currentTime*1000);};
video.ontimeupdate=()=>{if(!video.seeking) lastPosition=Math.round(video.currentTime*1000);};
video.onseeking=action(save);
video.onpause=action(save);
video.onwaiting=action(save);
video.onended=action(save);
setInterval(()=>{if(playback && !video.paused) save().catch(error=>{status.textContent=error.message;});},15000);
video.onerror = action(async () => {
  // A stream ticket that expired, for example during a long pause, fails the next request for the
  // video. Renew it once; another error soon after is a problem with the file itself.
  if(playback && Date.now()-recoveredAt>60000){
    recoveredAt=Date.now();
    try { await renew(video.currentTime||lastPosition/1000,!video.paused); return; }
    catch { /* Report the playback error below. */ }
  }
  status.textContent = el('versions').length > 1
    ? 'Unable to play this version. Try another available version.'
    : 'Unable to play this video.';
});
el('logout').onclick = action(async () => {
  // A progress report that cannot be sent must not keep anyone signed in.
  await save().catch(()=>{});
  await Promise.allSettled(Array.from(signOutTasks,task=>task()));
  await api('/api/logout','POST');
  forget();
  location.reload();
});
resume().catch(error=>{status.textContent=error.message;}).then(()=>{
  // The sign-in form opens only once no saved session could be resumed.
  if(!el('login').hidden)document.querySelector('[data-open-drawer]').click();
  return api('/api/discovery');
}).then(({demo})=>{
  if(!demo || el('login').hidden)return;
  el('demo-login').hidden=false;
  if(location.hash==='#demo'){
    history.replaceState(null,'',location.pathname+location.search);
    el('demo-login').click();
  }
}).catch(error=>{status.textContent=error.message;});

const filters=el('filters'), grid=el('grid');
const batchSize=24;
let listGeneration=0, libraryGeneration=0, offset=0, searchTimer;
const rating=filters.elements.rating;
for(let stars=5;stars>=0;stars--)rating.add(new Option(String(stars)+' ★',stars));

async function withPlayerLock(work){
  if(el('library').inert)return;
  el('library').inert=true;
  el('sections').inert=el('libraries').inert=true;
  try{await work();}finally{
    el('library').inert=false;
    el('sections').inert=el('libraries').inert=false;
  }
}
let page='browse', selectedVideoPath, selectedVideoId, returnTo, recordsReady, fromShelf;
// Whether the selected library takes its metadata from a share. Without one it opens in the folder view,
// until the viewer chooses Discover or Folders. That choice is kept in this browser for each library.
let libraryShared=true;
const startViews=['browse','folders'];
function viewKey(){return JSON.stringify(['pacanido.view',serverId,username,el('libraries').value]);}
let progress=new Map();
const report=message=>{status.textContent=message;};
const shared={api,prefix,navigate,image,report};
const cards=createCards({...shared,stored,quick,play:playVideo,progress:id=>progress.get(id)});
const saved=createSaved({...shared,host:el('saved'),openVideo:playVideo,tile:cards.tile});
const directories=createDirectories({...shared,host:el('directories')});
const folders=createFolders({...shared,host:el('folders'),tile:cards.tile});
const detailsView=createDetails({...shared,video,playlists:saved.add,records:()=>recordsReady});
detailsView.settings(el('playback-settings'));
el('open-settings').onclick=()=>{
  el('profile-button').click();
  el('profile-button').focus();
  el('player-settings').showModal();
};

function display(section) {
  const watch=section==='watch';
  el('watch').hidden=!watch;
  el('browse').hidden=section!=='browse';
  el('saved').hidden=section!=='saved';
  el('directories').hidden=!['studios','people'].includes(section);
  el('folders').hidden=section!=='folders';
  el('sections').hidden=watch || !el('libraries').value;
  document.querySelectorAll('[data-page]').forEach(button=>{
    button.setAttribute('aria-pressed',String(button.dataset.page===section));
  });
}

// Load the current view again, with as many videos as were shown.
function reload(shown=offset) {
  return page==='saved'?saved.open():page==='folders'?folders.open():list(false,shown);
}

// The target is the shelf of My library or the folder to open.
async function switchPage(section, target) {
  clearTimeout(searchTimer);
  const previous=page;
  page=section;
  display(section);
  if(section!=='browse'){
    ++listGeneration;
    clearGrid();
  }
  if(previous==='studios'||previous==='people')directories.clear();
  if(section==='saved')await saved.open(target);
  else if(section==='browse')await list();
  else if(section==='folders')await folders.open(target);
  else await directories.open(section);
}
for(const button of document.querySelectorAll('[data-page]')){
  button.onclick=action(()=>{
    if(button.dataset.page==='browse')clearFilters();
    if(startViews.includes(button.dataset.page)){
      try { localStorage.setItem(viewKey(),button.dataset.page); } catch { /* storage unavailable */ }
    }
    window.scrollTo(0,0);
    // Choosing Folders again returns to the top level.
    return switchPage(button.dataset.page,button.dataset.page==='folders'&&page==='folders'?'':undefined);
  });
}
const resumeItems=el('resume-items'), resumeToggle=el('resume-toggle');
function resumeKey(){return JSON.stringify(['pacanido.continueWatching',serverId,username]);}
function setResumeExpanded(expanded){
  resumeToggle.setAttribute('aria-expanded',String(expanded));
  resumeItems.hidden=!expanded;
  if(expanded)fitResumeItems();
  else el('see-all').hidden=true;
}
resumeToggle.onclick=()=>{
  setResumeExpanded(resumeItems.hidden);
  try { localStorage.setItem(resumeKey(),resumeItems.hidden?'collapsed':'expanded'); } catch { /* storage unavailable */ }
};
function fitResumeItems(){
  if(!resumeItems.clientWidth)return;
  // The auto-fill grid includes empty columns. Only load previews for the first row.
  const columns=getComputedStyle(resumeItems).gridTemplateColumns.split(' ').length;
  el('see-all').hidden=progress.size<=columns;
  while(resumeItems.childElementCount>columns)resumeItems.lastElementChild.remove();
  const shown=resumeItems.childElementCount;
  if(shown>=Math.min(columns,progress.size))return;
  for(const row of Array.from(progress.values()).slice(shown,columns)){
    resumeItems.append(cards.tile({...row,id:row.videoId,coverImageId:row.previewImageId},{resume:row}));
  }
}
// The heading shares the grid's width and stays the same height when cards are added.
new ResizeObserver(fitResumeItems).observe(document.querySelector('.shelf-heading'));
el('see-all').onclick=action(()=>switchPage('saved','continue'));
el('return-section').onclick=action(()=>{
  const section=returnTo;
  clearFilters();
  return switchPage(section);
});

// Resolve the selected record after its options have arrived, even when a directory
// or a video was opened before the catalog finished loading.
async function navigate(filter, name) {
  try {
    await withPlayerLock(async()=>{
      await recordsReady;
      const [key,id]=Object.entries(filter)[0];
      const select=filters.elements.namedItem(key);
      if(!select)throw new Error('This filter is no longer available.');
      if(!el('watch').hidden){
        await leaveVideo();
        await refreshProgress();
      }
      clearFilters();
      if(name && !Array.from(select.options).some(option=>option.value===id))select.add(new Option(name,id));
      select.value=id;
      returnTo=page;
      el('scope').hidden=false;
      el('scope').querySelector('strong').textContent=name || select.selectedOptions[0]?.textContent;
      el('return-section').textContent='← '+document.querySelector('[data-page="'+page+'"]').textContent;
      await switchPage('browse');
    });
    if(page==='browse')filters.elements.search.focus({preventScroll:true});
    window.scrollTo(0,0);
  } catch(error) {report(error.message);}
}

async function leaveVideo(){
  await save().catch(()=>{});
  playback=null;
  video.pause();
  video.onloadedmetadata=null;
  video.removeAttribute('src');
  video.load();
  intervalStart=null;
  detailsView.clear();
  display(page);
}
el('back').onclick=action(async()=>{
  const shown=offset;
  await withPlayerLock(async()=>{
    await leaveVideo();
    await refreshProgress().catch(error=>report(error.message));
    await reload(shown);
  });
  const host=el(page);
  const source=page!=='browse'?host:fromShelf?resumeItems:grid;
  const selected=Array.from(source.querySelectorAll('button[data-video-id]')).find(button=>button.dataset.videoId===selectedVideoId&&!button.disabled);
  (selected || (page==='browse'?filters.elements.search:host.querySelector('button:enabled:not([hidden]),input')))?.focus();
});

async function refreshProgress(){
  const base=prefix();
  const generation=libraryGeneration;
  const rows=el('libraries').value?await api(base+'/continue-watching?limit=500'):[];
  if(generation!==libraryGeneration)return;
  progress=new Map();
  for(const row of rows)if(!progress.has(row.videoId))progress.set(row.videoId,row);
  resumeItems.replaceChildren();
  el('resume-shelf').hidden=!progress.size || !!returnTo || !!catalogQuery().size;
  fitResumeItems();
}
async function playVideo(row){
  try{
    report('');
    await withPlayerLock(()=>openVideo(row));
  }catch(error){report(error.message);}
  finally{
    if(!el('watch').hidden){
      window.scrollTo(0,0);
      (el('play').disabled?el('back'):video).focus({preventScroll:true});
    }
  }
}

async function openVideo(row){
  selectedVideoId=row.id;
  fromShelf=!!row.mediaFileId;
  selectedVideoPath=prefix()+'/videos/'+row.id;
  const [details,feedback]=await Promise.all([
    api(selectedVideoPath),api(selectedVideoPath+'/feedback'),versions(row.id,row.mediaFileId || progress.get(row.id)?.mediaFileId)
  ]);
  el('favorite').setAttribute('aria-pressed',String(feedback.favorite));
  el('description').textContent=details.description||'';
  el('watch-title').textContent=row.title;
  clearTimeout(searchTimer);
  detailsView.show(row,details,feedback);
  display('watch');
  if(!el('play').disabled)await startPlayback();
}

el('favorite').onclick=action(()=>withPlayerLock(async()=>{
  const favorite=el('favorite').getAttribute('aria-pressed')!=='true';
  const result=await api(selectedVideoPath+'/feedback','PATCH',{favorite});
  el('favorite').setAttribute('aria-pressed',String(result.favorite));
}));

function clearGrid(){
  grid.replaceChildren();
  offset=0;
}

async function image(container,path){
  try{
    const response=await fetch(path,{headers:authorization()});
    if(!response.ok)return;
    const blob=await response.blob();
    if(!container.isConnected)return;
    const img=new Image();
    img.alt='';
    const url=URL.createObjectURL(blob);
    img.onload=img.onerror=()=>URL.revokeObjectURL(url);
    img.src=url;
    container.prepend(img);
  }catch{/* Leave the placeholder if the preview is unavailable. */}
}

async function quick(row,position){
  const dialog=el('video-actions'), favorite=el('quick-favorite'), hide=el('quick-hide');
  const alert=dialog.querySelector('[role=alert]');
  const path=prefix()+'/videos/'+encodeURIComponent(row.id)+'/feedback';
  el('action-title').textContent=row.title;
  alert.textContent='';
  favorite.disabled=true;
  favorite.textContent='Loading favorite…';
  hide.hidden=!position;
  el('quick-playlist').onclick=()=>{dialog.close();saved.add(row);};
  let closed=false;
  dialog.onclose=()=>{closed=true;};
  dialog.oncancel=event=>{if(dialog.inert)event.preventDefault();};
  dialog.showModal();
  function change(work){
    return async()=>{
      dialog.inert=true;
      try{
        await work();
        dialog.close();
        await reload();
      }catch(error){alert.textContent=error.message;}
      finally{dialog.inert=false;}
    };
  }
  hide.onclick=change(async()=>{
    await api(prefix()+'/continue-watching/'+position.mediaFileId,'DELETE');
    await refreshProgress();
  });
  try{
    const feedback=await api(path);
    if(closed)return;
    favorite.textContent=feedback.favorite?'Remove from favorites':'Add to favorites';
    favorite.disabled=false;
    favorite.onclick=change(()=>api(path,'PATCH',{favorite:!feedback.favorite}));
  }catch(error){
    if(!closed){favorite.textContent='Favorite';alert.textContent=error.message;}
  }
}
function catalogQuery(){
  const query=new URLSearchParams();
  for(const [key,value] of new FormData(filters)){
    if(key!=='order'&&value.trim())query.set(key,value.trim());
  }
  return query;
}

async function list(append=false, restore=0){
  const generation=append?listGeneration:++listGeneration;
  if(!append)clearGrid();
  el('more').hidden=true;
  const query=catalogQuery();
  el('resume-shelf').hidden=!progress.size || !!returnTo || !!query.size;
  const activeFacets=Array.from(query.keys()).filter(key=>key!=='search').length;
  el('filter-count').hidden=activeFacets===0;
  el('filter-count').textContent=String(activeFacets);
  el('clear-filters').hidden=!query.size && filters.elements.order.selectedIndex===0;
  const [sort,direction]=filters.elements.order.value.split(':');
  query.set('sort',sort);
  query.set('direction',direction);
  query.set('offset',offset);
  const size=Math.min(Math.max(restore-offset,batchSize),499);
  query.set('limit',size+1);
  el('results').textContent='Loading videos…';
  let rows;
  try{rows=el('libraries').value?await api(prefix()+'/videos?'+query):[];}
  catch(error){
    if(generation===listGeneration){
      el('results').textContent=error.message;
      el('more').hidden=!append;
    }
    return;
  }
  if(generation!==listGeneration)return;
  const history=sort==='lastPlayback', popular=sort==='playCount';
  if(!activeFacets && !query.has('search')){
    if(history)rows=rows.filter(row=>row.lastPlayback!=null);
    if(popular)rows=rows.filter(row=>row.playCount>0);
  }
  const results=rows.slice(0,size);
  grid.append(...results.map(row=>cards.tile(row,{history,popular})));
  offset+=results.length;
  el('more').hidden=rows.length<=size;
  if(restore>offset&&!el('more').hidden)return list(true,restore);
  el('results').textContent=offset?offset+' video'+(offset===1?'':'s')+' shown':el('libraries').value?'No matching videos.':'';
  showNoLibrary(!el('libraries').value);
}
// Without any library the catalog explains why; administrators also get a link to the admin console.
function showNoLibrary(show){
  el('no-library').hidden=!show;
  if(!show)return;
  el('no-library-admin').hidden=true;
  fetch('/admin/status',{headers:authorization()}).then(r=>r.ok?r.json():null)
    .then(status=>{el('no-library-admin').hidden=!status||status.readOnly;}).catch(()=>{});
}
const facets=[['genres','Genre','genreId'],['categories','Category','categoryId'],['tags','Tag','tagId'],['studios','Studio','studioId'],['people','Person','personId'],['sources','Source','sourceId']];
async function loadFacets(base,generation){
  const records=new Map();
  const fields=await Promise.all(facets.map(async([kind,label,key])=>{
    const select=document.createElement('select');
    select.name=key;
    select.add(new Option('Any '+label.toLowerCase(),''));
    for(let start=0;;start+=500){
      const rows=await api(base+'/records/'+kind+'?limit=500&offset='+start);
      if(generation!==libraryGeneration)return null;
      for(const row of rows){
        records.set(row.id,{kind,name:row.name});
        select.add(new Option(row.name,row.id));
      }
      if(rows.length<500)break;
    }
    if(select.length===1)return null;
    const field=document.createElement('label');
    field.append(label,select);
    return field;
  }));
  // Filters appear together in a fixed order rather than in the order their lists arrive.
  if(generation===libraryGeneration)el('metadata').append(...fields.filter(Boolean));
  return records;
}
function clearFilters(){
  clearTimeout(searchTimer);
  filters.elements.search.value='';
  for(const select of filters.querySelectorAll('select[name]'))select.selectedIndex=0;
  returnTo=null;
  el('scope').hidden=true;
}
async function changeLibrary(){
  const generation=++libraryGeneration;
  ++listGeneration;
  clearGrid();
  el('more').hidden=true;
  progress=new Map();
  el('resume-shelf').hidden=true;
  resumeItems.replaceChildren();
  el('metadata').replaceChildren();
  clearFilters();
  saved.clear();
  directories.clear();
  folders.clear();
  const chosen=stored(viewKey());
  page=!el('libraries').value?'browse':startViews.includes(chosen)?chosen:libraryShared?'browse':'folders';
  display(page);
  cards.load();
  recordsReady=el('libraries').value?loadFacets(prefix(),generation).catch(error=>{
    if(generation===libraryGeneration)report(error.message);
    return new Map();
  }):Promise.resolve(new Map());
  await refreshProgress().catch(error=>{if(generation===libraryGeneration)report(error.message);});
  if(generation!==libraryGeneration)return;
  if(page==='browse')await list();
  else if(page==='folders')await folders.open('');
}
const libraryButton=el('libraries'), libraryDialog=el('library-dialog');
function setLibrary(row){
  libraryButton.value=row?.id??'';
  libraryShared=row?.hasShare!==false;
  libraryButton.disabled=!row;
  el('library-name').textContent=row?.name??'No libraries available';
  libraryButton.title=row?'Switch library: '+row.name:'No libraries available';
  libraryButton.setAttribute('aria-label',libraryButton.title);
}
function libraryChoice(row){
  const button=el('library-choice').content.firstElementChild.cloneNode(true);
  button.querySelector('strong').textContent=row.name;
  if(row.id===libraryButton.value)button.setAttribute('aria-current','true');
  const count=button.querySelector('.library-count'), recent=button.querySelector('.library-recent');
  count.append(row.videoCount.toLocaleString());
  count.title=row.videoCount===1?'1 video':row.videoCount.toLocaleString()+' videos';
  if(row.lastPlayback){
    const date=new Date(row.lastPlayback);
    recent.append(date.toLocaleDateString(undefined,{dateStyle:'short'}));
    recent.title='Last watched: '+date.toLocaleString();
  }else recent.hidden=true;
  button.setAttribute('aria-label',[row.name,count.title,recent.title].filter(Boolean).join(', '));
  button.onclick=action(async()=>{
    libraryDialog.close();
    if(row.id===libraryButton.value)return;
    if(!el('watch').hidden)await withPlayerLock(leaveVideo);
    setLibrary(row);
    await changeLibrary();
  });
  return button;
}
let libraryRequest=0;
libraryButton.onclick=async()=>{
  const request=++libraryRequest;
  const choices=el('library-choices'), message=libraryDialog.querySelector('[role=status]');
  choices.replaceChildren();
  message.textContent='Loading…';
  libraryDialog.showModal();
  try{
    const rows=await api('/api/media/libraries?include=libraryStats&limit=500');
    if(request!==libraryRequest||!libraryDialog.open)return;
    message.textContent=rows.length?'':'No libraries available';
    choices.replaceChildren(...rows.map(libraryChoice));
    (choices.querySelector('[aria-current]')||choices.firstElementChild)?.focus();
  }catch(error){
    if(request===libraryRequest)message.textContent=error.message;
  }
};
filters.onsubmit=action(()=>list());
filters.onchange=event=>{
  if(event.target!==filters.elements.search){
    if(event.target.closest('#metadata')){
      returnTo=null;
      el('scope').hidden=true;
    }
    action(()=>list())(event);
  }
};
filters.elements.search.oninput=()=>{
  clearTimeout(searchTimer);
  searchTimer=setTimeout(()=>list(),200);
};
el('clear-filters').onclick=action(()=>{clearFilters();return list();});
el('more').onclick=action(()=>list(true));
