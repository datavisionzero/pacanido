import {matchMarker} from './player-cards.js';

const el = id => document.getElementById(id);
const seekSteps = [5, 10, 15, 30, 60];

function seekControl(direction, label, defaultStep) {
  const button = el('skip-' + direction);
  const preference = 'pacanido.seek.' + direction;
  const select = document.createElement('select');
  select.id = 'seek-' + direction;
  for (const seconds of seekSteps) select.add(new Option(seconds + ' seconds', seconds));
  let saved;
  try { saved = Number(localStorage.getItem(preference)); } catch { /* Use defaults. */ }
  select.value = String(seekSteps.includes(saved) ? saved : defaultStep);
  function update() {
    button.setAttribute('seekoffset', select.value);
    button.querySelector('text').textContent = select.value;
  }
  update();
  select.onchange = () => {
    update();
    try { localStorage.setItem(preference, select.value); } catch { /* Keep the current setting. */ }
  };
  const field = document.createElement('label');
  field.append(label, select);
  return {field, seconds: () => Number(select.value)};
}

function playbackControls(video, report) {
  const back = seekControl('back', 'Skip back', 5);
  const forward = seekControl('forward', 'Skip forward', 15);
  function skip(seconds) {
    if (Number.isFinite(video.duration))
      video.currentTime = Math.min(video.duration, Math.max(0, video.currentTime + seconds));
  }
  const controller = video.closest('media-controller');
  document.addEventListener('keydown', async event => {
    const target = event.target;
    if (event.defaultPrevented || event.isComposing || event.altKey || event.ctrlKey || event.metaKey ||
        el('watch').hidden || el('library').inert || !video.hasAttribute('src') ||
        document.querySelector('dialog[open]') ||
        (target !== document.body && !el('watch').contains(target)) ||
        target.closest('input, select, textarea, [contenteditable], summary, [role=menu], media-time-range, media-volume-range') ||
        (event.key === ' ' && target.closest('button, a, [role=button]'))) return;

    const key = event.key.toLowerCase();
    if (!['arrowleft', 'arrowright', 'j', 'k', 'l', ' ', 'f', 'm'].includes(key)) return;
    event.preventDefault();
    if (key === 'arrowleft' || key === 'j') return skip(-back.seconds());
    if (key === 'arrowright' || key === 'l') return skip(forward.seconds());
    if (event.repeat) return;
    try {
      if (key === 'f') {
        if (document.fullscreenElement) await document.exitFullscreen();
        else if (document.fullscreenEnabled) await (video.controls ? video : controller).requestFullscreen();
        else if (video.webkitEnterFullscreen) video.webkitEnterFullscreen();
        else report('Fullscreen is unavailable in this browser.');
      } else if (key === 'm') video.muted = !video.muted;
      else if (video.paused) await video.play();
      else video.pause();
    } catch (error) {
      if (error.name !== 'AbortError') report(error.message);
    }
  }, true);

  return host => {
    const fields = document.createElement('div');
    fields.className = 'seek-settings';
    fields.append(back.field, forward.field);
    const help = document.createElement('small');
    help.textContent = 'J or ← skips back, L or → skips forward. K or Space plays and pauses. M toggles mute and F toggles fullscreen.';
    host.append(fields, help);
  };
}

const creditGroups = [
  ['studios', 'Studio', 'studioId'],
  ['genres', 'Genre', 'genreId'],
  ['Director', 'Directed by', 'personId'],
  ['Actor', 'Cast', 'personId'],
  ['categories', 'Categories', 'categoryId'],
  ['tags', 'Tags', 'tagId']
];

function addCredit(label, ...values) {
  const term = document.createElement('dt'), definition = document.createElement('dd');
  term.textContent = label;
  definition.append(...values);
  el('watch-credits').append(term, definition);
}

