const pageSize = 48;

function count(n, label) {
  return n.toLocaleString() + ' ' + label + (n === 1 ? '' : 's');
}

export function createDirectories({api, prefix, host, navigate, image, report}) {
  let library, views, generation = 0, searchTimer;
  const saving = new Set();

  function clear() {
    generation++;
    clearTimeout(searchTimer);
    host.replaceChildren();
  }

  async function open(kind, {favorites} = {}) {
    clear();
    const base = prefix();
    if (library !== base) {
      library = base;
      views = {};
    }
    const studios = kind === 'studios';
    const state = views[kind] ??= {search: '', sort: 'playCount', filtered: false};
    if (!studios && favorites !== undefined) {
      state.filtered = favorites;
      state.search = '';
      state.selected = null;
    }
    const path = base + '/records/' + kind;
    host.innerHTML = `
      <div class="directory-tools">
        <input type="search" autocomplete="off" placeholder="Search ${kind}…" aria-label="Search ${kind}">
        ${studios ? `<select aria-label="Sort studios">
          <option value="playCount">Most played by you</option>
          <option value="videoCount">Most videos</option>
          <option value="name">Name A–Z</option>
        </select>` : ''}
        <button type="button" class="quiet directory-filter">${studios ? 'Played by you' : 'Favorites only'}</button>
      </div>
      <p class="directory-status" aria-live="polite"></p>
      <div class="directory-grid"></div>
      <button type="button" class="quiet directory-more" hidden>Load more ${kind}</button>`;
    const search = host.querySelector('input'), sort = host.querySelector('select');
    const filter = host.querySelector('.directory-filter'), grid = host.querySelector('.directory-grid');
    const status = host.querySelector('.directory-status'), more = host.querySelector('.directory-more');
    search.value = state.search;
    if (sort) sort.value = state.sort;
    filter.setAttribute('aria-pressed', state.filtered);

    let offset = 0, favoriteIds, selected;
    const active = request => generation === request && prefix() === base;
    // The records endpoint can filter on favorites, but does not include feedback
    // in the records. Fetch IDs in batches, never one feedback request per person.
    async function readFavorites(request) {
      const ids = new Set();
      for (let start = 0; ; start += 500) {
        const rows = await api(path + '?favorite=true&limit=500&offset=' + start);
        if (!active(request)) return;
        for (const row of rows) ids.add(row.id);
        if (rows.length < 500) return ids;
      }
    }

    function favoriteButton(row, request) {
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'quiet directory-favorite';
      button.setAttribute('aria-label', 'Favorite ' + row.name);
      button.innerHTML = '<svg aria-hidden="true" width="21" height="21" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linejoin="round"><path d="M12 21 3.4 12.4C-1.6 7.4 5.2-.3 10.6 5.1L12 6.5l1.4-1.4C18.8-.3 25.6 7.4 20.6 12.4Z"/></svg>';
      function update(favorite) {
        button.setAttribute('aria-pressed', favorite);
        button.title = favorite ? 'Remove from favorites' : 'Add to favorites';
      }
      update(state.filtered || favoriteIds.has(row.id));
      button.onclick = async () => {
        button.disabled = true;
        const favorite = button.getAttribute('aria-pressed') !== 'true';
        const save = api(base + '/people/' + encodeURIComponent(row.id) + '/feedback', 'PATCH', {favorite});
        saving.add(save);
        try {
          const result = await save;
          if (favoriteIds) {
            if (result.favorite) favoriteIds.add(row.id);
            else favoriteIds.delete(row.id);
          }
          if (!active(request)) return;
          update(result.favorite);
          if (state.filtered && !result.favorite) {
            const item = button.parentElement;
            const next = item.nextElementSibling || item.previousElementSibling;
            item.remove();
            offset--;
            if (!grid.childElementCount && !more.hidden) {
              filter.focus();
              refresh();
              return;
            }
            showCount();
            (next?.querySelector('.directory-favorite') || (more.hidden ? filter : more)).focus();
          }
        } catch (error) {
          if (active(request)) report(error.message);
        } finally {
          saving.delete(save);
          button.disabled = false;
        }
      };
      return button;
    }

    function render(row, request) {
      const item = document.createElement('div'), button = document.createElement('button');
      item.className = 'directory-item';
      button.type = 'button';
      button.className = 'quiet directory-link';
      button.dataset.recordId = row.id;
      const art = document.createElement('span'), name = document.createElement('strong');
      art.className = studios ? 'directory-studio' : 'directory-person';
      art.setAttribute('aria-hidden', 'true');
      art.textContent = row.name.split(/\s+/).slice(0, 2).map(word => [...word][0]).join('').toLocaleUpperCase();
      name.textContent = row.name;
      button.append(art, name);
      if (studios) {
        const stats = document.createElement('small');
        stats.textContent = count(row.videoCount, 'video') + ' · ' + count(row.playCount, 'play') + ' by you';
        button.append(stats);
      }
      button.onclick = async () => {
        state.selected = {id: row.id, shown: grid.childElementCount};
        try {
          await navigate({[studios ? 'studioId' : 'personId']: row.id}, row.name);
        } catch (error) {
          report(error.message);
        }
      };
      if (row.id === state.selected?.id) selected = button;
      item.append(button);
      if (!studios) item.append(favoriteButton(row, request));
      grid.append(item);
      if (row.portraitId) image(art, base + '/previews/' + encodeURIComponent(row.portraitId) + '?size=320');
    }

    function showCount() {
      const n = grid.childElementCount;
      status.textContent = n ? n + ' ' + (n === 1 ? (studios ? 'studio' : 'person') : kind) + ' shown'
        : state.search || state.filtered ? 'No matching ' + kind + '.' : 'No ' + kind + ' in this library.';
    }

    async function load(request, size = pageSize) {
      more.hidden = true;
      status.textContent = 'Loading ' + kind + '…';
      const params = new URLSearchParams({search: state.search.trim()});
      if (studios) {
        params.set('include', 'studioStats');
        params.set('sort', state.sort);
      } else if (state.filtered) params.set('favorite', 'true');
      try {
        if (!studios && saving.size) {
          favoriteIds = undefined;
          await Promise.allSettled(saving);
        }
        if (!active(request)) return;
        if (!studios && !state.filtered && !favoriteIds) {
          const ids = await readFavorites(request);
          if (!active(request)) return;
          favoriteIds = ids;
        }
        // A removal would shift the offset of a pending favorites page.
        if (!studios && state.filtered) {
          for (const button of grid.querySelectorAll('.directory-favorite')) button.disabled = true;
        }
        // Played-only is a client filter. Keep scanning past empty pages and
        // retain the raw server offset, including rows skipped by that filter.
        const played = studios && state.filtered;
        const rows = [];
        let start = offset;
        scan: while (true) {
          const limit = played && state.sort !== 'playCount' ? 500 : Math.min(size - rows.length + 1, 500);
          params.set('offset', start);
          params.set('limit', limit);
          const page = await api(path + '?' + params);
          if (!active(request)) return;
          for (const row of page) {
            if (played && row.playCount === 0) {
              if (state.sort === 'playCount') break scan;
            } else {
              if (rows.length === size) {
                more.hidden = false;
                break scan;
              }
              rows.push(row);
            }
            start++;
          }
          if (page.length < limit) break;
        }
        offset = start;
        for (const row of rows) render(row, request);
        showCount();
        if (selected) {
          selected.focus();
          selected = null;
        }
        state.selected = null;
      } catch (error) {
        if (!active(request)) return;
        status.textContent = error.message;
        more.hidden = false;
      } finally {
        if (active(request) && !studios && state.filtered) {
          for (const button of grid.querySelectorAll('.directory-favorite')) button.disabled = false;
        }
      }
    }

    function refresh(delay = 0) {
      const request = ++generation;
      clearTimeout(searchTimer);
      state.selected = null;
      offset = 0;
      grid.replaceChildren();
      more.hidden = true;
      status.textContent = 'Loading ' + kind + '…';
      searchTimer = setTimeout(() => load(request), delay);
    }
    search.oninput = () => { state.search = search.value; refresh(200); };
    if (sort) sort.onchange = () => { state.sort = sort.value; refresh(); };
    filter.onclick = () => {
      state.filtered = !state.filtered;
      filter.setAttribute('aria-pressed', state.filtered);
      favoriteIds = undefined;
      refresh();
    };
    more.onclick = () => load(generation);
    await load(generation, state.selected?.shown ?? pageSize);
  }

  return {open, clear};
}
