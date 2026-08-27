Report below.

## 1. Trigger chain: TrackedDownload → CompletedDownloadService

- Poll loop: `DownloadMonitoringService.Refresh()` at `/…/radarr-src/src/NzbDrone.Core/Download/TrackedDownloads/DownloadMonitoringService.cs:60-84`; per-item `_completedDownloadService.Check(trackedDownload)` at `:127`; then pushes `ProcessMonitoredDownloadsCommand` at `:78`. Debounced re-runs on `MovieGrabbedEvent`/`MovieFileImportedEvent` (`:168-181`).
- `DownloadProcessingService.Execute` `/…/src/NzbDrone.Core/Download/DownloadProcessingService.cs:47-79`: if `EnableCompletedDownloadHandling` and state == `ImportPending` → `_completedDownloadService.Import(...)` (`:63`); afterwards `RemoveCompletedDownloads()` (`:34-44`) publishes `DownloadCanBeRemovedEvent` only for items with `CanBeRemoved`.
- `CompletedDownloadService.Check` `/…/src/NzbDrone.Core/Download/CompletedDownloadService.cs:60-120`: requires `DownloadItemStatus.Completed` (`:62`); `SetImportItem` (`:67`, → `:266-269` → `IProvideImportItemService` → client's `GetImportItem`); grab link is `_historyService.FindByDownloadId(DownloadId).Where(EventType == Grabbed)` (`:75-76`) — without a grab **and** without a category it bails (`:78-82`); movie resolved from `DownloadItem.Title` parse, else `historyItem.MovieId` (`:89-96`); sets `ImportPending` (`:119`).
- `CompletedDownloadService.Import` `:122-192`: hands **`trackedDownload.ImportItem.OutputPath.FullPath`** to `_downloadedMovieImportService.ProcessPath(outputPath, ImportMode.Auto, movie, trackedDownload.ImportItem)` (`:141-145`). `VerifyImport` (`:194-247`) flips state to `Imported` and publishes `DownloadCompletedEvent` if ≥1 result is `Imported`.
- Alternate entry (what an external hook could call): `DownloadedMovieCommandService` `/…/src/NzbDrone.Core/MediaFiles/DownloadedMovieCommandService.cs:40-67` (`DownloadedMoviesScanCommand` w/ `path` + `downloadClientId` + `importMode`) → same `ProcessPath` → `VerifyImport` (`:58`).
- `TrackedDownload` model: `/…/src/NzbDrone.Core/Download/TrackedDownloads/TrackedDownload.cs:7-46` (`DownloadItem` vs `ImportItem`, `State`).

## 2. DownloadedMovieImportService — where the disc gets shredded

`/…/src/NzbDrone.Core/MediaFiles/DownloadedMovieImportService.cs`
- `ProcessPath:84-114` — folder → `ProcessFolder`, file → `ProcessFile`. **An `.iso` already takes the ProcessFile path.**
- `ProcessRootFolder:65-82` — subfolders → `ProcessFolder`; top-level video files → `ProcessFile`.
- `ProcessFolder(dir, mode, movie, dci):181-247` — the core problem:
  - `:183` rejects folders that are an existing movie path (`ImportRejectionReason.MovieFolder`).
  - **`:202`** `videoFiles = FilterPaths(dir, GetVideoFiles(dir))` — recursive, extension-filtered enumeration. A BDMV yields every `.m2ts` as an independent candidate.
  - `:218-219` `GetImportDecisions(videoFiles, …)` then `_importApprovedMovie.Import(...)`.
  - `:221-224` `ImportMode.Auto` resolves to `Move` iff `downloadClientItem == null || CanMoveFiles`; `:226-240` deletes the source folder only in Move mode **and** `ShouldDeleteFolder` (`:116-161`, returns false whenever a non-sample video file exists — so a disc source is never auto-deleted today).
- `ProcessFile:266-326` — `:300` requires `MediaFileExtensions.Extensions.Contains(extension)`; `.iso/.img/.vob/.m2ts/.ifo` are all present (`/…/src/NzbDrone.Core/MediaFiles/MediaFileExtensions.cs:23,55-57,66`; `DiskExtensions` set at `:71`).
- Enumeration/filters: `DiskScanService.GetVideoFiles:195-208`, `FilterPaths:225-239` (regexes at `:72-75`; note `ExcludedSubFoldersRegex` skips `.`-prefixed dirs and `@eadir`).
- **Largest-file-wins is in ImportApprovedMovie, not here**: `/…/src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs:63-69` groups approved decisions by `LocalMovie.Movie.Id`, orders by quality then `Size`, and `:81-86` rejects every subsequent decision for the same movie with "Movie has already been imported". Sample filter: `ImportDecisionMaker.GetNonSampleVideoFileCount:202-215` + `DetectSample.cs:44-48` (already short-circuits `.iso/.img/.m2ts`).

## 3. ImportApprovedMovie — record creation + transfer mode

`/…/src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs`
- `:88-99` builds `MovieFile`; **`:92` `Size = _diskProvider.GetFileSize(localMovie.Path)`** → `DiskProviderBase.cs:183-190` throws `FileNotFoundException` for a directory.
- `:100-114` grab-history lookup by `downloadClientItem.DownloadId` for `indexerFlags` — the exact hook point for grab-time custom-format score.
- `:116-129` `copyOnly` = `importMode == Copy`, or `Auto && downloadClientItem is { CanMoveFiles: false }`.
- `:131-137` new download → `_movieFileUpgrader.UpgradeMovieFile(movieFile, localMovie, copyOnly)`; `:151` `_mediaFileService.Add(movieFile)` (this is what makes `hasFile=true`); `:174` publishes `MovieFileImportedEvent`.
- `UpgradeMediaFileService.cs:36-84` — recycles/deletes the previous file, then `CopyMovieFile` (`:76`) or `MoveMovieFile` (`:80`).
- `MovieFileMovingService.cs`: `CopyMovieFile:85-100` — **`:92` `if (_configService.CopyUsingHardlinks)` → `TransferMode.HardLinkOrCopy`, else `TransferMode.Copy`**. `MoveMovieFile:73-83` → `TransferMode.Move`. Destination from `_buildFileNames.BuildFilePath(movie, name, Path.GetExtension(localMovie.Path))` (`FileNameBuilder.cs:161-168` = `Path.Combine(movie.Path, fileName + extension)`).
- `TransferFile:102-160` is file-only: `:110-113` throws `FileNotFoundException` if `!FileExists`; script-import hook at `:127-140` (`IImportScript.TryImport(src, dst, localMovie, movieFile, mode)`, `/…/src/NzbDrone.Core/MediaFiles/ScriptImportDecider.cs:19,110+`; a `DeferMove` decision means the script did the transfer itself); otherwise **`:143` `_diskTransferService.TransferFile(...)`** — the single line to branch to `TransferFolder`. `EnsureMovieFolder:167-204` creates movie folder + `MovieFolderCreatedEvent`.

## 4. Disk layer — folder transfer and reflink already exist

`/…/src/NzbDrone.Common/Disk/DiskTransferService.cs`
- **`TransferFolder(source, target, mode):44-137`** already exists and is public on `IDiskTransferService:13`. Move+same-mount → `MoveFolder` rename (`:79-91`); otherwise creates target (`:93-98`), recurses subdirs (`:102-110`) and calls `TransferFile(..., overwrite: true)` per file (`:112-122`); Move mode then deletes the source with a >100 MB guard (`:124-134`). Ignores `.nfs*`, `debug.log`, `*.socket` (`:526-546`). Currently only used by `MirrorFolder`/tests — nothing in the movie import path calls it.
- **Reflink is already wired**: `TransferFile:334-344` detects `sourceDriveFormat == "btrfs" && targetDriveFormat == "btrfs"` (also zfs, and `cifs`), and `:346-358` Copy mode tries `_diskProvider.TryCreateRefLink(src, dst)` **before** falling back to a verified copy; Move mode `:360-376` tries rename then reflink+unlink.
- ⇒ `TransferFolder(discSrc, discDst, TransferMode.Copy)` on btrfs→btrfs **already produces exactly today's hook behaviour** (per-file FICLONE, source untouched). No new reflink code needed.
- Impl: `IDiskProvider.cs:37 TryCreateRefLink`, base no-op `DiskProviderBase.cs:311-314`, Linux `/…/src/NzbDrone.Mono/Disk/DiskProvider.cs:467-470` → `/…/src/NzbDrone.Mono/Disk/RefLinkCreator.cs:28-73` using `FICLONE = 0x40049409` (`/…/src/NzbDrone.Mono/Interop/NativeMethods.cs:8-25`). ⚠️ **`RefLinkCreator.cs:25` gates on `uname().machine == "x86_64"`** — on ARM NAS hardware reflink silently degrades to a full copy; widening this check is a 1-line fork change.
- Unused primitive: `IDiskProvider.CloneFile` (`IDiskProvider.cs:31`, `DiskProviderBase.cs:231-245`, Mono override `DiskProvider.cs:237-248`) = "reflink else copy" for one file; not referenced anywhere in Core.
- `TransferMode` flags: `/…/src/NzbDrone.Common/Disk/TransferMode.cs:5-16` (`None/Move/Copy/HardLink/HardLinkOrCopy`).
- `CopyUsingHardlinks` config: `ConfigService.cs:256-261` (default **true**), consumers `MovieFileMovingService.cs:92` and `ExtraFileManager.cs:80`; API `Radarr.Api.V3/Config/MediaManagementConfigResource.cs:27,57`.
- Folder size helper exists: `DiskProviderBase.GetFolderSize:176-181` (`IDiskProvider.cs:27`).

## 5. qBittorrent reporting

`/…/src/NzbDrone.Core/Download/Clients/QBittorrent/QBittorrent.cs`
- `:230-238` item build; `Category = torrent.Category ?? torrent.Label` (`:231`); `DownloadId = hash.ToUpper()` (`:230`).
- **`:242-245`** `item.CanMoveFiles = item.CanBeRemoved = RemoveCompletedDownloads && state is "pausedUP"/"stoppedUP" && HasReachedSeedLimit(...)`. Still seeding ⇒ both false ⇒ `ImportMode.Auto` resolves to **Copy** (`ImportApprovedMovie.cs:121`) and `DownloadEventHub` won't remove it.
- `:313-324` on API ≥ 2.6.1, `OutputPath = RemapRemoteToLocal(torrent.ContentPath)` — for a multi-file torrent `contentPath` is the **torrent's root folder**, i.e. the disc folder itself; if `ContentPath == SavePath` it warns instead of importing.
- `GetImportItem:338-370` (older APIs): derives the top-level subdirectory from `files[0].Name` (`:358-365`) → also a folder path.
- `MarkItemAsImported:52-70` applies `MovieImportedCategory` post-import label; `RemoveItem:333-336`. Base `DownloadClientBase.GetImportItem:102-105`, `DeleteItemData:110-146`.
- Removal policy: `DownloadEventHub.Handle(DownloadCompletedEvent)` `/…/src/NzbDrone.Core/Download/DownloadEventHub.cs:48-67` — early-returns unless `CanBeRemoved` **and** `definition.RemoveCompletedDownloads`.

## 6. History / custom-format score at grab

- Grab row: `HistoryService.cs:130-172`, `history.Data["CustomFormatScore"]` at **`:155`** (also `IndexerFlags` `:157`, `MovieMatchType` `:158`). Parallel download-history row: `DownloadHistoryService.cs:119`.
- Import row: `HistoryService.Handle(MovieFileImportedEvent):175-213`, `Data["CustomFormatScore"]` at **`:206`** — recomputed from the imported file (`ImportDecisionMaker.cs:144-145`), not the grab value.
- `MovieFile` (`/…/src/NzbDrone.Core/MediaFiles/MovieFile.cs:13-28`) has **no** CF-score column. Cheapest fork option: in `ImportApprovedMovie.cs:100-110`, reuse the existing grab-history lookup to also read `Data["CustomFormatScore"]` and stash it (either into the import-history `Data` or a new `MovieFile` column + migration under `src/NzbDrone.Core/Datastore/Migration/`).

## 7. Minimal fork changes for "completed disc download = one folder copy"

1. **Model flag** — add `public bool IsDisc { get; set; }` (+ optional `DiscType`) to `LocalMovie` (`/…/src/NzbDrone.Core/Parser/Model/LocalMovie.cs:19-37`). One shared helper `IsDiscFolder(path)` = folder contains `BDMV/` or `VIDEO_TS/` (check depth 0 and 1).
2. **Stop the shredding** — at the top of `DownloadedMovieImportService.ProcessFolder(dir, mode, movie, dci)` (`DownloadedMovieImportService.cs:181`, before the enumeration at `:202`): if `IsDiscFolder(dir.FullName)`, construct **one** `LocalMovie { Path = dir.FullName, IsDisc = true, FolderMovieInfo = folderInfo, DownloadItem = dci, SceneSource = true }`, call `_importDecisionMaker.GetDecision(localMovie, dci)` (public overload, `ImportDecisionMaker.cs:107`) and `_importApprovedMovie.Import(new[]{decision}, true, dci, importMode)`; return. This bypasses `GetVideoFiles` and the group-by-largest at `ImportApprovedMovie.cs:63-86` entirely. Quality: set `BR-DISK`/`DVD` from the disc type (parse of the folder name via `folderInfo` still supplies release group/edition).
3. **Size + no ffprobe on a directory** — three call sites currently assume a file:
   - `AggregationService.Augment` `/…/src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/AggregationService.cs:43` (`isMediaFile`), `:54` (`GetFileSize`), `:57-60` (`GetMediaInfo`) → for `IsDisc`: `Size = _diskProvider.GetFolderSize(path)`, skip MediaInfo.
   - `ImportDecisionMaker.GetDecision(…) :124` `localMovie.Size = _diskProvider.GetFileSize(...)` → same branch. (`Parser.ParseMoviePath` at `:121` on the folder name is fine.)
   - `ImportApprovedMovie.cs:92` → `GetFolderSize` when `localMovie.IsDisc` (this is the `MovieFile.Size` the UI shows).
4. **Specs** — `DetectSample.IsSample` (`DetectSample.cs:26-49`) must return `NotSample` for a disc path before it calls ffprobe. `HasAudioTrackSpecification.cs:18-22` already accepts when `MediaInfo == null`. `FreeSpaceSpecification.cs:50` works once `Size` is the folder size. `NotSampleSpecification`, `NotMultiPartSpecification`, `MatchesFolderSpecification`, `NotUnpackingSpecification` are name-based and should be reviewed but not blocking.
5. **Transfer as one folder, no internal rename** — in `MovieFileMovingService.TransferFile` (`MovieFileMovingService.cs:102-160`): relax the `FileExists` guard at `:110` to accept `FolderExists`, and at `:143` call `_diskTransferService.TransferFolder(src, dst, mode)` when the source is a directory. Destination name from `BuildFilePath(movie, name, extension: "")` — since `Path.GetExtension(folderPath)` is `""`, `FileNameBuilder.cs:161-168` already yields `movie.Path/<Movie Title (Year) …>` with no extension; note `BuildFilePath` has `Ensure.That(extension).IsNotNullOrWhiteSpace()` at `:163`, so add an `IsDisc` overload or skip that guard. Nothing inside the disc is touched — `TransferFolder` preserves the tree verbatim.
6. **Reflink** — nothing to add: `TransferFolder` → per-file `TransferFile` → `DiskTransferService.cs:343-354` already does btrfs FICLONE for `TransferMode.Copy`. Optionally widen `RefLinkCreator.cs:25`'s x86_64 gate for ARM NAS, and consider forcing `TransferMode.Copy` (not `HardLinkOrCopy`) for discs so `CopyUsingHardlinks=true` doesn't produce thousands of hardlinks that break when the torrent is later deleted — i.e. override `MovieFileMovingService.cs:92-99` when `localMovie.IsDisc`.
7. **Seeding / Remove Completed — no code change needed.** Leave the qBittorrent client's `RemoveCompletedDownloads` **off**: `QBittorrent.cs:242-245` then yields `CanMoveFiles=false`/`CanBeRemoved=false` → `ImportApprovedMovie.cs:121` sets `copyOnly=true` → reflink copy; `DownloadEventHub.cs:53-66` early-returns so the torrent is never removed; `DownloadProcessingService.cs:36` never queues `DownloadCanBeRemovedEvent`; `DownloadedMovieImportService.cs:226` never deletes the source (and `ShouldDeleteFolder:116-161` would refuse anyway). For belt-and-braces, force `importMode = ImportMode.Copy` in the new disc branch. Post-import labelling via `MovieImportedCategory` (`QBittorrent.cs:52-70`) still fires from `MarkItemAsImported` in `DownloadEventHub.cs:52`.
8. **Result** — `_mediaFileService.Add` at `ImportApprovedMovie.cs:151` creates the single `MovieFile` (path = the copied disc folder, size = folder size) → `hasFile=true`; `MovieFileImportedEvent` (`:174`) drives history (`HistoryService.cs:175`) and `CompletedDownloadService.VerifyImport` (`:194-206`) marks the tracked download `Imported`.

Two follow-ons outside this pipeline that the same `IsDiscFolder` helper unblocks: `DiskScanService.Scan:130` (rescan uses the same `GetVideoFiles`/`FilterPaths` enumeration) and `MediaFileService.FilterExistingFiles:94-104` / `MediaFileTableCleanupService` (they compare `Path.Combine(movie.Path, RelativePath)` against scanned file paths — a folder-valued `RelativePath` must be excluded from cleanup or the record gets deleted on the next rescan).
