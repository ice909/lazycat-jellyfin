// Build an updated LPK by replacing only the /app layer on top of a verified base LPK
// containing the exact .NET 10 runtime + jellyfin-ffmpeg7 base OCI layers.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { createHash } from 'node:crypto';
import { gunzipSync, gzipSync } from 'node:zlib';
import { createRequire } from 'node:module';
import { execFileSync } from 'node:child_process';

const [cliRoot, baseLpkArg, publishedAppDir] = process.argv.slice(2);
if (!cliRoot || !baseLpkArg || !publishedAppDir) {
  throw new Error('Usage: node pack-from-base.mjs /path/to/node_modules/@lazycatcloud/lzc-cli /path/to/base.lpk /path/to/published-app-dir');
}

const require = createRequire(path.join(path.resolve(cliRoot), 'package.json'));
const yaml = require('js-yaml');
const baseLpk = path.resolve(baseLpkArg);
const appDir = path.resolve(publishedAppDir);
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'jellyfin-lpk-base-'));

const sha256 = data => `sha256:${createHash('sha256').update(data).digest('hex')}`;

try {
  const stage = path.join(work, 'package');
  fs.mkdirSync(stage);
  execFileSync('tar', ['-xf', baseLpk, '-C', stage], { stdio: 'inherit' });

  const images = path.join(stage, 'images');
  const blobsDir = path.join(images, 'blobs', 'sha256');
  const readBlob = descriptor => {
    const file = path.join(blobsDir, descriptor.digest.split(':')[1]);
    const data = fs.readFileSync(file);
    if (sha256(data) !== descriptor.digest || data.length !== descriptor.size) {
      throw new Error(`Invalid base blob ${descriptor.digest}`);
    }
    return data;
  };

  const index = JSON.parse(fs.readFileSync(path.join(images, 'index.json'), 'utf8'));
  const oldManifestDesc = index.manifests[0];
  const imageManifest = JSON.parse(readBlob(oldManifestDesc).toString('utf8'));
  const oldConfigDesc = imageManifest.config;
  const config = JSON.parse(readBlob(oldConfigDesc).toString('utf8'));
  const oldAppLayerDesc = imageManifest.layers[imageManifest.layers.length - 1];

  // Build deterministic uncompressed tar of `app/...` owned by 0:0, then gzip.
  const layerRoot = path.join(work, 'layer-root');
  fs.mkdirSync(layerRoot);
  fs.cpSync(appDir, path.join(layerRoot, 'app'), { recursive: true });
  const rawTarPath = path.join(work, 'app-layer.tar');
  execFileSync('tar', ['--sort=name', '--mtime=2026-12-31 00:00:00Z', '--owner=0', '--group=0', '-cf', rawTarPath, '-C', layerRoot, 'app'], { stdio: 'inherit' });
  const rawTar = fs.readFileSync(rawTarPath);
  const diffId = sha256(rawTar);
  const gzTar = gzipSync(rawTar, { level: 6 });
  const layerDigest = sha256(gzTar);

  // Remove old app layer, old config, old manifest blobs and write new ones.
  for (const old of [oldAppLayerDesc, oldConfigDesc, oldManifestDesc]) {
    const p = path.join(blobsDir, old.digest.split(':')[1]);
    if (fs.existsSync(p)) fs.unlinkSync(p);
  }
  fs.writeFileSync(path.join(blobsDir, layerDigest.split(':')[1]), gzTar);

  // Update OCI image config.
  config.created = new Date().toISOString();
  config.rootfs.diff_ids[config.rootfs.diff_ids.length - 1] = diffId;
  const configBytes = Buffer.from(JSON.stringify(config));
  const imageId = sha256(configBytes);
  fs.writeFileSync(path.join(blobsDir, imageId.split(':')[1]), configBytes);

  // Update OCI image manifest.
  imageManifest.config = {
    mediaType: oldConfigDesc.mediaType,
    digest: imageId,
    size: configBytes.length
  };
  imageManifest.layers[imageManifest.layers.length - 1] = {
    mediaType: oldAppLayerDesc.mediaType,
    digest: layerDigest,
    size: gzTar.length
  };
  const manifestBytes = Buffer.from(JSON.stringify(imageManifest));
  const manifestDigest = sha256(manifestBytes);
  fs.writeFileSync(path.join(blobsDir, manifestDigest.split(':')[1]), manifestBytes);

  // Validate EVERY layer hash and uncompressed diff_id (same strict verification as pack-local.mjs).
  if (config.rootfs.diff_ids.length !== imageManifest.layers.length) {
    throw new Error('Image configuration layer count mismatch');
  }
  imageManifest.layers.forEach((layer, i) => {
    const bytes = readBlob(layer);
    const raw = layer.mediaType.endsWith('+gzip') ? gunzipSync(bytes) : bytes;
    if (sha256(raw) !== config.rootfs.diff_ids[i]) {
      throw new Error(`Invalid layer diff_id at index ${i}`);
    }
  });

  // Update index.json, manifest.yml, package.yml, icon.png, images.lock.
  index.manifests[0] = {
    mediaType: oldManifestDesc.mediaType,
    digest: manifestDigest,
    size: manifestBytes.length,
    annotations: { 'org.opencontainers.image.ref.name': 'playback' }
  };
  fs.writeFileSync(path.join(images, 'index.json'), JSON.stringify(index));

  const manifest = yaml.load(fs.readFileSync('lzc-manifest.yml', 'utf8'));
  manifest.services.playback.image = `embed:playback@${imageId}`;
  fs.writeFileSync(path.join(stage, 'manifest.yml'), yaml.dump(manifest));
  fs.copyFileSync('package.yml', path.join(stage, 'package.yml'));
  fs.copyFileSync('icon.png', path.join(stage, 'icon.png'));
  fs.writeFileSync(path.join(stage, 'images.lock'), yaml.dump({
    version: 1,
    images: {
      playback: {
        image_id: imageId,
        upstream: '',
        layers: imageManifest.layers.map(l => ({ digest: l.digest, source: 'embed' }))
      }
    }
  }));

  const pkg = yaml.load(fs.readFileSync('package.yml', 'utf8'));
  fs.mkdirSync('dist', { recursive: true });
  const output = path.resolve('dist', `${pkg.package}-v${pkg.version}.lpk`);
  execFileSync('tar', ['--sort=name', '--mtime=2020-01-01', '--owner=0', '--group=0', '-cf', output, '-C', stage, '.'], { stdio: 'inherit' });
  console.log(output);
} finally {
  fs.rmSync(work, { recursive: true, force: true });
}
