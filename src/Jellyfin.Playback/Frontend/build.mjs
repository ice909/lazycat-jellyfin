import { build } from 'esbuild';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const here = path.dirname(fileURLToPath(import.meta.url));
await build({
  absWorkingDir: here,
  entryPoints: ['app.js'],
  outfile: '../wwwroot/app.js',
  bundle: true,
  format: 'esm',
  minify: true,
  legalComments: 'linked',
  target: ['es2022']
});
