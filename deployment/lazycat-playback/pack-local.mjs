// Fallback for developer-tool installations whose remote build container lacks FUSE.
// Preserve Podman's OCI bytes and validate every layer before creating the LPK.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { createHash } from 'node:crypto';
import { gunzipSync } from 'node:zlib';
import { createRequire } from 'node:module';
import { execFileSync } from 'node:child_process';

const [cliRoot, image = 'localhost/jellyfin-engine-dev:0.1.1'] = process.argv.slice(2);
if (!cliRoot) throw new Error('Usage: node pack-local.mjs /path/to/node_modules/@lazycatcloud/lzc-cli [podman-image]');
const require = createRequire(path.join(path.resolve(cliRoot), 'package.json'));
const yaml = require('js-yaml');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'jellyfin-lpk-'));
try {
  const inspect = JSON.parse(execFileSync('podman', ['image', 'inspect', image], { encoding: 'utf8' }))[0];
  const imageId = inspect.Id.startsWith('sha256:') ? inspect.Id : `sha256:${inspect.Id}`;
  const stage = path.join(work, 'package');
  fs.mkdirSync(stage);
  const images = path.join(stage, 'images');
  execFileSync('podman', ['save', '--format', 'oci-dir', '-o', images, image], { stdio: 'inherit' });
  const blob = descriptor => {
    const data = fs.readFileSync(path.join(images, 'blobs/sha256', descriptor.digest.split(':')[1]));
    if (`sha256:${createHash('sha256').update(data).digest('hex')}` !== descriptor.digest || data.length !== descriptor.size) throw new Error(`Invalid blob ${descriptor.digest}`);
    return data;
  };
  const index = JSON.parse(fs.readFileSync(path.join(images, 'index.json')));
  const imageManifest = JSON.parse(blob(index.manifests[0]));
  const config = JSON.parse(blob(imageManifest.config));
  if (imageManifest.config.digest !== imageId || config.rootfs.diff_ids.length !== imageManifest.layers.length) throw new Error('Image configuration mismatch');
  imageManifest.layers.forEach((layer, i) => {
    const bytes = blob(layer);
    const raw = layer.mediaType.endsWith('+gzip') ? gunzipSync(bytes) : bytes;
    if (`sha256:${createHash('sha256').update(raw).digest('hex')}` !== config.rootfs.diff_ids[i]) throw new Error(`Invalid layer diff_id ${i}`);
  });
  index.manifests[0].annotations = { 'org.opencontainers.image.ref.name': 'playback' };
  fs.writeFileSync(path.join(images, 'index.json'), JSON.stringify(index));
  const manifest = yaml.load(fs.readFileSync('lzc-manifest.yml', 'utf8'));
  manifest.services.playback.image = `embed:playback@${imageId}`;
  fs.writeFileSync(path.join(stage, 'manifest.yml'), yaml.dump(manifest));
  fs.copyFileSync('package.yml', path.join(stage, 'package.yml'));
  fs.copyFileSync('icon.png', path.join(stage, 'icon.png'));
  fs.writeFileSync(path.join(stage, 'images.lock'), yaml.dump({ version: 1, images: { playback: { image_id: imageId, upstream: '', layers: imageManifest.layers.map(l => ({ digest: l.digest, source: 'embed' })) } } }));
  const pkg = yaml.load(fs.readFileSync('package.yml', 'utf8'));
  fs.mkdirSync('dist', { recursive: true });
  const output = path.resolve('dist', `${pkg.package}-v${pkg.version}.lpk`);
  execFileSync('tar', ['--sort=name', '--mtime=2020-01-01', '--owner=0', '--group=0', '-cf', output, '-C', stage, '.'], { stdio: 'inherit' });
  console.log(output);
} finally { fs.rmSync(work, { recursive: true, force: true }); }
