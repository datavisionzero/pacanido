const el = id => document.getElementById(id);
const status = document.querySelector('[role=status]');
const video = document.querySelector('video');
let token, playback, intervalStart, lastPosition=0, username, serverId, selectionKey, activeFile, preferences;
const pending=[];
let sending;
function flush(){
  if(sending) return sending;
  sending=(async()=>{
    while(pending.length){
      const item=pending[0];
      await api('/api/media/playback/'+item.session+'/progress','PUT',item.report);
      if(pending[0]===item) pending.shift();
    }
  })().finally(()=>{sending=null;});
  return sending;
}
window.addEventListener('online',()=>flush().catch(error=>{status.textContent=error.message;}));
export async function api(path, method = 'GET', body) {
  const response = await fetch(path, {method, headers: {'Content-Type':'application/json', Authorization:'Bearer '+token}, body:JSON.stringify(body)});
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
function options(id, rows, label) {
  const empty = {libraries: 'No libraries available', videos: 'No videos in this library', versions: 'No versions available'};
  const select = el(id);
  select.disabled = rows.length === 0;
  select.replaceChildren(...(rows.length ? rows.map(row => new Option(label(row), row.id)) : [new Option(empty[id], '')]));
}
function prefix() { return '/api/media/libraries/'+el('libraries').value; }
async function versions(id,resumeFile) {
  const files=id?await api(prefix()+'/videos/'+id+'/versions'):[];
  options('versions',files,row=>{
    const tracks=row.analysis?.streams??[];
    const picture=tracks.find(t=>t.type==='video');
    const languages=[...new Set(tracks.filter(t=>t.type==='audio').map(t=>t.language||'und'))].join(', ');
    return [row.versionLabel||row.id,picture?.width&&picture.width+'×'+picture.height,row.durationMs&&Math.round(row.durationMs/1000)+' s',languages,row.availability!=='available'&&row.availability].filter(Boolean).join(' · ');
  });
  selectionKey=JSON.stringify(['pacanido.version',serverId,username,id]);
  const saved=resumeFile || stored(selectionKey);
  if(files.some(f=>f.id===saved && f.availability==='available')) el('versions').value=saved;
  else {
    const available=files.filter(file=>file.availability==='available');
    const mime={vp9:'video/webm; codecs="vp9"',vp8:'video/webm; codecs="vp8"',h264:'video/mp4; codecs="avc1.42E01E"'};
    const supported=available.find(file=>{
      const codec=file.analysis?.streams?.find(stream=>stream.type==='video')?.codec;
      return mime[codec]&&video.canPlayType(mime[codec]);
    });
    if(available.length)el('versions').value=(supported||available[0]).id;
  }
  Array.from(el('versions').options).forEach((option,i)=>{option.disabled=files[i]?.availability!=='available';});
  el('play').disabled = !files.some(file=>file.availability==='available');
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
  options('libraries', await api('/api/media/libraries'), row=>row.name);
  await changeLibrary();
  el('login').reset();
  el('login').hidden=true;
  el('demo-login').hidden=true;
  el('library').hidden=false;
  document.querySelector('[data-open-drawer]').hidden=true;
  el('logout').hidden=false;
  document.querySelector('dialog.editor').close();
  el('catalog-title').focus();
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
  const position=Math.round(video.currentTime*1000);
  const end=video.seeking?lastPosition:position;
  const intervals=intervalStart!=null && end>intervalStart?[{startMs:intervalStart,endMs:end}]:[];
  intervalStart=video.paused || video.seeking || video.readyState<3?null:position;
  const reportId=Array.from(crypto.getRandomValues(new Uint32Array(4)),n=>n.toString(16).padStart(8,'0')).join('');
  pending.push({session:playback.sessionId,report:{positionMs:position,reportId,actionAt:new Date().toISOString(),intervals}});
  await flush();
}
async function startPlayback() {
  const selectedFile=prefix()+'/files/'+el('versions').value;
  if(selectedFile===activeFile && video.hasAttribute('src') && !video.error){
    // A pending metadata handler will seek to the saved position and start playback.
    if(playback && video.paused)await video.play();
    return;
  }
  video.pause();
  await save();
  const current = await api(selectedFile+'/play','POST');
  try { localStorage.setItem(selectionKey,el('versions').value); } catch { /* storage unavailable */ }
  const choice=await api(selectedFile+'/tracks');
  const selected=choice.subtitle==='off'?null:current.subtitles.find(t=>t.id===choice.subtitle)||
    current.subtitles.find(t=>t.language && t.language===preferences.subtitleLanguage && (preferences.subtitleMode==='preferred'||preferences.subtitleMode==='forced'&&t.forced));
  video.replaceChildren();
  for(const subtitle of current.subtitles.filter(track=>track.url)){
    const track=document.createElement('track');
    track.kind='subtitles';
    track.dataset.id=subtitle.id;
    track.default=subtitle.id===selected?.id;
    track.srclang=subtitle.language||'und';
    track.label=(subtitle.language||'Unknown language')+(subtitle.forced?' (forced)':'');
    track.src=subtitle.url+'?webvtt=true';
    video.append(track);
  }
  playback=null;
  activeFile=selectedFile;
  video.src = current.url;
  video.hidden = false;
  video.onloadedmetadata = action(async () => {
    const audio=Array.from(video.audioTracks||[]);
    const chosen=audio.find(t=>t.id===choice.audio)||audio.find(t=>t.language===preferences.audioLanguage && t.enabled)||
      audio.find(t=>t.language===preferences.audioLanguage)||audio.find(t=>t.enabled)||audio[0];
    if(chosen) for(const t of audio)t.enabled=t===chosen;
    video.currentTime = current.positionMs/1000 >= video.duration ? 0 : current.positionMs/1000;
    playback = current;
    await video.play();
    const saveChoice=()=>{
      if(playback!==current) return;
      const track=Array.from(video.querySelectorAll('track')).find(t=>t.track.mode==='showing');
      api(activeFile+'/tracks','PUT',{audio:audio.find(t=>t.enabled)?.id??choice.audio??null,subtitle:track?.dataset.id??'off'}).catch(e=>status.textContent=e.message);
    };
    video.textTracks.onchange=saveChoice;
    if(video.audioTracks) video.audioTracks.onchange=saveChoice;
  });
}
el('play').onclick=action(()=>withPlayerLock(startPlayback));
video.onplay=action(async()=>{
  if(!playback || Date.now()<playback.expiresAt*1000) return;
  const position=video.currentTime;
  const renewed=await api('/api/media/playback/'+playback.sessionId+'/renew','POST');
  playback=renewed;
  video.onloadedmetadata=action(async()=>{video.currentTime=position;await video.play();});
  for(const track of video.querySelectorAll('track')){
    const url=renewed.subtitles.find(t=>t.id===track.dataset.id)?.url;
    if(url)track.src=url+'?webvtt=true';
  }
  video.src=renewed.url;
});
video.onplaying=()=>{intervalStart=Math.round(video.currentTime*1000);};
video.ontimeupdate=()=>{if(!video.seeking) lastPosition=Math.round(video.currentTime*1000);};
video.onseeking=action(save);
video.onpause=action(save);
video.onwaiting=action(save);
video.onended=action(save);
setInterval(()=>{if(playback && !video.paused) save().catch(error=>{status.textContent=error.message;});},15000);
video.onerror = () => { status.textContent = 'Unable to play this version. Try another available version.'; };
el('logout').onclick = action(async () => {
  await save();
  await api('/api/logout','POST');
  forget();
  location.reload();
});
resume().catch(error=>{status.textContent=error.message;}).then(()=>api('/api/discovery')).then(({demo})=>{
  if(!demo || el('login').hidden)return;
  el('demo-login').hidden=false;
  if(location.hash==='#demo'){
    history.replaceState(null,'',location.pathname+location.search);
    el('demo-login').click();
  }
}).catch(error=>{status.textContent=error.message;});

const filters=el('filters'), grid=el('grid');
const batchSize=24, coverUrls=[];
let listGeneration=0, libraryGeneration=0, offset=0, searchTimer;
const rating=filters.elements.rating;
for(let stars=5;stars>=0;stars--)rating.add(new Option(String(stars)+' ★',stars));

async function withPlayerLock(work){
  if(el('library').inert)return;
  el('library').inert=true;
  try{await work();}finally{el('library').inert=false;}
}
el('back').onclick=action(async()=>{
  await withPlayerLock(async()=>{
    await save();
    playback=null;
    video.pause();
    video.onloadedmetadata=null;
    video.removeAttribute('src');
    video.load();
    intervalStart=null;
    el('watch').hidden=true;
    el('catalog-title').hidden=false;
    el('browse').hidden=false;
    await refreshProgress();
    await list();
  });
  const selected=Array.from(grid.children).find(button=>button.dataset.videoId===selectedVideoId);
  (selected || grid.querySelector('button:enabled') || filters.elements.search).focus();
});
let selectedVideoPath, selectedVideoId;
let progress=new Map();
async function refreshProgress(){
  const base=prefix();
  const generation=libraryGeneration;
  const rows=el('libraries').value?await api(base+'/continue-watching?limit=500'):[];
  if(generation!==libraryGeneration)return;
  progress=new Map();
  for(const row of rows)if(!progress.has(row.videoId))progress.set(row.videoId,row);
}
async function openVideo(row){
  selectedVideoId=row.id;
  selectedVideoPath=prefix()+'/videos/'+row.id;
  const [details,feedback]=await Promise.all([
    api(selectedVideoPath),api(selectedVideoPath+'/feedback'),versions(row.id,progress.get(row.id)?.mediaFileId)
  ]);
  el('favorite').setAttribute('aria-pressed',String(feedback.favorite));
  el('description').textContent=details.description||'';
  el('watch-title').textContent=row.title;
  el('browse').hidden=true;
  el('catalog-title').hidden=true;
  el('watch').hidden=false;
  if(!el('play').disabled)await startPlayback();
}

el('favorite').onclick=action(()=>withPlayerLock(async()=>{
  const favorite=el('favorite').getAttribute('aria-pressed')!=='true';
  const result=await api(selectedVideoPath+'/feedback','PATCH',{favorite});
  el('favorite').setAttribute('aria-pressed',String(result.favorite));
}));

function clearGrid(){
  grid.replaceChildren();
  for(const url of coverUrls)URL.revokeObjectURL(url);
  coverUrls.length=0;
  offset=0;
}
async function cover(thumb,path,generation){
  try{
    const response=await fetch(path,{headers:{Authorization:'Bearer '+token}});
    if(!response.ok)return;
    const blob=await response.blob();
    if(generation!==listGeneration)return;
    const img=new Image();
    img.alt='';
    img.src=URL.createObjectURL(blob);
    coverUrls.push(img.src);
    thumb.prepend(img);
  }catch{/* Keep the play symbol when artwork is unavailable. */}
}
function tile(row,generation){
  const button=document.createElement('button');
  button.className='tile quiet';
  button.dataset.videoId=row.id;
  button.disabled=!row.availableVersions;
  button.onclick=action(async()=>{
    try {
      await withPlayerLock(()=>openVideo(row));
    } finally {
      if(!el('watch').hidden)el('back').focus();
    }
  });
  const thumb=el('video-thumbnail').content.firstElementChild.cloneNode(true);
  if(row.coverImageId)cover(thumb,prefix()+'/previews/'+row.coverImageId,generation);
  const title=document.createElement('strong'), meta=document.createElement('small');
  title.textContent=row.title;
  meta.textContent=row.availableVersions===0?'Unavailable':row.availableVersions+' version'+(row.availableVersions===1?'':'s');
  if(row.playCount)meta.textContent+=' · '+row.playCount+(row.playCount===1?' play':' plays');
  const resume=progress.get(row.id);
  if(resume?.durationMs>0){
    const bar=document.createElement('progress');
    bar.max=resume.durationMs;
    bar.value=resume.positionMs;
    thumb.append(bar);
    meta.textContent+=' · Resume at '+Math.floor(resume.positionMs/60000)+':'+String(Math.floor(resume.positionMs/1000)%60).padStart(2,'0');
  }
  button.append(thumb,title,meta);
  return button;
}
async function list(append=false){
  const generation=append?listGeneration:++listGeneration;
  if(!append)clearGrid();
  el('more').hidden=true;
  const query=new URLSearchParams();
  for(const [key,value] of new FormData(filters)){
    if(key!=='order'&&value.trim())query.set(key,value.trim());
  }
  const activeFacets=Array.from(query.keys()).filter(key=>key!=='search').length;
  el('filter-count').hidden=activeFacets===0;
  el('filter-count').textContent=String(activeFacets);
  el('clear-filters').hidden=!query.size && filters.elements.order.selectedIndex===0;
  const [sort,direction]=filters.elements.order.value.split(':');
  query.set('sort',sort);
  query.set('direction',direction);
  query.set('offset',offset);
  query.set('limit',batchSize+1);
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
  const page=rows.slice(0,batchSize);
  grid.append(...page.map(row=>tile(row,generation)));
  offset+=page.length;
  el('more').hidden=rows.length<=batchSize;
  el('results').textContent=offset?offset+' video'+(offset===1?'':'s')+' shown':el('libraries').value?'No matching videos.':'No libraries available.';
}
const facets=[['genres','Genre','genreId'],['categories','Category','categoryId'],['tags','Tag','tagId'],['studios','Studio','studioId'],['people','Person','personId'],['sources','Source','sourceId']];
async function loadFacets(base,generation){
  await Promise.all(facets.map(async([kind,label,key])=>{
    const select=document.createElement('select');
    select.name=key;
    select.add(new Option('Any '+label.toLowerCase(),''));
    for(let start=0;;start+=500){
      const rows=await api(base+'/records/'+kind+'?limit=500&offset='+start);
      if(generation!==libraryGeneration)return;
      for(const row of rows)select.add(new Option(row.name,row.id));
      if(rows.length<500)break;
    }
    if(select.length===1)return;
    const field=document.createElement('label');
    field.append(label,select);
    el('metadata').append(field);
  }));
}
function clearFilters(){
  const library=el('libraries').value;
  filters.reset();
  el('libraries').value=library;
}
async function changeLibrary(){
  const generation=++libraryGeneration;
  ++listGeneration;
  clearGrid();
  el('more').hidden=true;
  progress=new Map();
  el('metadata').replaceChildren();
  clearFilters();
  if(el('libraries').value)loadFacets(prefix(),generation).catch(error=>{
    if(generation===libraryGeneration)status.textContent=error.message;
  });
  await refreshProgress();
  if(generation===libraryGeneration)await list();
}
filters.onsubmit=action(()=>list());
filters.onchange=event=>{
  if(event.target!==filters.elements.search){
    action(()=>event.target===el('libraries')?changeLibrary():list())(event);
  }
};
filters.elements.search.oninput=()=>{
  clearTimeout(searchTimer);
  searchTimer=setTimeout(()=>list(),200);
};
el('clear-filters').onclick=action(()=>{clearFilters();return list();});
el('more').onclick=action(()=>list(true));
