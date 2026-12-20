const batchSize = 24;
const folderIcon = '<svg aria-hidden="true" width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round"><path d="M3 6.5A1.5 1.5 0 0 1 4.5 5h4l2 2.5h9A1.5 1.5 0 0 1 21 9v8.5a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 17.5Z"/></svg>';
const plural = (n, word) => n.toLocaleString() + ' ' + word + (n === 1 ? '' : 's');

// The library as it lies on disk: the folders below the current one and the videos directly in it.
// A folder groups files. It is not a record and has no page of its own.
export function createFolders({api, prefix, host, tile, report}) {
  let library, path = '', shown = 0, generation = 0;

  function clear() {
    generation++;
    host.replaceChildren();
  }

  // Without a folder the current one is loaded again, with as many videos as before.
  async function open(next) {
    const refocus = host.contains(document.activeElement);
    clear();
    const request = generation, base = prefix();
    const restore = next === undefined && library === base ? shown : 0;
    if (library !== base) path = '';
    library = base;
    if (next !== undefined) path = next;
    shown = 0;
    host.innerHTML = `
      <nav class="folder-path" aria-label="Folder"></nav>
      <p class="directory-status" aria-live="polite">Loading folders…</p>
      <div class="directory-grid"></div>
      <div class="video-grid"></div>
      <button type="button" class="quiet directory-more" hidden>Load more videos</button>`;
    const trail = host.querySelector('.folder-path'), status = host.querySelector('.directory-status');
    const list = host.querySelector('.directory-grid'), grid = host.querySelector('.video-grid');
    const more = host.querySelector('.directory-more');
    const active = () => generation === request && prefix() === base;
    let folders = 0;

    const names = path ? path.split('/') : [];
    ['All folders', ...names].forEach((name, depth) => {
      const here = depth === names.length;
      const step = document.createElement(here ? 'strong' : 'button');
      step.textContent = name;
      if (!here) {
        step.type = 'button';
        step.className = 'quiet';
        step.onclick = () => open(names.slice(0, depth).join('/')).catch(error => report(error.message));
      }
      if (depth) {
        const slash = document.createElement('span');
        slash.setAttribute('aria-hidden', 'true');
        slash.textContent = '/';
        trail.append(slash);
      }
      trail.append(step);
    });

    function summary() {
      const parts = [];
      if (folders) parts.push(plural(folders, 'folder'));
      if (shown) parts.push(plural(shown, 'video') + ' shown');
      status.textContent = parts.join(' · ') || (path ? 'No videos in this folder.' : 'No videos in this library.');
    }

    async function videos(size) {
      more.hidden = true;
      const query = new URLSearchParams({directory: path, sort: 'title', direction: 'asc', offset: shown, limit: size + 1});
      const rows = await api(base + '/videos?' + query);
      if (!active()) return;
      const results = rows.slice(0, size);
      grid.append(...results.map(row => tile(row)));
      shown += results.length;
      more.hidden = rows.length <= size;
      summary();
    }
    more.onclick = () => videos(batchSize).catch(error => {
      if (!active()) return;
      more.hidden = false;
      report(error.message);
    });

    try {
      const listing = await api(base + '/directories?parent=' + encodeURIComponent(path));
      if (!active()) return;
      folders = listing.items.length;
      for (const row of listing.items) {
        const item = document.createElement('div'), button = document.createElement('button');
        item.className = 'directory-item';
        button.type = 'button';
        button.className = 'quiet directory-link';
        button.dataset.folder = row.path;
        const art = document.createElement('span'), name = document.createElement('strong'), count = document.createElement('small');
        art.className = 'directory-studio';
        art.innerHTML = folderIcon;
        name.textContent = row.name;
        count.textContent = plural(row.videoCount, 'video');
        button.append(art, name, count);
        button.onclick = () => open(row.path).catch(error => report(error.message));
        item.append(button);
        list.append(item);
      }
      await videos(Math.min(Math.max(restore, batchSize), 499));
      if (refocus && active()) host.querySelector('button')?.focus({preventScroll: true});
    } catch (error) {
      if (active()) status.textContent = error.message;
    }
  }
  return {open, clear};
}
