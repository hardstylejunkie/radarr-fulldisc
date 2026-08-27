All load-bearing call sites are now verified against source. Here is the implementation plan.

---

# radarr-fulldisc — Implementation Plan (patch series)

Source tree referenced below as `$SRC` = `/volume1/.@plugins/AppCentral/entware/opt/tmp/claude-1000/-volume1-projects-homelab/d751d8ee-1cc9-4b4f-9291-9539dcc70d01/scratchpad/radarr-src` (Radarr develop @ c3f0654). Line anchors verified in this session unless marked (report).

## 0. The settled design decision: what a disc MovieFile IS

**Decision: the tracked unit is the disc payload — `RelativePath` points at the `BDMV` or `VIDEO_TS` folder (or the `.iso` file) relative to `Movie.Path`, at whatever depth it sits.** Flat layout stores `RelativePath = "BDMV"`; a nested disc found on disk stores `RelativePath = "Release.Name/BDMV"`. This is option (a) generalized so it subsumes option (c)'s read side with a single representation. Placement (write side) stays **flat-only by default**; a `KeepReleaseFolder` placement config is an optional late patch (P3.5).

Evidence that settles it:

1. **Option (b) (`RelativePath="."`) is dead on arrival**, confirmed beyond explore-2's reasons: `MediaFileDeletionService.Handle(MovieFileDeletedEvent)` (`$SRC/src/NzbDrone.Core/MediaFiles/MediaFileDeletionService.cs:130-154`) walks `message.MovieFile.Path.GetParentPath()` upward — with Path == movie folder it starts at the **root folder** and `RemoveEmptySubfolders` there. Also `ImportApprovedMovie.cs:140` (`RelativePath = movie.Path.GetRelativePath(path)`) and `GetFilesWithRelativePath` dedupe both assume a non-empty relative path.
2. **The parser already handles the payload-folder path.** `Parser.ParseMoviePath` (`$SRC/src/NzbDrone.Core/Parser/Parser.cs:152-171`) falls back to `fileInfo.Directory.Name + fileInfo.Name`: for `…/Movie (2022) {tmdb-361743}/BDMV` it parses `"Movie (2022) {tmdb-361743} BDMV"` — a valid title+year — and for nested `…/Release.Name-GRP/BDMV` it parses the **release name**. Explore-5's "parser never walks up" applies to `BDMV/STREAM/00000.m2ts` (parent=STREAM), not to the payload root itself. So `AugmentingFailedException` (`AggregationService.cs:45-53`) never fires for a payload-root candidate — and since a folder path has no extension, `isMediaFile` is false there anyway (double-safe).
3. **Cleanup needs no special case.** If scan emission (P1.3) emits the payload path from the same enumeration, `MediaFileTableCleanupService.Clean` (`$SRC/src/NzbDrone.Core/MediaFiles/MediaFileTableCleanupService.cs:36-48`) compares `Path.Combine(movie.Path, "BDMV")` against a list that contains exactly that string — the row survives rescans with zero changes, and is still correctly deleted when the payload vanishes from disk.
4. **CF scoring is solved by SceneName, with three independent nets**: (i) CDH imports get SceneName from `SceneNameCalculator.GetSceneName` (`$SRC/src/NzbDrone.Core/MediaFiles/MovieImport/SceneNameCalculator.cs:15-18` returns the download client release title when it is the only video item — true for a collapsed disc); (ii) `OriginalFilePath` (fallback #2 in `CustomFormatCalculationService.cs:179-193`) comes out as `"Release.Name-GRP/BDMV"` via `GetOriginalFilePath` (`ImportApprovedMovie.cs:211-229`, OutputPath-relative) — contains the release tokens; (iii) rescan-adoption gets SceneName from grab history (new aggregator, P1.7), and it is user-editable afterward via `PUT /api/v3/moviefile` (`$SRC/src/Radarr.Api.V3/MovieFiles/MovieFileController.cs:99-102`, gated by `SceneChecker.IsSceneTitle`).
5. **Delete/upgrade granularity is right**: recycling `BDMV` + a fixed companion allowlist (`CERTIFICATE`, `AUDIO_TS`, `release-info.txt`) preserves posters/subtitles/extras sitting in the movie folder. Recycling "the movie folder" would destroy Emby artwork; recycling only BDMV would strand CERTIFICATE.
6. **Emby**: flat `Movie/BDMV` is the user's canonical layout and Emby's native BD-rip form; the fork never *writes* nested unless the P3.5 config is enabled, but *adopts* nested discs it finds (a rebase-cheap freebie of the uniform representation).
7. **ISO** is just a file: everything upstream (size, rename, existence checks, recycle) already works; it only needs `DiscType.Iso` for quality forcing and the UI badge. ISO renames stay allowed (single file, Emby-safe); folder discs are rename-blocked.

`DiscType` enum (persisted int): `None=0, BlurayFolder=1, DvdFolder=2, Iso=3`. `LocalMovie` and `MovieFile` both carry it; `IsDiscFolder => DiscType is BlurayFolder or DvdFolder`.

One documented edge: `AggregateQuality.cs:61-65` lets a *numerically higher* modifier win outright, so a release folder literally containing "REMUX" would override `Modifier.BRDISK`(4) with `REMUX`(5) → Remux-1080p. Real disc release names never carry REMUX (upstream's own `BRDISKRegex` negative-lookahead excludes it); accept and note in the augmenter's doc comment.

---

## Milestone M1 — core detection + scan/rescan tracking (adopt the two placed discs)

### P1.1 — `DiscType` enum + `DiscPathService` (new files only)
Files (new):
- `src/NzbDrone.Core/MediaFiles/DiscType.cs`
- `src/NzbDrone.Core/MediaFiles/DiscPathService.cs`

`DiscPathService` = injectable `IDiscPathService` (auto-registered by Radarr's assembly-scan DI) wrapping `IDiskProvider`, plus **pure static** helpers so `FilterPaths`/`DetectSample` need no DI change:
- static `bool HasDiscPayloadName(string path)` — leaf name equals `BDMV`/`VIDEO_TS` (OrdinalIgnoreCase).
- static `bool IsUnderDiscPayload(string basePath, string path)` — relative path contains a `BDMV/`, `VIDEO_TS/`, `CERTIFICATE/`, or `AUDIO_TS/` segment with a trailing separator (strict children only; the payload root itself must survive).
- `DiscType GetDiscType(string path)` — `.iso`/`.img` file → `Iso`; dir leaf `BDMV` with `index.bdmv` present (case-insensitive check) → `BlurayFolder`; dir leaf `VIDEO_TS` with `VIDEO_TS.IFO` → `DvdFolder`; else `None`.
- `List<string> FindDiscPayloads(IEnumerable<string> allFiles)` — derives payload roots from an already-enumerated file list (any path containing a `BDMV|VIDEO_TS` segment → candidate root = prefix through that segment; validate marker file). No extra directory walk.
- `IEnumerable<(string path, bool isFolder)> GetCompanionPaths(string payloadPath)` — existing sibling `CERTIFICATE`, `AUDIO_TS` dirs and `release-info.txt` file.

Verification: new `DiscPathServiceFixture.cs` under `src/NzbDrone.Core.Test/MediaFiles/` (pattern: `CoreTest<DiscPathService>` + `Mocker.GetMock<IDiskProvider>()`, as in `MediaFileTableCleanupServiceFixture.cs:15-30`). Cases: flat BDMV, nested BDMV, VIDEO_TS, BDMV without index.bdmv (→None), `Behind the Scenes/BDMV` name-only child suppression, `.iso`.

### P1.2 — persistence: migration 243 + model properties
Files:
- new `src/NzbDrone.Core/Datastore/Migration/243_add_disctype_to_moviefiles.cs` — `[Migration(243)]`, `Alter.Table("MovieFiles").AddColumn("DiscType").AsInt32().NotNullable().WithDefaultValue(0)` (precedent: `165_add_indexer_flags.cs`, per explore-2; highest existing is 242).
- `src/NzbDrone.Core/MediaFiles/MovieFile.cs:14-28` — add `public DiscType DiscType { get; set; }` + `public bool IsDiscFolder =>` helper. No `TableMapping` change (reflection persists it; only `Path` is `.Ignore`d at `TableMapping.cs:113-114`).
- `src/NzbDrone.Core/Parser/Model/LocalMovie.cs:19-45` — add `DiscType` + `IsDiscFolder`.

Verification: migration fixture under `src/NzbDrone.Core.Test/Datastore/Migration/` (copy the shape of an existing add-column fixture); assert default 0 on pre-existing rows.

### P1.3 — scan enumeration: emit payload roots, suppress children
File: `src/NzbDrone.Core/MediaFiles/DiskScanService.cs`
- `GetVideoFiles` (:195-208): keep the raw `_diskProvider.GetFiles` list; call `_discPathService.FindDiscPayloads(filesOnDisk)`; result = payload roots ∪ (extension-filtered files not under a payload). This one change feeds **all three** import surfaces, because `DownloadedMovieImportService.ProcessFolder` (verified at the `FilterPaths(GetVideoFiles(...))` call), `ManualImportService.GetMediaFiles(movieId)` (:83) and its `ProcessFolder` known-movie branch all funnel through `GetVideoFiles`/`FilterPaths`.
- `FilterPaths` (:225-239): add `.Where(path => !DiscPathService.IsUnderDiscPayload(basePath, path))` — static, name-segment only. This also keeps disc internals out of `possibleExtraFiles` (`Scan` non-video pass) and out of `ManualImportService`'s `GetDirectories` recursion list.
- `Scan` size-refresh loop (verified: `var fileSize = _diskProvider.GetFileSize(path)` inside `foreach (var file in movieFiles)`): branch `file.IsDiscFolder ? _diskProvider.GetFolderSize(path) : _diskProvider.GetFileSize(path)`, and wrap the loop body in try/catch (today one bad path aborts the whole scan).
- `RemoveEmptyMovieFolder` (verified, calls `RemoveEmptySubfolders(path)` when `DeleteEmptyFolders`): skip `RemoveEmptySubfolders` when the folder contains a disc payload — genuine BDMVs legally contain empty dirs (`META`, `AUXDATA`, `BDJO`) that must not be pruned.

Verification: new `DiscScanFixture.cs` in `src/NzbDrone.Core.Test/MediaFiles/DiskScanServiceTests/` (pattern from `ScanFixture.cs:20-80`: mock `IDiskProvider.GetFiles` with a fabricated flat-BDMV file list). Assert: exactly one candidate `= movie.Path/BDMV`; no `.m2ts` children; `MediaFileTableCleanupService.Clean` receives the payload path; second-scan idempotence (existing MovieFile with `RelativePath=BDMV` → `FilterExistingFiles` drops the candidate → `GetImportDecisions` called with empty list).

### P1.4 — size branches on the decision path
Files:
- `src/NzbDrone.Core/MediaFiles/MovieImport/ImportDecisionMaker.cs` — in `GetImportDecisions` loop (verified LocalMovie construction block), set `localMovie.DiscType = _discPathService.GetDiscType(file)` (new ctor dep); in private `GetDecision`, `localMovie.Size = localMovie.IsDiscFolder ? GetFolderSize : GetFileSize` (verified line `localMovie.Size = _diskProvider.GetFileSize(localMovie.Path)`).
- `src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/AggregationService.cs:55` — same branch (second `GetFileSize`); :43 `isMediaFile` stays false for folders → no ffprobe, no `AugmentingFailedException` (verified :45-53).
- `src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs:92` — `movieFile.Size = localMovie.IsDiscFolder ? _diskProvider.GetFolderSize(...) : GetFileSize(...)`; also in the shared construction block set `movieFile.DiscType = localMovie.DiscType`.

Verification: `ImportDecisionMakerFixture.cs` additions (folder path + mocked `GetFolderSize`, assert `Size` and no `UnableToParse` rejection); `ImportApprovedMoviesFixture.cs` addition asserting `DiscType` and folder size persisted.

### P1.5 — quality forcing: new `IAugmentQuality` augmenter
File (new): `src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/Aggregators/Augmenters/Quality/AugmentQualityFromDiscType.cs` — `Order => 6` (after ReleaseName's 5), returns:
- `BlurayFolder` → `AugmentQualityResult.SourceAndResolutionOnly(QualitySource.BLURAY, Confidence.MediaInfo, 1080, Confidence.MediaInfo, Modifier.BRDISK, Confidence.MediaInfo)` → `QualityFinder.FindBySourceAndResolution` exact-matches **BR-DISK (id 22)** (verified `Quality.cs`: BRDISK = BLURAY/1080/BRDISK; resolution MUST be 1080 — (BLURAY,2160,BRDISK) falls to Unknown, verified `QualityFinder.cs:14-22`).
- `DvdFolder` → `(QualitySource.DVD, 480, Modifier.REMUX)` → exact-matches **DVD-R (id 23)** (verified `Quality.cs`: DVDR = DVD/480/REMUX — note the modifier is REMUX, not a DVDR modifier).
- `Iso` → peek `FileMovieInfo/FolderMovieInfo/DownloadClientMovieInfo` quality: source DVD → the DVDR tuple, else the BRDISK tuple.
- `None` → null.
`Confidence.MediaInfo` is the top rank (verified `Confidence.cs` and merge rules `AggregateQuality.cs:46-65`). Reusing ids 22/23 keeps `ManualImportController.cs:80`'s `.Single()` over `DefaultQualityDefinitions` safe (report 3).

Verification: new `AugmentQualityFromDiscTypeFixture.cs` next to `AugmentQualityFromMediaInfoFixture.cs`; end-to-end assert through `AggregateQuality` that a `Movie (2022)/BDMV` LocalMovie lands at `Quality.BRDISK` and a VIDEO_TS at `Quality.DVDR`.

### P1.6 — sample/spec guards for folder candidates
Files:
- `src/NzbDrone.Core/MediaFiles/MovieImport/DetectSample.cs:27-49` — before the ffprobe call, `if (DiscPathService.HasDiscPayloadName(path)) return DetectSampleResult.NotSample;` (static helper, no DI change). Without this, a folder path → `GetRunTime` → null → `Indeterminate` → `NotSampleSpecification` rejects every new-download disc.
- `src/NzbDrone.Core/MediaFiles/MovieImport/Specifications/NotMultiPartSpecification.cs` — early-accept when `localMovie.IsDiscFolder` (`Disc N` release names match its regex).

Verification: `DetectSampleFixture.cs` + `NotMultiPartSpecificationFixture.cs` additions.

### P1.7 — SceneName for adoption + persistence on the rescan path
Files:
- new `src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/Aggregators/AggregateDiscSceneName.cs` (`IAggregateLocalMovie`, high `Order`): if `localMovie.DiscType != None && SceneName.IsNullOrWhiteSpace() && ExistingFile && downloadClientItem == null` → `_historyService.GetByMovieId(movie.Id, MovieHistoryEventType.Grabbed)` (verified `HistoryService.cs:28,82-84`), latest by `Date` → `SourceTitle` as SceneName. Runs after `AggregationService.cs:56` nulls SceneName for non-SceneSource items, so the assignment sticks. If no history → SceneName stays null → CF falls back to `GetFileName(RelativePath)="BDMV"` → score 0, fixable via the moviefile PUT.
- `src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs` — in the `else` (non-newDownload / rescan) branch (verified: it currently sets only `RelativePath`), add `if (localMovie.DiscType != DiscType.None) { movieFile.SceneName = localMovie.SceneName; }`. Upstream deliberately doesn't set SceneName for existing files; scoping the change to discs keeps the diff rebase-safe.

Verification: `ImportApprovedMoviesFixture.cs` case: existing disc + mocked grab history → persisted SceneName == history SourceTitle. Also add a `GetSceneNameFixture.cs` case for the CDH disc shape (single item + downloadClientInfo → release title).

### P1.8 — cleanup + housekeeping proof (tests only, plus two tiny guards)
- `MediaFileTableCleanupService` needs **no code change** (see decision §0.3) — add fixture cases to `MediaFileTableCleanupServiceFixture.cs`: disc row present in `filesOnDisk` survives; disc row absent → deleted (`MissingFromDisk`).
- `src/NzbDrone.Core/MediaFiles/UpdateMovieFileService.cs` (`ChangeFileDate`, verified) — return false for `IsDiscFolder` (only reachable when `FileDate` config != None; `FileGetLastWrite` on a folder would throw).
- `src/NzbDrone.Core/MediaFiles/MediaInfo/UpdateMediaInfoService.cs:40-57` — explicitly filter `IsDiscFolder` rows in `Handle(MovieScannedEvent)` (today it's a safe no-op via `FileExists` (:74), verified by explore-2; the explicit skip documents intent and avoids per-scan retries).

**M1 live smoke (the milestone gate):** run the fork against a *copy* of the production DB (`cp -a /volume1/docker/radarr /volume1/docker/radarr-test`) with the media share mounted read-only; trigger RescanMovie for Top Gun Maverick and Hobbit AUJ Extended. Expect: `hasFile=true`, quality BR-DISK, `sizeOnDisk` ≈ 40-90 GB, SceneName = original grab title, Missing list shrinks by 2; a second rescan changes nothing; deleting the test copy's BDMV then rescanning removes the row.

---

## Milestone M2 — native CDH folder import

### P2.1 — folder-aware transfer in `MovieFileMovingService`
File: `src/NzbDrone.Core/MediaFiles/MovieFileMovingService.cs` (all anchors verified this session):
- `MoveMovieFile(movieFile, localMovie)` and `CopyMovieFile(movieFile, localMovie)`: when `localMovie.IsDiscFolder`, destination = `Path.Combine(movie.Path, new DirectoryInfo(localMovie.Path).Name)` (i.e. `movie.Path/BDMV` — flat), bypassing `BuildFileName`/`BuildFilePath` (whose `Ensure.That(extension).IsNotNullOrWhiteSpace()` throws for folders). `EnsureMovieFolder` still runs (creates the movie folder + event).
- `CopyMovieFile`: for disc folders force `TransferMode.Copy` even when `CopyUsingHardlinks=true` (avoids thousands of per-file hardlinks that break when the torrent is deleted; on btrfs, Copy mode already reflinks — `DiskTransferService.TransferFile:334-358`, report 4).
- `TransferFile` private: when `movieFile.IsDiscFolder` — existence guard becomes `FolderExists` (today `FileExists` throws `FileNotFoundException`); skip `_scriptImportDecider.TryImport` (file-oriented); route to `_diskTransferService.TransferFolder(movieFilePath, destinationFilePath, mode)` (verified public, recursive, per-file reflink in Copy mode, >100MB source guard in Move mode); after the payload, transfer companions via `_discPathService.GetCompanionPaths` (CERTIFICATE/AUDIO_TS via `TransferFolder`, release-info.txt via `TransferFile`, same mode); replace `SetFilePermissions(destination)` with `SetFolderPermissions`; `RelativePath` assignment (`movie.Path.GetRelativePath(destinationFilePath)` → `"BDMV"`) already correct.
- `ImportApprovedMovie.cs` copyOnly switch (verified): add `copyOnly |= localMovie.IsDiscFolder && downloadClientItem != null;` — belt-and-braces on top of qBittorrent's `CanMoveFiles=false` while seeding (report 4, `QBittorrent.cs:242-245`).

Verification: new fixture in `src/NzbDrone.Core.Test/MediaFiles/MovieFileMovingServiceTests/` — disc copy: asserts `TransferFolder` called with `TransferMode.Copy`, destination `movie.Path/BDMV`, `RelativePath=="BDMV"`, no `BuildFilePath` call, companions transferred; hardlink-config case still forced to Copy.

### P2.2 — download pipeline glue
File: `src/NzbDrone.Core/MediaFiles/DownloadedMovieImportService.cs` (verified `ProcessFolder`):
- The candidate collapse is **inherited from P1.3** (`FilterPaths(GetVideoFiles(dir))` now yields `[<dir>/BDMV]`), which also neutralizes the largest-file-wins dedupe (`ImportApprovedMovie` "already imported" short-circuit becomes a no-op with one decision).
- One real fix: the `IsFileLocked(videoFile)` loop (runs when `downloadClientItem == null`, e.g. manual `DownloadedMoviesScan`) — `DiskProviderBase.IsFileLocked` (verified :391-404) does `File.Open` and only catches `IOException`; on Linux a directory throws `UnauthorizedAccessException` → uncaught. Guard: skip lock check when the candidate is a directory.
- `ShouldDeleteFolder`/Move-mode cleanup: unchanged — with forced copy the delete branch never runs; document that manual Move-mode disc imports leave the source (upstream `ShouldDeleteFolder` refuses anyway, report 4).
- `ProcessFile` (.iso) unchanged.

Verification: `DownloadedMoviesImportServiceFixture.cs` addition — folder containing `BDMV` + qBit-shaped `DownloadClientItem` (`CanMoveFiles=false`): exactly one `MovieFile` created, `TransferFolder` used, source untouched, `MovieFileImportedEvent` published.

### P2.3 — `RawDiskSpecification` opt-out
Files:
- `src/NzbDrone.Core/DecisionEngine/Specifications/RawDiskSpecification.cs` (verified full text): inject `IConfigService`; first line of `IsSatisfiedBy`: `if (_configService.ImportDiscReleases) return DownloadSpecDecision.Accept();`. (Correction from the brief holds: it only rejects `Disc N…Bluray`/`full Bluray`/DVD-R5/9 titles and indexer-reported vob/iso/m2ts containers — but those are exactly the user's target releases, so the toggle is required.)
- Config plumbing (pattern verified end to end via `EnableMediaInfo`): `src/NzbDrone.Core/Configuration/ConfigService.cs` (+`GetValueBoolean("ImportDiscReleases", true)`), `IConfigService.cs`, `src/Radarr.Api.V3/Config/MediaManagementConfigResource.cs` (property + both mappings), `frontend/src/Settings/MediaManagement/MediaManagement.tsx` (checkbox), `src/NzbDrone.Core/Localization/Core/en.json` (label/help strings).

Verification: `src/NzbDrone.Core.Test/DecisionEngineTests/RawDiskSpecificationFixture.cs` — existing cases pass with the flag off; new cases accept with it on.

**M2 live smoke:** with CDH enabled and the qBit hook disabled for one category, grab a disc release (or drop a fabricated `Release.Name/BDMV/index.bdmv` + 2 large files into the qbit save path and inject a matching torrent): watch queue → import; verify movie folder gains `BDMV/`+`CERTIFICATE/`, `btrfs filesystem du` (or free-space delta ≈ 0) proves reflink, torrent still seeding, History shows grab+import, CF score on the file matches the grab score derivation from the release name.

---

## Milestone M3 — rename/delete/upgrade/manual-import/API/frontend

### P3.1 — rename suppression (folder discs only; ISO renames stay)
Files:
- `src/NzbDrone.Core/MediaFiles/MovieFileMovingService.cs` `MoveMovieFile(movieFile, movie)` (the rename-in-place overload, verified): `if (movieFile.IsDiscFolder) return movieFile;` — single choke point (only two `IMoveMovieFiles` callers exist, report 6), also covers the `ScriptImportDecision.RenameRequested` re-entry.
- `src/NzbDrone.Core/MediaFiles/RenameMovieFileService.cs` `GetPreviews` (verified): `if (file.IsDiscFolder) continue;` before `BuildFilePath` — otherwise the extensionless path throws `Ensure` and 500s `GET /api/v3/rename`; `RenameFiles` loop: same skip (keeps `MovieRenamedEvent`/extras fan-out clean, and its `RemoveEmptySubfolders(movie.Path)` from pruning BDMV internals).

Verification: `RenameMovieFileServiceFixture.cs` — disc file yields zero previews and zero move attempts; ISO yields a normal preview. UI needs nothing: empty preview → "everything is named correctly" (report 3).

### P3.2 — delete/upgrade routing to folder recycle
Files:
- `src/NzbDrone.Core/MediaFiles/RecycleBinProvider.cs` (verified): change `DeleteFolder(string path)` to `DeleteFolder(string path, string subfolder = "")`; destination `Path.Combine(recyclingBin, subfolder, dirName)` + a numeric suffix on collision (today `recyclingBin/BDMV` would collide across movies).
- `src/NzbDrone.Core/MediaFiles/UpgradeMediaFileService.cs` (verified): in the existing-file branch, `if (_diskProvider.FolderExists(movieFilePath))` → `_recycleBinProvider.DeleteFolder(movieFilePath, subfolder)` + recycle companions; else the current `FileExists`/warn path. `subfolder` computation already yields the movie-folder name for a flat disc (verified). Ordering is already safe: old payload is recycled **before** `CopyMovieFile` places the new one.
- `src/NzbDrone.Core/MediaFiles/MediaFileDeletionService.cs` `DeleteMovieFile` (verified): parallel `FolderExists` branch → `DeleteFolder(fullPath, subfolder)` + companions; DB delete unchanged. `HandleAsync(MoviesDeletedEvent)` already disc-safe (whole-movie-folder `DeleteFolder`); `Handle(MovieFileDeletedEvent)` walk is safe with payload-valued Path (parent = movie folder).

Verification: `UpgradeMediaFileServiceFixture.cs` + `MediaFileDeletionService` fixtures: disc upgrade recycles folder+companions then imports; file→disc and disc→file transitions; recycle-bin-unset path uses `DeleteFolder(path, true)`.

### P3.3 — manual/interactive import
File: `src/NzbDrone.Core/MediaFiles/MovieImport/Manual/ManualImportService.cs` (anchors verified):
- Private `GetItemSize(path, discType)` → `GetFolderSize` for folder discs; apply at the three `GetFileSize` sites that can see a folder: unmapped listing in `GetMediaFiles(movieId)`, `MapItem(decision, …)`, `MapItem(movieFile, …)` (branch on `movieFile.DiscType`). (`ProcessFile` sites only ever see real files.)
- `GetMediaFiles(path, …)`: the `FolderExists(path)` branch already routes to `ProcessFolder`; add: if `path` itself is a payload or a disc root, short-circuit to a single decision item.
- `ProcessFolder` unknown-movie recursion (verified `subfolders = FilterPaths(GetDirectories(baseFolder))` + `SelectMany(ProcessFolder)`): `FilterPaths`' new suppression keeps *children* out but the payload dir itself survives — add: if a subfolder is a disc payload, don't recurse; resolve the movie from its parent folder name and emit one decision-backed item. The known-movie branch needs nothing (inherits P1.3).
- `Manual/ManualImportItem.cs` + `Execute(ManualImportCommand)`: add `DiscType`; when building the `LocalMovie` in `Execute`, set `DiscType = _discPathService.GetDiscType(file.Path)` (Size=0 there is fine — `ImportApprovedMovie` recomputes). The `existingFile = movie.Path.IsParentPath(file.Path)` check works unchanged for reflink-placed discs (report 3).

Verification: `ManualImportServiceFixture` additions: library listing for a disc movie → one row, folder size, no throw; folder import of `Release/BDMV` → one item with `DiscType=BlurayFolder`.

### P3.4 — API + frontend surface
Files (backend): `src/Radarr.Api.V3/MovieFiles/MovieFileResource.cs` (add `DiscType`, map in both `ToResource` overloads; `Path` derivation at :78 already correct for discs), `src/Radarr.Api.V3/ManualImport/ManualImportResource.cs` (field + map), `src/NzbDrone.Core/Localization/Core/en.json` (`FullDisc`, `FullDiscBluray`, `FullDiscDvd`, `FullDiscIso`).
Files (frontend, per report 3 anchors): `frontend/src/MovieFile/MovieFile.ts` (add `discType` and the missing `edition`), `frontend/src/InteractiveImport/InteractiveImport.ts`, badge `Label` in `frontend/src/MovieFile/Editor/MovieFileEditorRow.js:116` (relativePath cell), `frontend/src/InteractiveImport/Interactive/InteractiveImportRow.tsx:277` (badge; size>0 auto-select at :108 is satisfied by real folder sizes), `frontend/src/MovieFile/Editor/MediaInfo.tsx` ("Full Disc" DescriptionListItem so the details modal isn't blank). If a new CSS class is added, update the committed `.css.d.ts` or TS build fails.

Verification: `yarn lint && yarn build`; API smoke `curl /api/v3/moviefile?movieId=…` shows `discType`, `mediaInfo:null`, correct `path`.

### P3.5 (optional, last) — `DiscImportLayout` placement config
`Flat` (default) vs `KeepReleaseFolder` (destination `movie.Path/<SceneName ?? source parent name>/BDMV`). Touches: ConfigService/IConfigService/MediaManagementConfigResource/MediaManagement.tsx/en.json + the destination expression in P2.1. Ship only if wanted — tracking of nested discs works without it.

**M3 live smoke:** Organize preview on a disc movie → empty; UI file-delete → `BDMV`+`CERTIFICATE` in recycle bin under the movie-folder subdir; Interactive Import of a disc folder shows one badged BR-DISK row and imports; force-grab a better disc → upgrade recycles old payload and places the new one.

---

## Milestone M4 — fork infrastructure (all anchors from report 1, verified there)

### P4.1 — repo
Fork `Radarr/Radarr` → `hardstylejunkie/radarr-fulldisc`; feature branch `disc` off `develop`; keep `upstream` remote for rebases. M1-M3 patches land as the small commits above (new-file-heavy by design: `DiscType.cs`, `DiscPathService.cs`, `AugmentQualityFromDiscType.cs`, `AggregateDiscSceneName.cs`, migration 243, workflow, Dockerfile are all conflict-free on rebase).

### P4.2 — shallow rebrand
`src/Directory.Build.props:72-74` `<Product>Radarr Fulldisc</Product>` etc. **Do not** touch `BuildInfo.AppName` (`BuildInfo.cs:29` — Prowlarr keys off it), API v3, or port 7878. Instance name via compose env `Radarr__App__InstanceName`.

### P4.3 — update neuter + telemetry
- Primary (no code): Dockerfile writes `/app/radarr/package_info` with `UpdateMethod=docker`, `Branch=disc`, `PackageVersion=$VERSION`, `PackageAuthor=hardstylejunkie`; binaries in `/app/radarr/bin` (the literal `bin` dir name is load-bearing — `DeploymentInfoProvider.cs:33-56`); delete `Radarr.Update` from the image. That forces Docker mechanism + branch at startup (`ConfigureUpdateMechanism.cs:39-59`) and makes `InstallUpdateService` refuse (`:258-272`).
- Belt: point `RadarrCloudRequestBuilder.cs:16` `Services` base at an unroutable host (verified only the update provider consumes it; TMDB/metadata URLs untouched).
- Compose env: `Radarr__Update__Mechanism=Docker`, `Radarr__Update__Branch=disc`, `Radarr__Update__Automatically=false`, `Radarr__Log__AnalyticsEnabled=false` (kills the Sentry gate at `ReconfigureLogging.cs:110`). Optional hard kill: blank DSNs at `NzbDroneLogger.cs:75-81`.

### P4.4 — GitHub Actions → GHCR + Dockerfile
New files at repo root: `.github/workflows/build.yml`, `Dockerfile`, `root/etc/s6-overlay/s6-rc.d/svc-radarr/run` — exactly the report-1 §6 sketch: setup-dotnet from `global.json` (8.0.421), node 20.11.1 + yarn cache, `RADARRVERSION=6.4.2.<run_number> BUILD_SOURCEBRANCHNAME=disc ./build.sh --backend -f net8.0 -r linux-musl-x64 && ./build.sh --frontend && ./build.sh --packages -f net8.0 -r linux-musl-x64`, chmod the binaries (CI, not build.sh, sets exec bits), self-made tarball (`tar -czf … -C _artifacts/linux-musl-x64/net8.0 Radarr` — build.sh never tarballs), `docker/build-push-action` → `ghcr.io/hardstylejunkie/radarr-fulldisc:{latest,6.4.2.N}` on LSIO alpine base (`apk add icu-libs sqlite-libs libintl`; musl base ⇒ musl RID). Add a second job running the unit-test subset (below) as the PR gate.

### P4.5 — NAS cutover (one-way migration — back up first)
1. `docker compose stop radarr`; `cp -a /volume1/docker/radarr /volume1/docker/radarr.pre-fulldisc.$(date +%F)` (config + radarr.db; migration 243 is one-way).
2. Compose: swap image to `ghcr.io/hardstylejunkie/radarr-fulldisc:latest`; **identical** volume mounts for `/config` and `/data` (a differing mount for downloads vs movies silently degrades reflink to a 40 GB physical copy); add the P4.3 env block.
3. Start; verify `/api/v3/system/status` shows `packageAuthor=hardstylejunkie`, `packageUpdateMechanism=docker`, `branch=disc`; verify migration 243 in logs.
4. Settings: enable Completed Download Handling; confirm `ImportDiscReleases=true`; RemoveCompletedDownloads stays off in the qBit client def.
5. Rescan library → the two flat discs adopt (M1 smoke assertions).
6. Leave the qBit hook wired but inert for one real download (CDH will import first; hook's reflink into an already-populated folder is a no-op to verify), then retire the hook.
7. Rollback = restore the config dir copy + old image tag.

---

## Dev-loop recipe (on the NAS, containers only)

```sh
SRC=/volume1/projects/radarr-fulldisc            # git clone of the fork
# Backend unit-test subset (~seconds-minutes, no full build):
docker run --rm -v $SRC:/src -w /src mcr.microsoft.com/dotnet/sdk:8.0 \
  dotnet test src/NzbDrone.Core.Test/Radarr.Core.Test.csproj \
    --filter "FullyQualifiedName~DiskScanServiceTests|FullyQualifiedName~MediaFileTableCleanup|FullyQualifiedName~ImportDecisionMaker|FullyQualifiedName~ImportApprovedMovies|FullyQualifiedName~MovieFileMovingService|FullyQualifiedName~UpgradeMediaFileService|FullyQualifiedName~RenameMovieFileService|FullyQualifiedName~AugmentQualityFromDiscType|FullyQualifiedName~DiscPathService|FullyQualifiedName~RawDiskSpecification" \
    --logger "console;verbosity=minimal"
# (global.json pins 8.0.421 with default latestPatch roll-forward, so the sdk:8.0 image satisfies it.)
# Whole-fixture-dir run: --filter "FullyQualifiedName~NzbDrone.Core.Test.MediaFiles"
# Frontend:
docker run --rm -v $SRC:/src -w /src node:20.11.1 sh -c "yarn install --frozen-lockfile && yarn lint && yarn build"
# Full local binary for a manual smoke (slow on NAS; prefer GH Actions for images):
docker run --rm -v $SRC:/src -w /src mcr.microsoft.com/dotnet/sdk:8.0 ./build.sh --backend -f net8.0 -r linux-musl-x64
```
Test conventions: NUnit + Moq + FizzWare.NBuilder, fixtures extend `CoreTest<TSubject>` with `Mocker.GetMock<IDiskProvider>()` and `.AsOsAgnostic()` paths (see `ScanFixture.cs`, `MediaFileTableCleanupServiceFixture.cs`). All disc fixtures mock `IDiskProvider` — no real filesystem needed.

---

## File-touch inventory

**M1** — new: `src/NzbDrone.Core/MediaFiles/DiscType.cs`, `src/NzbDrone.Core/MediaFiles/DiscPathService.cs`, `src/NzbDrone.Core/Datastore/Migration/243_add_disctype_to_moviefiles.cs`, `src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/Aggregators/Augmenters/Quality/AugmentQualityFromDiscType.cs`, `src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/Aggregators/AggregateDiscSceneName.cs` (+5 new test fixtures). Edited: `MovieFile.cs`, `Parser/Model/LocalMovie.cs`, `MediaFiles/DiskScanService.cs`, `MovieImport/ImportDecisionMaker.cs`, `MovieImport/Aggregation/AggregationService.cs`, `MovieImport/ImportApprovedMovie.cs`, `MovieImport/DetectSample.cs`, `MovieImport/Specifications/NotMultiPartSpecification.cs`, `MediaFiles/UpdateMovieFileService.cs`, `MediaFiles/MediaInfo/UpdateMediaInfoService.cs` (+ fixture edits: ScanFixture-dir, MediaFileTableCleanupServiceFixture, ImportDecisionMakerFixture, ImportApprovedMoviesFixture, DetectSampleFixture, NotMultiPartSpecificationFixture).

**M2** — edited: `MediaFiles/MovieFileMovingService.cs`, `MovieImport/ImportApprovedMovie.cs` (copyOnly), `MediaFiles/DownloadedMovieImportService.cs` (IsFileLocked guard), `DecisionEngine/Specifications/RawDiskSpecification.cs`, `Configuration/ConfigService.cs`, `Configuration/IConfigService.cs`, `src/Radarr.Api.V3/Config/MediaManagementConfigResource.cs`, `frontend/src/Settings/MediaManagement/MediaManagement.tsx`, `src/NzbDrone.Core/Localization/Core/en.json` (+ MovieFileMovingServiceTests new fixture, DownloadedMoviesImportServiceFixture, RawDiskSpecificationFixture, GetSceneNameFixture).

**M3** — edited: `MediaFiles/RenameMovieFileService.cs`, `MediaFiles/RecycleBinProvider.cs`, `MediaFiles/UpgradeMediaFileService.cs`, `MediaFiles/MediaFileDeletionService.cs`, `MovieImport/Manual/ManualImportService.cs`, `MovieImport/Manual/ManualImportItem.cs`, `src/Radarr.Api.V3/MovieFiles/MovieFileResource.cs`, `src/Radarr.Api.V3/ManualImport/ManualImportResource.cs`, `en.json`; frontend: `MovieFile/MovieFile.ts`, `InteractiveImport/InteractiveImport.ts`, `MovieFile/Editor/MovieFileEditorRow.js`, `InteractiveImport/Interactive/InteractiveImportRow.tsx`, `MovieFile/Editor/MediaInfo.tsx` (+ any `.css.d.ts`) (+ fixtures: RenameMovieFileServiceFixture, UpgradeMediaFileServiceFixture, MediaFileDeletionService tests, ManualImportService tests). Optional P3.5 re-touches the four config-plumbing files.

**M4** — new: `.github/workflows/build.yml`, `Dockerfile`, `root/etc/s6-overlay/s6-rc.d/svc-radarr/run` (+ s6 metadata). Edited: `src/Directory.Build.props:72-74`, `src/NzbDrone.Common/Cloud/RadarrCloudRequestBuilder.cs:16`, optionally `src/NzbDrone.Common/Instrumentation/NzbDroneLogger.cs:75-81`. On-NAS: docker-compose.yml (image, env block); config backup procedure.

### Critical Files for Implementation
- $SRC/src/NzbDrone.Core/MediaFiles/DiskScanService.cs
- $SRC/src/NzbDrone.Core/MediaFiles/MovieImport/ImportDecisionMaker.cs
- $SRC/src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs
- $SRC/src/NzbDrone.Core/MediaFiles/MovieFileMovingService.cs
- $SRC/src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/AggregationService.cs
