# Browser capability source

`upstream/video-osd.html` is the unmodified Jellyfin Web
`src/apps/legacy/controllers/playback/video/index.html` template from the same commit.
`upstream/videoosd.scss` and `_mixins.scss` are the corresponding unmodified styles.
`video-osd.js` adapts this OSD to our authorized playback sessions, full runtime and
absolute position. `player-host.css` supplies the embedded host layout and icon font.
The complete Jellyfin playback manager/plugin is not transplanted: it depends on
Jellyfin accounts, library APIs, plugin routing, websocket sessions and global UI.
Those dependencies are not emulated with fake success responses.

The host's action sheets follow Jellyfin's separate audio/subtitle selection and
player settings menu structure. These are host implementations, not the complete
upstream actionSheet module. Supported settings are quality, speed, aspect mode
and playback information. Unimplemented subtitle modes are disabled.

`upstream/browser.js` and `upstream/browserDeviceProfile.js` are unmodified files from
https://github.com/jellyfin/jellyfin-web/tree/fc3db856cbee0394e1b271d917a3c4a14c39bf95/src/scripts

The upstream license is retained in `upstream/LICENSE`. The small modules in
`upstream/settings/` supply this host's preferences, rather than importing Jellyfin
Web's account and application settings subsystem. `app.js` narrows output profiles
to the TS HLS output currently implemented by this host.

FilePicker 2.1.3 and hls.js 1.6.15 are pinned in package-lock.json. Browser rules must
be upgraded with the playback regression matrix, not silently fetched at runtime.
