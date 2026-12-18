# Browser capability source

`upstream/browser.js` and `upstream/browserDeviceProfile.js` are unmodified files from
https://github.com/jellyfin/jellyfin-web/tree/fc3db856cbee0394e1b271d917a3c4a14c39bf95/src/scripts

The upstream license is retained in `upstream/LICENSE`. The small modules in
`upstream/settings/` supply this host's preferences, rather than importing Jellyfin
Web's account and application settings subsystem. `app.js` narrows output profiles
to the TS HLS output currently implemented by this host.

FilePicker 2.1.3 and hls.js 1.6.15 are pinned in package-lock.json. Browser rules must
be upgraded with the playback regression matrix, not silently fetched at runtime.
