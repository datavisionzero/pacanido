import {mediaCounts} from './player-counts.js';

const fields = {
  studios: 'Studio', genres: 'Genre', categories: 'Category', tags: 'Tags',
  releaseYear: 'Release year', publishedOn: 'Publication date', recordedOn: 'Recording date'
};
const day = new Intl.DateTimeFormat(undefined, {dateStyle:'medium', timeZone:'UTC'});
const time = new Intl.DateTimeFormat(undefined, {dateStyle:'medium', timeStyle:'short'});

function cardValue(row, key) {
  const value = row[key];
  if (value == null) return '';
  if (Array.isArray(value)) return value.map(record=>record.name?.trim()).filter(Boolean).join(', ');
  if (key === 'publishedOn' || key === 'recordedOn') return day.format(new Date(value));
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  return String(value).trim();
}

// What a card and the details say about where a video's metadata comes from. An exact match says nothing.
export function matchMarker(row) {
  if (row.generated) return {label: 'Placeholder', title: 'Placeholder made from the file name, until a source matches the file.'};
  if (row.matchConfidence === 'probable') return {label: 'Probable match', title: 'Probable match. The source is not certain that this file is this video.'};
  return null;
}

function remember(key, value) {
  try { localStorage.setItem(key, value); } catch { /* Private browsing may disable storage. */ }
}

export function createCards({api, prefix, stored, report, image, play, quick, progress}) {
  const field = document.getElementById('card-field');
  const fieldError = document.getElementById('card-field-error');
  function reportFieldError(error) {
    fieldError.textContent = error.message;
    if (!document.getElementById('player-settings').open) report(error.message);
  }
  const blur = document.getElementById('blur-previews');
  const mobile = matchMedia('(max-width: 700px)');
  const buttons = document.querySelectorAll('[data-layout]');
  let layout = stored('pacanido.layout');
  function applyLayout() {
    const current = layout || (mobile.matches ? 'list' : 'grid');
    document.body.dataset.layout = current;
    for (const button of buttons) button.setAttribute('aria-pressed', String(current === button.dataset.layout));
  }
  for (const button of buttons) button.onclick = () => {
    layout = button.dataset.layout;
    remember('pacanido.layout', layout);
    applyLayout();
  };
  mobile.addEventListener('change', applyLayout);
  applyLayout();
  blur.checked = stored('pacanido.blur') === 'true';
  document.body.classList.toggle('blur-previews', blur.checked);
  blur.onchange = () => {
    document.body.classList.toggle('blur-previews', blur.checked);
    remember('pacanido.blur', blur.checked);
  };

  let generation = 0, selected = '';
  const videos = new WeakMap();
  function updateLabel(node) {
    const row = videos.get(node);
    node.textContent = cardValue(row, selected);
    node.hidden = !node.textContent;
  }
  function applyField(key) {
    selected = field.value = key;
    document.querySelectorAll('.card-secondary').forEach(updateLabel);
  }
  async function load() {
    const current = ++generation;
    fieldError.textContent = '';
    field.disabled = true;
    field.replaceChildren(new Option('Off',''));
    applyField('');
    if (!document.getElementById('libraries').value) return;
    const base = prefix();
    try {
      const [preferences, profile] = await Promise.all([
        api(base+'/preferences'), api(base+'/profile').catch(()=>null)
      ]);
      if (current !== generation) return;
      const options = {...fields};
      for (const [type, fallback] of [['String','Text'],['Integer','Number'],['Boolean','Flag']]) {
        for (let i=1; i<=5; i++) {
          const key = 'custom'+type+i;
          options[key] = profile?.definition?.labels?.['videos.'+key]?.trim() || fallback+' '+i;
        }
      }
      for (const [key,label] of Object.entries(options)) field.add(new Option(label,key));
      const key = preferences.videoCardSecondaryField;
      applyField(Object.hasOwn(options,key) ? key : '');
      field.disabled = false;
    } catch (error) {
      if (current === generation) reportFieldError(error);
    }
  }
  field.onchange = async () => {
    const current = generation, previous = selected;
    fieldError.textContent = '';
    field.disabled = true;
    applyField(field.value);
    try {
      await api(prefix()+'/preferences','PUT',{videoCardSecondaryField:selected || null});
    } catch (error) {
      if (current === generation) { applyField(previous); reportFieldError(error); }
    } finally { if (current === generation) field.disabled = false; }
  };

  function tile(row, {resume, history, popular} = {}) {
    const item = document.createElement('article');
    item.className = 'video-card';
    const button = document.createElement('button');
    button.className = 'tile quiet';
    button.dataset.videoId = row.id;
    button.disabled = row.availableVersions === 0;
    button.onclick = () => play(row);
    const thumb = document.getElementById('video-thumbnail').content.firstElementChild.cloneNode(true);
    if (row.coverImageId) image(thumb,prefix()+'/previews/'+encodeURIComponent(row.coverImageId)+'?size=320');
    const copy = document.createElement('span');
    copy.className = 'card-copy';
    const title = document.createElement('strong'), secondary = document.createElement('small');
    title.textContent = row.title;
    copy.append(title);
    if (!resume) {
      secondary.className = 'card-secondary';
      videos.set(secondary, row);
      updateLabel(secondary);
      copy.append(secondary);
    }
    function note(value) {
      const line = document.createElement('small');
      line.textContent = value;
      copy.append(line);
    }
    if (button.disabled) note('Unavailable');
    if (history && row.lastPlayback != null) note('Last played '+time.format(row.lastPlayback));
    if (popular && row.playCount) copy.append(mediaCounts({playCount: row.playCount}));
    if (row.availableVersions > 1) {
      const badge = document.createElement('span');
      badge.className = 'versions-badge';
      badge.textContent = '▱ '+row.availableVersions;
      badge.title = row.availableVersions+' versions';
      thumb.append(badge);
      button.setAttribute('aria-description',badge.title);
    }
    const marker = matchMarker(row);
    if (marker) {
      const badge = document.createElement('span');
      badge.className = 'match-marker';
      badge.textContent = marker.label;
      badge.title = marker.title;
      thumb.append(badge);
      button.setAttribute('aria-description',[button.getAttribute('aria-description'),marker.title].filter(Boolean).join('. '));
    }
    const position = resume || progress(row.id);
    if (position?.durationMs > 0) {
      const bar = document.createElement('progress');
      bar.max = position.durationMs;
      bar.value = position.positionMs;
      thumb.append(bar);
      if (resume) note('Resume at '+Math.floor(position.positionMs/60000)+':'+String(Math.floor(position.positionMs/1000)%60).padStart(2,'0'));
    }
    button.append(thumb,copy);
    const more = document.createElement('button');
    more.className = 'quiet card-more';
    more.textContent = '•••';
    more.setAttribute('aria-label','Actions for '+row.title);
    more.setAttribute('aria-haspopup','dialog');
    more.onclick = () => quick(row,position);
    button.oncontextmenu = event => { event.preventDefault(); more.click(); };
    item.append(button,more);
    return item;
  }
  return {tile,load};
}
