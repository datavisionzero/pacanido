const shelves = {
  continue: ['Continue watching', '/continue-watching?', 'Start a video to pick up where you left off.'],
  history: ['History', '/videos?sort=lastPlayback&direction=desc&', 'No playback history yet.'],
  favorites: ['Favorite videos', '/videos?favorite=true&sort=createdAt&direction=desc&', 'No favorite videos yet.'],
  people: ['Favorite people', '/records/people?favorite=true&', 'No favorite people yet.'],
  playlists: ['Playlists', '/playlists?', 'Create a playlist, then add videos from the catalog or player.']
};
const pageSize = 24;
const segment = encodeURIComponent;

function element(tag, text, className) {
  const node = document.createElement(tag);
  if (text) node.textContent = text;
  if (className) node.className = className;
  return node;
}

function button(label, action, style = 'quiet') {
  const node = element('button', label, style);
  node.type = 'button';
  node.onclick = action;
  return node;
}

export function createSaved({api, prefix, host, openVideo, navigate, image, report, tile}) {
  let section = 'continue', offset = 0, selected = null, generation = 0, dialog;
  const tabs = element('nav', '', 'saved-tabs');
  tabs.setAttribute('aria-label', 'My library');
  const content = element('div', '', 'saved-content');
  const message = element('p');
  message.setAttribute('role', 'status');
  host.append(tabs, message, content);
  for (const [key, [title]] of Object.entries(shelves)) {
    const tab = button(title, () => open(key));
    tab.dataset.section = key;
    tabs.append(tab);
  }

  function clear() {
    generation++;
    dialog?.close();
    content.replaceChildren();
    message.textContent = '';
    selected = null;
    section = 'continue';
    offset = 0;
  }

  function open(key) {
    // When returning from playback, keep the shelf, playlist and page.
    if (key) {
      section = key;
      selected = null;
      offset = 0;
    }
    for (const tab of tabs.children)
      tab.setAttribute('aria-pressed', String(tab.dataset.section === section));
    return load();
  }

  function person(row) {
    const link = button('', async () => {
      try { await navigate({personId: row.id}, row.name); }
      catch (error) { report(error.message); }
    }, 'quiet saved-person');
    const portrait = element('span', [...row.name][0], 'saved-portrait');
    portrait.setAttribute('aria-hidden', 'true');
    link.append(portrait, element('span', row.name));
    if (row.portraitId) image(portrait, prefix() + '/previews/' + segment(row.portraitId) + '?size=320');
    return link;
  }

  function card(row) {
    if (section === 'people') return person(row);
    if (section === 'playlists') {
      return button(row.name, () => {
        selected = row.id;
        offset = 0;
        load();
      }, 'quiet saved-playlist');
    }
    if (section === 'continue') {
      return tile({...row, id: row.videoId, coverImageId: row.previewImageId}, {resume: row});
    }
    return tile(row, {history: section === 'history'});
  }

  async function load(focusEntry) {
    const current = ++generation;
    const base = prefix();
    const [title, path, empty] = shelves[section];
    const query = selected ? '/playlists/' + segment(selected) + '?' : path;
    content.inert = true;
    message.textContent = 'Loading…';
    try {
      const result = await api(base + query + 'offset=' + offset + '&limit=' + (pageSize + 1));
      if (current !== generation) return;
      let rows = selected ? result.entries : result;
      // The history sort also returns unplayed videos after the last played one.
      if (section === 'history') rows = rows.filter(row => row.lastPlayback != null);
      if (!rows.length && offset) {
        offset = Math.max(0, offset - pageSize);
        return load();
      }
      const page = rows.slice(0, pageSize);
      const more = rows.length > pageSize;
      message.textContent = '';
      content.replaceChildren();
      if (selected) {
        playlist(result, page, more, current, base);
      } else {
        if (section === 'playlists') content.append(button('New playlist', () => editDialog(), 'primary'));
        if (!page.length) content.append(element('p', empty, 'saved-empty'));
        else {
          const grid = element('div', '', ['people', 'playlists'].includes(section) ? 'saved-grid' : 'video-grid');
          grid.append(...page.map(card));
          content.append(grid);
        }
      }
      if (offset || more) {
        const pager = element('div', '', 'actions saved-pager');
        const go = delta => {
          offset += delta;
          load().then(() => { if (!host.hidden) tabs.scrollIntoView({block: 'nearest'}); });
        };
        if (offset) pager.append(button('Previous', () => go(-pageSize)));
        pager.append(element('small', 'Page ' + (1 + offset / pageSize)));
        if (more) pager.append(button('Next', () => go(pageSize)));
        content.append(pager);
      }
    } catch (error) {
      if (current !== generation) return;
      message.textContent = error.message;
      content.replaceChildren(button('Try again', () => load()));
      if (selected) content.append(button('All playlists', () => open('playlists')));
    } finally {
      if (current === generation) {
        content.inert = false;
        if (focusEntry) Array.from(content.querySelectorAll('[data-entry-id]'))
          .find(node => node.dataset.entryId === focusEntry)?.focus();
      }
    }
  }

  function edit(base, list, patch) {
    return api(base + '/playlists/' + segment(list.id) + '/edits', 'POST', {revision: list.revision, ...patch});
  }

  function playlist(list, page, more, current, base) {
    const actions = element('div', '', 'actions saved-heading');
    actions.append(button('All playlists', () => open('playlists')), element('h2', list.name),
      button('Rename', () => editDialog({list})),
      button('Delete', () => editDialog({list, remove: true}), 'danger'));
    content.append(actions);
    if (!page.length) {
      content.append(element('p', 'Add videos from the catalog or player.', 'saved-empty'));
      return;
    }
    const entries = element('ol', '', 'saved-entries');
    entries.start = offset + 1;
    content.append(entries);
    // Playlist entries contain IDs only. Share each video request across duplicate entries.
    const videos = new Map();
    for (const [index, item] of page.entries()) {
      const {entryId, videoId} = item;
      const row = element('li');
      const bar = element('div', '', 'actions');
      const play = button('Loading…', null, 'quiet saved-play');
      play.dataset.entryId = entryId;
      play.disabled = true;
      const move = async delta => {
        const position = offset + index + delta;
        content.inert = true;
        try {
          await edit(base, list, {operation: 'move', entryId, position});
          if (current !== generation) return;
          offset = Math.floor(position / pageSize) * pageSize;
          await load(entryId);
        } catch (error) {
          if (current !== generation) return;
          content.inert = false;
          message.replaceChildren(error.message, ' ', button('Reload playlist', () => load()));
        }
      };
      const up = button('↑', () => move(-1));
      const down = button('↓', () => move(1));
      up.disabled = offset + index === 0;
      down.disabled = index === page.length - 1 && !more;
      up.setAttribute('aria-label', 'Move item ' + (offset + index + 1) + ' up');
      down.setAttribute('aria-label', 'Move item ' + (offset + index + 1) + ' down');
      const remove = button('Remove', () => editDialog({list, remove: true, entry: item, number: offset + index + 1}));
      bar.append(play, up, down, remove);
      row.append(bar);
      entries.append(row);
      if (!videos.has(videoId)) videos.set(videoId, api(base + '/videos/' + segment(videoId)));
      videos.get(videoId).then(video => {
        if (current !== generation) return;
        play.textContent = video.title;
        play.disabled = false;
        play.dataset.videoId = video.id;
        play.onclick = async () => {
          try { await openVideo(video); }
          catch (error) { report(error.message); }
        };
        const cover = video.primaryPreviewImageId || video.previewImages?.[0]?.id;
        if (cover) {
          const thumb = element('span', '', 'thumb');
          play.prepend(thumb);
          image(thumb, base + '/previews/' + segment(cover) + '?size=320');
        }
      }).catch(() => { play.textContent = 'Video unavailable'; });
    }
  }

  // Creation, renaming, removal and adding videos share the same modal and revision checks.
  function editDialog({list, row, remove, entry, number} = {}) {
    if (dialog?.open) return;
    const base = prefix();
    const panel = element('dialog', '', 'saved-dialog');
    dialog = panel;
    panel.setAttribute('aria-labelledby', 'saved-dialog-title');
    const action = remove ? (entry ? 'Remove video' : 'Delete playlist') :
      row ? 'Add to playlist' : list ? 'Rename playlist' : 'New playlist';
    const title = element('h2', action);
    title.id = 'saved-dialog-title';
    const form = element('form');
    const error = element('p');
    error.setAttribute('role', 'alert');
    const name = element('input');
    name.required = true;
    name.maxLength = 255;
    name.value = list?.name || '';
    const label = element('label', 'Playlist name');
    label.append(name);
    const choose = element('select');
    const submit = element('button', remove ? (entry ? 'Remove' : 'Delete') : row ? 'Add' : list ? 'Save' : 'Create',
      remove ? 'danger' : 'primary');
    const cancel = button('Cancel', () => panel.close());
    const buttons = element('div', '', 'actions');
    buttons.append(cancel, submit);
    const choices = new Map();
    if (remove) {
      form.append(element('p', entry ? 'Remove item ' + number + ' from “' + list.name + '”?' :
        'Delete “' + list.name + '” and all its entries? The videos will stay in your library.'));
    } else {
      if (row) {
        const field = element('label', 'Playlist');
        choose.add(new Option('Create a new playlist', ''));
        field.append(choose);
        form.append(element('p', row.title), field);
        choose.onchange = () => { name.disabled = label.hidden = !!choose.value; };
        name.disabled = label.hidden = choose.disabled = submit.disabled = true;
      }
      form.append(label);
    }
    form.append(error, buttons);
    panel.append(title, form);
    document.body.append(panel);
    panel.onclose = () => panel.remove();
    panel.oncancel = event => { if (cancel.disabled) event.preventDefault(); };
    panel.showModal();
    if (row) {
      loadChoices().catch(reason => {
        error.textContent = reason.message;
        error.append(' ', button('Retry', () => { panel.close(); editDialog({row}); }));
      });
    }
    async function loadChoices() {
      let start = 0;
      while (panel.open) {
        const lists = await api(base + '/playlists?limit=500&offset=' + start);
        if (!panel.open) return;
        for (const item of lists) {
          choices.set(item.id, item);
          choose.add(new Option(item.name, item.id));
        }
        start += lists.length;
        if (lists.length < 500) break;
      }
      if (choices.size) choose.selectedIndex = 1;
      choose.onchange();
      choose.disabled = submit.disabled = false;
      (choices.size ? choose : name).focus();
    }
    form.onsubmit = async event => {
      event.preventDefault();
      if (submit.disabled) return;
      const value = name.value.trim();
      if (!remove && !choose.value && !value) {
        error.textContent = 'Enter a playlist name.';
        name.focus();
        return;
      }
      submit.disabled = cancel.disabled = true;
      name.readOnly = choose.disabled = true;
      error.textContent = '';
      try {
        if (list) {
          const change = entry ? {operation: 'remove', entryId: entry.entryId} :
            remove ? {operation: 'delete'} : {operation: 'rename', name: value};
          await edit(base, list, change);
          if (!panel.open) return;
          if (remove && !entry) { selected = null; offset = 0; }
        } else {
          let target = choices.get(choose.value);
          if (!target) {
            target = await api(base + '/playlists', 'POST', {name: value});
            if (!panel.open) return;
            if (row) {
              // If the append fails, retry against this playlist rather than creating another.
              choices.set(target.id, {...target, name: value});
              choose.add(new Option(value, target.id, false, true));
              choose.onchange();
            } else {
              selected = target.id;
              offset = 0;
            }
          }
          if (row) {
            await edit(base, target, {operation: 'append', videoId: row.id});
            if (!panel.open) return;
            report('Added to “' + choices.get(target.id).name + '”.');
          }
        }
        panel.close();
        if (!row || (section === 'playlists' && !host.hidden)) await load();
      } catch (reason) {
        error.textContent = reason.message;
        if (reason.status === 409 || reason.status === 404) {
          error.append(' ', button('Reload', () => { panel.close(); row ? editDialog({row}) : load(); }));
        }
      } finally {
        submit.disabled = cancel.disabled = false;
        name.readOnly = choose.disabled = false;
      }
    };
  }

  return {open, clear, add: row => editDialog({row})};
}
