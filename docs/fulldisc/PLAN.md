# Radarr Full-Disc Fork — `radarr-fulldisc`

## Context

The full-disc pipeline (Radarr grab → qbit VPN download → `disc-place.sh` reflink hook) works end-to-end, but Radarr is blind to the result: its importer keeps only the largest `.m2ts` of a BDMV, can't import ISOs, and `RescanMovie` ignores BDMV internals — so the hook unmonitors the movie and `hasFile` stays false. No tracking, no library-vs-release comparison.

**Goal:** fork Radarr so a full disc (BDMV folder, VIDEO_TS folder, or `.iso`) is ONE atomic importable item → a real `MovieFile` (`hasFile=true`, quality BR-DISK, folder size, internals never renamed), imported natively (CDH back ON, btrfs reflink, hook retires) and adopted by rescan (the two placed discs: TGM, Hobbit AUJ Ext).

This plan was produced from a 6-agent source sweep + architect/adversary design review of Radarr `develop` @ `c3f0654` (clone in session scratchpad `radarr-src/`; full reports in scratchpad `explore-*.md`, `design-*.md` — commit them as `docs/fulldisc/` in M0 so the knowledge survives).

## Settled decisions

- **Full native fork**; public GitHub fork of Radarr/Radarr → `hardstylejunkie/radarr-fulldisc`; work branch `fulldisc` off `develop`.
- **Shallow rebrand**: `BuildInfo.AppName` "Radarr", API v3, port 7878, version scheme 6.4.x ALL unchanged (Prowlarr/qbit compat). Only `Directory.Build.props:72-74` `<Product>`, instance name via env, `package_info` author/branch.
- **CI**: GitHub Actions → `ghcr.io/hardstylejunkie/radarr-fulldisc` (linux-musl-x64, LSIO alpine base). Watchtower must NOT auto-deploy it (see M4 tag strategy).
- **Upgrades (user choice: auto-upgrade ON), with two mandatory guardrails** from the adversarial review: (1) disc auto-upgrade requires a **configured recycle bin** (HealthCheck refuses otherwise — a bad build or bad score must never permanently eat a 90GB folder); (2) `UpgradeDiskSpecification` rejects auto-upgrade when the existing disc file's CF release-title would be garbage (SceneName AND OriginalFilePath null → score 0 → RSS would replace everything). Both toggles ship (`DiscAutoUpgrade` default ON, `UnmonitorImportedDiscs` default OFF) so the old manual-curation contract is one click away. *(Note: the adversary recommended the opposite defaults; user chose zero-touch — the guardrails make that safe.)*

## Core design (settled with source evidence)

**A disc MovieFile = `RelativePath` pointing at the disc payload node**: flat `"BDMV"` / `"VIDEO_TS"` (today's Emby-canonical layout, unchanged on disk), nested `"Release.Name/BDMV"` (adopt-only — never written: Emby's own docs require BDMV directly in the movie folder, so the "keep release folder" placement config is REJECTED), or the `.iso` filename. Plus:

- **Persisted `DiscType`** int enum on `MovieFiles` (`None=0, BlurayFolder=1, DvdFolder=2, Iso=3`) — migration **`[Migration(1000)]`** (NOT 243: upstream will eventually ship 243+ and FluentMigrator would silently skip one of the colliding pair on rebase).
- **Quality**: reuse `Quality.BRDISK` (id 22) / `Quality.DVDR` (id 23) only — a new quality id crashes `ManualImportController.cs:80`'s `.Single()`. New `IAugmentQuality` augmenter at `Confidence.MediaInfo`, **resolution forced to 1080** (`QualityFinder` has no (BLURAY,2160,BRDISK) entry → Unknown). ISO: BRDISK vs DVDR by name tokens then size heuristic (>10GB → BRDISK).
- **SceneName is load-bearing** (CF score derives from it): CDH imports get it via `SceneSource=true` → `SceneNameCalculator` (download client title); rescan adoption backfills from the movie's latest Grabbed history whose SourceTitle matches `BRDISKRegex` (both placed discs have history), falling back to `release-info.txt`; persisted in `ImportApprovedMovie`'s rescan branch too (upstream only writes it for new downloads).
- **Disc set**: delete/upgrade/recycle operate on `GetDiscSetPaths()` = payload + sibling allowlist `{CERTIFICATE, AUDIO_TS, release-info.txt}` (flat) / payload's parent folder (nested) / the file (ISO) — never posters/nfo/extras.
- **hasFile / SizeOnDisk / missing / cutoff are pure DB** — creating the row is sufficient. **MediaInfo stays null** (already first-class end-to-end; ffprobe never touches discs).
- **Byte-identity rule**: scan emission, `MediaFileTableCleanupService.Clean`, and import `RelativePath` all use the enumerated on-disk path verbatim (Linux `PathEqualityComparer` is case-sensitive; a constant `"BDMV"` literal vs on-disk `bdmv` would delete+re-add the row every rescan).
- Transfer: `DiskTransferService.TransferFolder` + Copy mode **already reflinks on btrfs** (FICLONE per file) — no new reflink code; discs force `TransferMode.Copy` (never hardlinks — inode-sharing with the seeding copy breaks on torrent delete).

