// Generate immutable asset URLs in the published HTML, keeping legacy URLs available.
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { basename, extname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const source = fileURLToPath(new URL('../src/Pacanido/wwwroot/', import.meta.url));
const output = fileURLToPath(new URL('dist/', import.meta.url));
mkdirSync(join(output, 'assets'), { recursive: true });
copyFileSync(new URL('node_modules/media-chrome/LICENSE', import.meta.url), join(output, 'assets', 'media-chrome-license.txt'));

function versionAsset(attribute, name) {
  const bytes = readFileSync(join(['admin.js','player.js'].includes(name) ? output : source, name));
  const hash = createHash('sha256').update(bytes).digest('hex').slice(0, 24);
  const ext = extname(name);
  const path = 'assets/' + basename(name, ext) + '.' + hash + ext;
  writeFileSync(join(output, path), bytes);
  return attribute.replace('/' + name, '/' + path);
}

// Code-split chunks already carry a content hash and are imported relative to player.js.
for (const chunk of readdirSync(output).filter(name => /^chunk-.*\.js$/.test(name)))
  writeFileSync(join(output, 'assets', chunk), readFileSync(join(output, chunk)));

for (const page of readdirSync(source).filter(name => name.endsWith('.html'))) {
  const html = readFileSync(join(source, page), 'utf8');
  const published = html.replace(/(?:href|src)="\/([\w.-]+\.(?:js|css))"/g, versionAsset);
  writeFileSync(join(output, page), published);
}
