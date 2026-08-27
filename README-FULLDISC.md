# radarr-fulldisc

A [Radarr](https://github.com/Radarr/Radarr) fork with **native full-disc support**:
a BDMV folder, VIDEO_TS folder, or ISO is one atomic, tracked movie file.

## What's different from upstream

- A disc payload (`BDMV/`, `VIDEO_TS/`, `.iso`) imports as **one MovieFile**
  (`hasFile=true`, quality BR-DISK / DVD-R, size = folder size). Upstream would
  import only the largest `.m2ts` and lose the menus.
- **Disc internals are never renamed** — playlists reference streams by number.
  Rename/Organize skips disc structures entirely; movie-folder renames stay safe.
- **Completed Download Handling works for discs**: the payload is copied as one
  unit (btrfs reflink when available — instant, zero extra space, the torrent
  keeps seeding an untouched source), staged through a scan-invisible dot-folder
  and atomically renamed into place, with `CERTIFICATE`/`AUDIO_TS` companions.
- **Library rescan adopts already-placed discs** (`Movie (Year)/BDMV/`), backfilling
  the release name from grab history so custom-format scoring keeps working.
- Delete/upgrade recycle the whole disc set under `<bin>/<movie>/<timestamp>/`;
  upgrades recycle the old disc before placing the new one.
- Settings (Media Management): `Import Disc Releases`, `Automatic Disc Upgrades`
  (requires a configured Recycle Bin), `Unmonitor Imported Discs`.
- Self-update is neutered (`package_info` + unroutable update endpoint) — updates
  come from this repo's CI images only.

Everything else — AppName, API v3, port 7878, version scheme — matches upstream,
so Prowlarr, download clients and existing tooling keep working unchanged.

## Images

CI pushes `ghcr.io/hardstylejunkie/radarr-fulldisc:ci` and `:<version>` on every
push to `fulldisc`; the `promote` workflow tags a smoke-tested version as
`:stable`, which is what production compose should pin.

Design docs and the full implementation plan live in [`docs/fulldisc/`](docs/fulldisc/).
