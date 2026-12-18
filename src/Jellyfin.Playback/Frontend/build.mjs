import { build } from 'esbuild';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import fs from 'node:fs';
import * as sass from 'sass';

const here = path.dirname(fileURLToPath(import.meta.url));
await build({
  absWorkingDir: here,
  entryPoints: ['app.js'],
  outfile: '../wwwroot/app.js',
  bundle: true,
  format: 'esm',
  minify: true,
  legalComments: 'linked',
  loader: { '.html': 'text' },
  target: ['es2022']
});
fs.writeFileSync(path.join(here, '../wwwroot/videoosd.css'), sass.compile(path.join(here, 'upstream/videoosd.scss'), { style: 'compressed' }).css);
fs.copyFileSync(path.join(here, 'node_modules/@material-design-icons/font/material-icons.woff2'), path.join(here, '../wwwroot/material-icons.woff2'));