export function createDetails({api, prefix, video, navigate, playlists, report, records}) {
  const settings = playbackControls(video, report);
  const like = el('watch-like'), dislike = el('watch-dislike'), rating = el('watch-rating');
  const stars = Array.from({length: 6}, (_, value) => {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'quiet';
    button.title = value === 1 ? '1 star' : value + ' stars';
    button.setAttribute('aria-label', button.title);
    button.innerHTML = value === 0
      ? '<svg aria-hidden="true" viewBox="0 0 24 24"><circle cx="12" cy="12" r="9"/><ellipse cx="12" cy="12" rx="3" ry="5"/></svg>'
      : '<svg aria-hidden="true" viewBox="0 0 24 24"><path d="m12 2 3.1 6.4 7 1-5.1 5 1.2 7-6.2-3.3-6.2 3.3 1.2-7-5.1-5 7-1Z"/></svg>';
    button.onclick = () => updateFeedback({rating: current.feedback.rating === value ? null : value});
    rating.append(button);
    return button;
  });
  const feedbackButtons = [like, dislike, ...stars];
  let current;

  function renderFeedback() {
    const {reaction, rating: score} = current.feedback;
    like.setAttribute('aria-pressed', String(reaction === 'like'));
    dislike.setAttribute('aria-pressed', String(reaction === 'dislike'));
    stars.forEach((star, value) => {
      star.setAttribute('aria-pressed', String(score === value));
      star.classList.toggle('filled', value > 0 && value <= score);
    });
    for (const button of feedbackButtons) button.removeAttribute('aria-disabled');
  }

  async function updateFeedback(patch) {
    const entry = current;
    if (entry.saving) return;
    entry.saving = true;
    for (const button of feedbackButtons) button.setAttribute('aria-disabled', 'true');
    try {
      entry.feedback = await api(entry.path + '/feedback', 'PATCH', patch);
    } catch (error) {
      if (entry === current) report(error.message);
    } finally {
      entry.saving = false;
      if (entry === current) renderFeedback();
    }
  }
  for (const [button, reaction] of [[like, 'like'], [dislike, 'dislike']])
    button.onclick = () => updateFeedback({reaction: current.feedback.reaction === reaction ? null : reaction});
  el('watch-playlist').onclick = () => playlists(current.row);

  // The detail response contains IDs. Resolve them from the catalog's shared facet
  // request, so even long casts need no extra requests and don't delay playback.
  async function credits(entry, associations) {
    const directory = await records();
    if (entry !== current) return;
    const groups = new Map();
    for (const {recordId, role} of associations) {
      const record = directory.get(recordId);
      if (!record) continue;
      const key = role || record.kind;
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key).push({recordId, name: record.name});
    }
    for (const [key, label, filter] of creditGroups) {
      if (!groups.has(key)) continue;
      addCredit(label, ...groups.get(key).map(({recordId, name}) => {
        const link = document.createElement('button');
        link.type = 'button';
        link.className = 'quiet';
        link.textContent = name;
        link.onclick = () => navigate({[filter]: recordId});
        return link;
      }));
    }
  }

  function clear() {
    current = null;
    el('watch-credits').replaceChildren();
    el('watch-match').hidden = true;
  }
  function show(row, details, feedback) {
    clear();
    const entry = current = {row, feedback, path: prefix() + '/videos/' + encodeURIComponent(row.id)};
    renderFeedback();
    const marker = matchMarker(details);
    el('watch-match').hidden = !marker;
    el('watch-match').textContent = marker?.title ?? '';
    for (const [field, label] of [['publishedOn', 'Published'], ['recordedOn', 'Recorded']]) {
      if (details[field]) addCredit(label, new Date(details[field]).toLocaleDateString(undefined, {timeZone: 'UTC', dateStyle: 'medium'}));
    }
    if (details.associations?.length) credits(entry, details.associations).catch(error => {
      if (entry === current) report(error.message);
    });
  }
  return {show, clear, settings};
}