## M0 — GitHub connection + repo (first working session)

Verified this session: git 2.45.2 (Entware), no `gh`/SSH; `~/.git-credentials` holds a **working fine-grained PAT for `hardstylejunkie`** (API HTTP 200).

1. Fork via `POST /repos/Radarr/Radarr/forks` with the stored token; on 403 → user forks in the web UI (one click). Rename fork to `radarr-fulldisc` (fork link survives).
2. Enable Actions on the fork; delete upstream's bot workflows (`.github/workflows/close_invalid_issues.yml` etc.).
3. Clone to `/volume1/projects/radarr-fulldisc` (`--filter=blob:none`), `upstream` remote → Radarr/Radarr, branch `fulldisc` off `develop`.
4. **Verify push** (PAT fallbacks, in order: add repo to the fine-grained PAT's list; classic PAT with `repo`+`workflow` — note a token without `workflow` scope cannot push `.github/workflows/*`; last resort plain repo + mirror push).
5. Commit `docs/fulldisc/` (design + exploration reports from scratchpad).

## M1 — detection + scan/rescan tracking (adopts the two placed discs)

Small commits, new-file-heavy for rebasability. All paths under `src/NzbDrone.Core/` unless noted.

| Patch | Files | Change |
|---|---|---|
| P1.1 | new `MediaFiles/DiscType.cs`, `MediaFiles/DiscPathService.cs` | `IDiscPathService` (DI) + pure-static helpers: `HasDiscPayloadName`, `IsUnderDiscPayload` (strict children incl. CERTIFICATE/AUDIO_TS), `GetDiscType` (marker files `index.bdmv`/`VIDEO_TS.IFO` required), `FindDiscPayloads` (derives roots from the already-enumerated file list; **skips dot-prefixed candidates**; preserves enumerated casing), `GetCompanionPaths`, `GetDiscSetPaths` |
| P1.2 | new `Datastore/Migration/1000_add_disctype_to_moviefiles.cs`; `MediaFiles/MovieFile.cs`; `Parser/Model/LocalMovie.cs` | `AddColumn("DiscType").AsInt32().NotNullable().WithDefaultValue(0)`; `DiscType` + `IsDiscFolder` on both models (no TableMapping change needed) |
| P1.3 | `MediaFiles/DiskScanService.cs` | `GetVideoFiles`: payload roots ∪ files-not-under-payload (feeds ALL three import surfaces); **child-suppression lives in `FilterPaths`** so it also covers the extras sweep at `:176-177`; size-refresh loop `:149-165`: `FolderExists→GetFolderSize` + per-file try/catch (today one bad path aborts whole-library scanning); `RemoveEmptyMovieFolder`: never prune inside disc roots (BDMV/META, JAR, AUXDATA are legitimately empty) |
| P1.4 | `MovieImport/ImportDecisionMaker.cs`, `MovieImport/Aggregation/AggregationService.cs`, `MovieImport/ImportApprovedMovie.cs` | set `LocalMovie.DiscType`; folder-size branches at the three `GetFileSize` sites; persist `movieFile.DiscType`; folder `Size` on the record |
| P1.5 | new `…/Augmenters/Quality/AugmentQualityFromDiscType.cs` | Order 6, `Confidence.MediaInfo`, BlurayFolder→(BLURAY,1080,BRDISK), DvdFolder→(DVD,480,REMUX)=DVD-R, ISO heuristic |
| P1.6 | `MovieImport/DetectSample.cs`, `MovieImport/Specifications/NotMultiPartSpecification.cs` | static disc-path early-accepts (folder path → ffprobe null → `Indeterminate` reject otherwise; `Disc N` names match multipart regex) |
| P1.7 | new `…/Aggregation/Aggregators/AggregateDiscSceneName.cs`; `ImportApprovedMovie.cs` rescan branch | history-backfilled SceneName on adoption (+ `release-info.txt` fallback); persist SceneName for discs on rescan imports |
| P1.8 | `MediaFiles/UpdateMovieFileService.cs`, `MediaFiles/MediaInfo/UpdateMediaInfoService.cs` | skip file-date and mediainfo retries for disc rows (tests prove `MediaFileTableCleanupService` needs NO change — cleanup works by byte-identity) |

**Tests** (NUnit+Moq, `CoreTest<T>` + mocked `IDiskProvider`, `.AsOsAgnostic()` — patterns in `ScanFixture.cs`, `MediaFileTableCleanupServiceFixture.cs`): new `DiscPathServiceFixture`, `AugmentQualityFromDiscTypeFixture`, migration fixture; extend DiskScanService/ImportDecisionMaker/ImportApprovedMovies/DetectSample/NotMultiPart/MediaFileTableCleanup fixtures. Critical cases: flat + nested + lowercase-`bdmv` + trailing-slash round-trip through `Clean` (no rescan flap); second-scan idempotence; BDMV-without-marker → None.

**M1 gate (live smoke):** fork against a **copy** of prod config (`cp -a /volume1/docker/radarr /volume1/docker/radarr-test`, port 7879, media ro); RescanMovie both discs → `hasFile=true`, BR-DISK, real folder size, SceneName = grab title, sane CF score; second rescan is a no-op; deleting the test-copy BDMV then rescanning removes the row.

## M2 — native CDH folder import

| Patch | Files | Change |
|---|---|---|
| P2.1 | `MediaFiles/MovieFileMovingService.cs`, `ImportApprovedMovie.cs` | Disc branch: destination `movie.Path/<payload leaf>` (bypass `BuildFilePath` — its `Ensure` throws on empty extension); force `TransferMode.Copy`; **atomic placement**: copy to dot-prefixed temp `.BDMV.importing~` (scan-invisible via `ExcludedSubFoldersRegex`) → `GetFolderSize` parity check → atomic `MoveFolder` rename → transfer companions (CERTIFICATE etc.) → only then DB Add. Skip `SetFilePermissions` file-mask (use folder perms — file mask strips the dir execute bit) and file-date. `copyOnly |= IsDiscFolder && downloadClientItem != null` (belt over qbit's `CanMoveFiles=false`-while-seeding, which already yields Copy) |
| P2.2 | `MediaFiles/DownloadedMovieImportService.cs` | candidate collapse inherited from P1.3 (one decision → largest-file dedupe becomes no-op); guard `IsFileLocked` for directories (uncaught `UnauthorizedAccessException` on Linux); Move-mode source cleanup untouched (forced copy never reaches it) |
| P2.3 | `DecisionEngine/Specifications/RawDiskSpecification.cs` + config plumbing (`ConfigService`/`IConfigService`/`MediaManagementConfigResource`/`MediaManagement.tsx`/`en.json`) | `ImportDiscReleases` toggle (default on): today it permanently rejects `Disc N…Bluray`/`full Bluray`/DVD-R5/9 titles and indexer-reported vob/iso/m2ts containers (= PTP-style full BDs) |
| P2.4 | `ImportApprovedMovie.cs:169-172` | **Skip `ExtraService.ImportMovie` for discs** — its recursive parent-folder walk would enumerate the entire qBit category dir (every seeding torrent) on each import |

**M2 gate:** CDH on, hook disabled for one grab (or fabricated `Release/BDMV` + injected torrent): queue → import; movie folder gains `BDMV/`+`CERTIFICATE/`; free-space delta ≈ 0 (reflink); torrent still seeding; history grab+import linked; file CF score matches release-name derivation.

## M3 — rename/delete/upgrade/manual-import/API/UI

| Patch | Files | Change |
|---|---|---|
| P3.1 | `MediaFiles/MovieFileMovingService.cs` (rename overload), `MediaFiles/RenameMovieFileService.cs` | `MoveMovieFile(movieFile, movie)` early-return for folder discs (single choke point, only 2 `IMoveMovieFiles` callers); filter discs from `GetPreviews` BEFORE `BuildFilePath` (else `/api/v3/rename` 500s) and from `RenameFiles`. ISO renames stay allowed. Movie-FOLDER rename/move already disc-safe (`MoveMovieService` uses `TransferFolder`) |
| P3.2 | `MediaFiles/RecycleBinProvider.cs`, `MediaFiles/UpgradeMediaFileService.cs`, `MediaFiles/MediaFileDeletionService.cs` | new `DeleteDiscSet(paths, movieFolderName)` recycling under `bin/<movie folder>/<timestamp>/` (today `DeleteFolder` flattens to `bin/BDMV` → second movie's disc MERGES into the first's); `UpgradeMediaFileService`: `FolderExists` branch → recycle disc set BEFORE placement (without this, upgrade leaves the old 90GB folder and `TransferFolder` MERGES new over old → corrupt hybrid disc — the single worst defect found); same branch in `DeleteMovieFile` (today API delete strands the folder) |
| P3.3 | `MovieImport/Manual/ManualImportService.cs`, `ManualImportItem.cs` | folder-size at the three `GetFileSize` sites that can see a folder; payload short-circuit in the folder branch; don't recurse INTO payloads in unknown-movie `ProcessFolder`; `DiscType` on the item + set it in `Execute` |
| P3.4 | `Radarr.Api.V3/MovieFiles/MovieFileResource.cs`, `Radarr.Api.V3/ManualImport/ManualImportResource.cs`, `en.json`; frontend `MovieFile/MovieFile.ts` (+missing `edition`), `InteractiveImport/InteractiveImport.ts`, `MovieFile/Editor/MovieFileEditorRow.js:116`, `InteractiveImport/Interactive/InteractiveImportRow.tsx:277`, `MovieFile/Editor/MediaInfo.tsx` | `discType` field + "Full Disc" badge in the two file tables + details-modal line (null mediainfo renders blank everywhere else already). Any new CSS class → update committed `.css.d.ts` or TS build fails |
| P3.5 | toggles + health | `UnmonitorImportedDiscs` (default OFF) — handler on `MovieFileImportedEvent`; `DiscAutoUpgrade` (default ON) — early Permanent reject in `UpgradeDiskSpecification` when off OR when existing disc's CF title would be garbage (force-grab still allowed, flows through the safe upgrade path); HealthCheck: disc handling + no recycle bin → warning; auto-upgrade + no recycle bin → refuse upgrades |

**M3 gate:** Organize preview empty for disc movie; UI delete → disc set in `bin/<movie>/<ts>/`; interactive import of `Release/BDMV` → one badged BR-DISK row, imports; force-grab better disc → old set recycled, new placed atomically.

## M4 — fork infrastructure

- **Rebrand**: `src/Directory.Build.props:72-74` only; compose env `Radarr__App__InstanceName`.
- **Update neuter** (no code needed): image writes `/app/radarr/package_info` (`UpdateMethod=docker`, `Branch=fulldisc`, `PackageVersion`, `PackageAuthor=hardstylejunkie`), binaries in `/app/radarr/bin` (literal `bin` name is load-bearing for `DeploymentInfoProvider`), delete `Radarr.Update`. Belt: point `RadarrCloudRequestBuilder.cs:16` `Services` URL at an unroutable host (only the update checker consumes it); compose env `Radarr__Update__Mechanism=Docker`, `Radarr__Update__Branch=fulldisc`, `Radarr__Update__Automatically=false`, **`Radarr__Log__AnalyticsEnabled=false`** (gates hardcoded Sentry DSNs — don't spam upstream's Sentry with fork traces).
- **CI** (new `.github/workflows/build.yml`, `Dockerfile`, `root/` s6 tree): setup-dotnet from `global.json` (8.0.421) + node 20.11.1/yarn; `RADARRVERSION=6.4.2.<run#> BUILD_SOURCEBRANCHNAME=fulldisc ./build.sh --backend -f net8.0 -r linux-musl-x64 && ./build.sh --frontend && ./build.sh --packages …`; chmod binaries (CI's job, build.sh doesn't); self-made tarball (`tar -C _artifacts/linux-musl-x64/net8.0 Radarr`); LSIO alpine base + `apk add icu-libs sqlite-libs libintl`; unit-test job as PR gate. **Tags: `:ci` + `:<version>` from CI; manual promote to `:stable` after smoke; NAS pins `:stable` with watchtower label-excluded** (never auto-deploy untested schema-touching builds). **Flip the GHCR package to public** (created private by default — NAS pull fails otherwise).

## M5 — NAS cutover

1. `docker compose stop radarr`; snapshot `cp -a /volume1/docker/radarr /volume1/docker/radarr.pre-fulldisc.$(date +%F)`; **record the current lsio image digest** as the pinned rollback target (upstream migrations are the real one-way step; the fork's own migration 1000 degrades gracefully — stock Radarr ignores the extra column and, verified, `Clean` deletes disc rows before the size loop reads them, so no crash on rollback).
2. Compose: image → `ghcr.io/hardstylejunkie/radarr-fulldisc:stable`; **identical `/config` + `/data` mounts** (a divergent mount silently degrades reflink to a full 90GB copy); recycle bin path under the same `/data` mount; add M4 env block; watchtower exclude label.
3. Verify `/api/v3/system/status`: `packageAuthor=hardstylejunkie`, `packageUpdateMechanism=docker`, `branch=fulldisc`; migration 1000 in logs.
4. Enable CDH; keep `RemoveCompletedDownloads` off; keep `AutoUnmonitorPreviouslyDownloadedMovies` off; set profile quality cutoff to BR-DISK (keeps Wanted/CutoffUnmet clean — that page is quality-only); configure recycle bin.
5. Rescan → both discs adopt (M1 assertions); check their CF scores are real before the first RSS cycle (R10).
6. One real grab with the hook still wired (hook aborts on non-empty folder — harmless double-place check), then disable `autorun_program` → hook retired.
7. Ops notes: cross-seed keeps its own category (a disc-categoried cross-seed torrent would trigger a pointless re-import); qbit_manage noHL rules must exclude disc categories (reflinks aren't hardlinks — noHL auto-delete would kill the seeding source); `SkipFreeSpaceCheckWhenImporting` if the volume ever runs tight (reflink imports consume ~0 but are size-checked).
8. Docs per CLAUDE.md: update `apps/radarr.md` (+ new fork section), `apps/qbittorrent.md` (hook retirement), CHANGELOG, memory.

## Dev loop (NAS, containers only)

```sh
SRC=/volume1/projects/radarr-fulldisc
docker run --rm -v $SRC:/src -w /src mcr.microsoft.com/dotnet/sdk:8.0 \
  dotnet test src/NzbDrone.Core.Test/Radarr.Core.Test.csproj \
  --filter "FullyQualifiedName~DiskScanServiceTests|FullyQualifiedName~ImportDecisionMaker|FullyQualifiedName~ImportApprovedMovies|FullyQualifiedName~MovieFileMovingService|FullyQualifiedName~UpgradeMediaFileService|FullyQualifiedName~DiscPathService|FullyQualifiedName~AugmentQualityFromDiscType|FullyQualifiedName~RawDiskSpecification|FullyQualifiedName~MediaFileTableCleanup|FullyQualifiedName~RenameMovieFileService" \
  --logger "console;verbosity=minimal"
docker run --rm -v $SRC:/src -w /src node:20.11.1 sh -c "yarn install --frozen-lockfile && yarn lint && yarn build"
```
Full images come from GitHub Actions, not the NAS.

## Verification (acceptance)

1. Unit suite green (new + extended fixtures above) — also the CI PR gate.
2. Test instance (copied db, port 7879): M1 gate passes end-to-end, including rescan-flap and rollback-to-stock checks.
3. M2 gate: native CDH disc import, reflink-proven, seeding untouched.
4. M3 gate: rename suppression, disc-set recycle delete, atomic upgrade, badges.
5. Cutover checklist (M5) complete; two adopted discs visible with real scores; first zero-touch native import on a fresh grab; hook disabled; docs updated.
