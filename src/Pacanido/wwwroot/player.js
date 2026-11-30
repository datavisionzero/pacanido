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
async function api(path, method = 'GET', body) {
  const response = await fetch(path, {method, headers: {'Content-Type':'application/json', Authorization:'Bearer '+token}, body:JSON.stringify(body)});
  if (!response.ok) throw new Error((await response.json()).message);
  return response.status === 204 ? null : response.json();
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
async function versions() {
  const id = el('videos').value;
  const files=id?await api(prefix()+'/videos/'+id+'/versions'):[];
  options('versions',files,row=>{
    const tracks=row.analysis?.streams??[];
    const picture=tracks.find(t=>t.type==='video');
    const languages=[...new Set(tracks.filter(t=>t.type==='audio').map(t=>t.language||'und'))].join(', ');
    return [row.versionLabel||row.id,picture?.width&&picture.width+'×'+picture.height,row.durationMs&&Math.round(row.durationMs/1000)+' s',languages,row.availability!=='available'&&row.availability].filter(Boolean).join(' · ');
  });
  selectionKey=JSON.stringify(['pacanido.version',serverId,username,id]);
  let saved=localStorage.getItem(selectionKey);
  if(files.some(f=>f.id===saved && f.availability==='available')) el('versions').value=saved;
  else if(files.some(f=>f.availability==='available')) el('versions').value=files.find(f=>f.availability==='available').id;
  el('play').disabled = !el('versions').value;
}
async function videos() {
  options('videos', el('libraries').value ? await api(prefix()+'/videos') : [], row=>row.title);
  await versions();
}
async function signIn(credentials, discovery) {
  serverId=discovery.serverId;
  username=credentials.username.toLowerCase();
  token=(await api('/api/login','POST',credentials)).token;
  preferences=await api('/api/media/preferences');
  options('libraries', await api('/api/media/libraries'), row=>row.name);
  await videos();
  el('login').reset();
  el('login').hidden=true;
  el('demo-login').hidden=true;
  el('library').hidden=false;
  document.querySelector('[data-open-drawer]').textContent='Choose video';
  el('drawer-title').textContent='Choose video';
  el('libraries').focus();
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
el('libraries').onchange = action(videos);
el('videos').onchange = action(versions);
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
el('play').onclick = action(async () => {
  await save();
  playback = null;
  video.pause();
  activeFile=prefix()+'/files/'+el('versions').value;
  const current = await api(activeFile+'/play','POST');
  localStorage.setItem(selectionKey,el('versions').value);
  const choice=await api(activeFile+'/tracks');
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
  video.src = current.url;
  video.hidden = false;
  document.querySelector('dialog.editor').close();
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
});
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
  location.reload();
});
api('/api/discovery').then(({demo})=>{
  if(!demo || el('login').hidden)return;
  el('demo-login').hidden=false;
  if(location.hash==='#demo'){
    history.replaceState(null,'',location.pathname+location.search);
    el('demo-login').click();
  }
}).catch(error=>{status.textContent=error.message;});
