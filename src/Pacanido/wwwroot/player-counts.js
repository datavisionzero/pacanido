const filmIcon = `<svg aria-hidden="true" viewBox="0 0 24 24">
  <rect x="2" y="3" width="20" height="18" rx="2"/>
  <path d="M7 3v18M17 3v18M2 9h5m10 0h5M2 15h5m10 0h5M7 12h10"/>
</svg>`;

export const personalPlayIcon = `<svg aria-hidden="true" viewBox="0 0 24 24">
  <circle cx="9" cy="7" r="4"/>
  <path d="M2 21v-1a6 6 0 0 1 6-6h2q1 0 2 .35"/>
  <path d="M15.5 11.5 22 16l-6.5 4.5Z" fill="currentColor"/>
</svg>`;

export function mediaCounts({videoCount, playCount}) {
  const line = document.createElement('small');
  line.className = 'media-counts';
  function add(icon, count, label) {
    const item = document.createElement('span');
    const number = count.toLocaleString();
    item.title = number + ' ' + label;
    item.innerHTML = icon;
    const suffix = document.createElement('span');
    suffix.className = 'sr-only';
    suffix.textContent = ' ' + label;
    item.append(number, suffix);
    line.append(item);
  }
  if (videoCount != null) add(filmIcon, videoCount, videoCount === 1 ? 'video' : 'videos');
  add(personalPlayIcon, playCount, playCount === 1 ? 'play by you' : 'plays by you');
  return line;
}
