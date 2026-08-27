ROOT = `/volume1/.@plugins/AppCentral/entware/opt/tmp/claude-1000/-volume1-projects-homelab/d751d8ee-1cc9-4b4f-9291-9539dcc70d01/scratchpad/radarr-src` (all paths below are `$ROOT/...`, absolute).

## 1. MovieFile entity — `$ROOT/src/NzbDrone.Core/MediaFiles/MovieFile.cs`

Fields (`:14-28`): `MovieId`, `RelativePath`, `Path`, `Size` (long), `DateAdded`, `OriginalFilePath`, `SceneName`, `ReleaseGroup`, `Quality` (QualityModel), `IndexerFlags`, `MediaInfo` (MediaInfoModel, nullable), `Edition`, `Movie` (nav), `Languages`. `ToString()` `:30` prints `[Id] RelativePath`. `GetSceneOrFileName()` `:35-53` falls back to `Path.GetFileNameWithoutExtension(RelativePath)` — for a disc folder `Movie (2024)/Disc Name` this yields the folder leaf name minus any "extension" after the last dot (a folder named `Movie.2024.BluRay` would be truncated to `Movie.2024`).

**Path semantics: `Path` is NOT persisted.** `$ROOT/src/NzbDrone.Core/Datastore/TableMapping.cs:113-114` maps `MovieFile`→table `MovieFiles` with `.Ignore(f => f.Path)`. So `Path` is a transient field, non-null only where explicitly assigned:
- `MediaFileService.Delete` sets it before firing the event (`MediaFileService.cs:73`)
- `ImportApprovedMovie.cs:91` sets it to the *source* path pre-import
- `ScriptImportDecider.cs:195/209`
Everywhere else the canonical form is `Path.Combine(movie.Path, movieFile.RelativePath)`. Anything read from the DB has `Path == null`. `RelativePath` is the single source of truth and is always relative to `Movie.Path`.

Frontend type: `$ROOT/frontend/src/MovieFile/MovieFile.ts:7-22` (`relativePath`, `path`, `size`, `mediaInfo` …).

## 2. MediaFileService / MediaFileRepository

`$ROOT/src/NzbDrone.Core/MediaFiles/MediaFileService.cs`
- `Add` `:42-53` → repo Insert, attaches `Movie`, publishes `MovieFileAddedEvent`.
- `Update(one)` `:55-58` / `Update(list)` `:60-63` → **no event at all**. `MovieFileUpdatedEvent` exists (`Events/MovieFileUpdatedEvent.cs`) but is never published or handled — dead code.
- `Delete` `:65-77` → materializes `Movie`, sets `movieFile.Path = Combine(Movie.Path, RelativePath)`, repo Delete, publishes `MovieFileDeletedEvent(movieFile, reason)`.
- `FilterExistingFiles` `:94-104` and static `:126-136` — dedupe scan results against `Combine(movie.Path, RelativePath)` using `PathEqualityComparer`. A disc represented by a folder path will never match the per-file scan list here.
- `HandleAsync(MoviesDeletedEvent)` `:121-124`.

`$ROOT/src/NzbDrone.Core/MediaFiles/MediaFileRepository.cs` — plain `BasicRepository<MovieFile>`; `GetFilesWithoutMediaInfo()` `:35-38` = `MediaInfo == null`; `GetFilesWithRelativePath` `:45-48` exact-string match on RelativePath. `PublishModelEvents` is false by default (`$ROOT/src/NzbDrone.Core/Datastore/BasicRepository.cs:502-510`), so no SignalR from the repo layer.

Event consumers of `MovieFileAddedEvent`/`MovieFileDeletedEvent`: `Movies/MovieService.cs:439-446` (sets `movie.MovieFileId`), `:449-462` (clears MovieFileId, auto-unmonitor), `Extras/Files/ExtraFileService.cs:103`, `History/HistoryService.cs:213`, `MediaFileDeletionService.cs:130`, `Notifications/NotificationService.cs:307`, `Radarr.Api.V3/MovieFiles/MovieFileController.cs:241,247`, `Radarr.Api.V3/Movies/MovieControllerWithSignalR.cs:160`.

## 3. Datastore / migrations

- Table created: `$ROOT/src/NzbDrone.Core/Datastore/Migration/104_add_moviefiles_table.cs:11-22` — columns MovieId, **Path (String, Unique)**, Quality, Size(Int64), DateAdded, SceneName, MediaInfo(nullable), ReleaseGroup, RelativePath(nullable); also adds `Movies.MovieFileId` default 0. `107_fix_movie_files.cs:11` made `Path` nullable ("should be deleted"). The dead `Path` column with a UNIQUE index still physically exists — irrelevant since the mapper ignores it (all rows write NULL; SQLite/PG allow multiple NULLs in a unique index).
- Later column adds show the pattern: `154_add_language_to_file_history_blacklist.cs:24-25` (`AddColumn("Languages").AsString().NotNullable().WithDefaultValue("[]")`), `165_...:21` (`AddColumn("IndexerFlags").AsInt32().WithDefaultValue(0)`), `167_remove_movie_pathstate.cs:15` (`AddColumn("OriginalFilePath").AsString().Nullable()`), `242_add_movie_keywords.cs:6-12` (minimal template).
- **A new `IsDisc`/`DiscType` column needs**: a new file `243_add_disc_to_moviefiles.cs` with `[Migration(243)]` on `NzbDroneMigrationBase`, `Alter.Table("MovieFiles").AddColumn("DiscType").AsInt32().WithDefaultValue(0)` (int enum default 0 = None avoids null-handling and matches the IndexerFlags precedent), plus the POCO property. No TableMapping change is required — `RegisterModel()` reflects over public properties; only properties you *don't* want persisted need `.Ignore`. Highest existing migration is 242, so 243 is free.

## 4. hasFile / missing / status derivation

- `$ROOT/src/NzbDrone.Core/Movies/Movie.cs:35-38`: `MovieFile` nav, `MovieFileId`, `HasFile => MovieFileId > 0`. Nothing consults the filesystem — `hasFile` is purely `Movies.MovieFileId != 0`, set only by `MovieService.Handle(MovieFileAddedEvent)`. So creating any MovieFile row is sufficient for hasFile=true.
- `$ROOT/src/NzbDrone.Core/Movies/MovieRepository.cs:105` (LeftJoin Movies→MovieFiles on MovieFileId), `:252-256` `MoviesWithoutFilesBuilder` (`MovieFileId == 0`) = Wanted/Missing, `:266-269` `MoviesWhereCutoffUnmetBuilder` (`MovieFileId != 0` + quality LIKE on the serialized `MovieFiles.Quality` JSON — a BR-DISK quality id must appear there for cutoff logic), `:228` `GetMoviesByFileId`.
- API: `$ROOT/src/Radarr.Api.V3/Movies/MovieResource.cs:38` `SizeOnDisk`, `:60` `HasFile`. Stats come from `$ROOT/src/NzbDrone.Core/MovieStats/MovieStatisticsRepository.cs:76,83` — `SUM(COALESCE("Size",0))` over MovieFiles, i.e. `SizeOnDisk` is whatever you store in `MovieFile.Size`; no filesystem access.
- Housekeeping: `Housekeeping/Housekeepers/CleanupOrphanedMovieFiles.cs:18-23` deletes any MovieFiles row not referenced by `Movies.MovieFileId` — a disc row must be linked or it gets reaped. Also `CleanupOrphanedMovieMovieFileIds.cs`, `FixWronglyMatchedMovieFiles.cs`.

## 5. MediaInfo pipeline

- `$ROOT/src/NzbDrone.Core/MediaFiles/MediaInfo/UpdateMediaInfoService.cs:70-92`: builds `path` from `movieFile.Path ?? Combine(movie.Path, RelativePath)`, then `:74` `if (!_diskProvider.FileExists(path)) { log; return false; }`. **Pointed at a directory this is a silent no-op — safe.** `Handle(MovieScannedEvent)` `:40-57` re-runs for every file whose `MediaInfo == null` or schema < 14, i.e. a disc row with null MediaInfo is retried on every scan but always short-circuits at the FileExists check (cheap).
- `$ROOT/src/NzbDrone.Core/MediaFiles/MediaInfo/VideoFileInfoReader.cs:51-63`: `GetMediaInfo` **throws `FileNotFoundException` if `!FileExists`** — so it must never be called with a folder path. `:58-63` already returns `null` for `MediaFileExtensions.DiskExtensions` (`.img`, `.iso`, `.vob`, `$ROOT/src/NzbDrone.Core/MediaFiles/MediaFileExtensions.cs:71`) and StreamingExtensions — **ISOs already deliberately produce null MediaInfo upstream**. Whole body is wrapped in try/catch `:137-140` returning null.
- Storage: `MovieFiles.MediaInfo` is a nullable JSON string column (`104_...:18`). Null is fully supported end to end: `MediaInfoResourceMapper.ToResource` returns null for a null model (`$ROOT/src/Radarr.Api.V3/MovieFiles/MediaInfoResource.cs:31-34`), and `FileNameBuilder.AddMediaInfoTokens` early-returns on null (`$ROOT/src/NzbDrone.Core/Organizer/FileNameBuilder.cs:374`). **Verdict: MediaInfo can be left null per-file with no code changes.** (Optionally you can probe `BDMV/STREAM/*.m2ts` largest playlist to populate runtime/resolution.)

## 6. Size and other path-stat call sites

`MovieFile.Size` is written in exactly two places: `$ROOT/src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs:92` (`_diskProvider.GetFileSize(localMovie.Path)`) and `$ROOT/src/NzbDrone.Core/MediaFiles/DiskScanService.cs:152-159` (rescan drift correction).

`$ROOT/src/NzbDrone.Common/Disk/DiskProviderBase.cs:183-190`: `GetFileSize` **throws `FileNotFoundException` when the path is a directory** (`File.Exists` is false for dirs). `GetFolderSize` at `:176-181` (`GetFiles(path,true).Sum(FileInfo.Length)`) is the drop-in for disc folders. `FolderExists` `:95-99` = `Directory.Exists`; `FileExists` `:101-110` = `File.Exists` (+ case check on case-sensitive comparison).

Other places that stat/derive from the MovieFile path (full list; all must branch on IsDisc):
- `DiskScanService.cs:151-165` — `GetFileSize` on every existing MovieFile each rescan → **throws for a disc folder** (uncaught inside the loop, aborts the scan).
- `DiskScanService.cs:130` scan list is `GetVideoFiles` (extension-filtered flat file list) → a disc folder is never in `mediaFileList`.
- `MediaFileTableCleanupService.cs:38-47` — `Clean` deletes any MovieFile whose `Combine(movie.Path, RelativePath)` is not in the scanned file list → **a disc row is deleted on the very next rescan** unless the disc path is injected into `filesOnDisk` or skipped here. This is the single most dangerous site.
- `MediaFileDeletionService.cs:53,68` — `FileExists(fullPath)` guard before recycle.
- `MediaFileDeletionService.cs:130-154` (`DeleteEmptyFolders` handler) — walks `message.MovieFile.Path.GetParentPath()`; with Path == the movie folder this walks *above* the movie folder.
- `UpgradeMediaFileService.cs:54-61` — `FileExists` then `DeleteFile`.
- `MovieFileMovingService.cs:108-113` — `FileExists(movieFilePath)` else `throw FileNotFoundException`; `:64/76/88` `Path.GetExtension(...)` for the destination name; `:143` `_diskTransferService.TransferFile`.
- `UpdateMovieFileService.cs:46,80-86` — `FileGetLastWrite` / `FileSetLastWriteTime` (only when FileDate config != None).
- `MediaFileAttributeService.SetFilePermissions` (`$ROOT/src/NzbDrone.Core/MediaFiles/MediaFileAttributeService.cs:32`), called from `MovieFileMovingService.cs:157`.
- `RenameMovieFileService.cs:70,81-83,95-96`.
- `ManualImportService.cs:388-397` — `Combine(movie.Path, RelativePath)` then `GetFileSize(item.Path)` → throws for a disc; also `:391` `GetFileNameWithoutExtension(movieFile.Path)` (Path is null from DB → **NRE risk already present**).
- `ScriptImportDecider.cs:148-149,173-174,194-195`.
- Metadata consumers: `Extras/Metadata/Consumers/Xbmc/XbmcMetadata.cs:59,124,136`, `Wdtv/WdtvMetadata.cs:33,96`, `Roksbox/RoksboxMetadata.cs:35,102` (build `.nfo` next to the movie file).
- `History/HistoryService.cs:202,227,243-244`; `Notifications/Discord/Discord.cs:353`.
- `CustomFormats/CustomFormatCalculationService.cs:189-213` — release title = `Path.GetFileName(RelativePath)`.
- Free space pre-import: `MediaFiles/MovieImport/Specifications/FreeSpaceSpecification.cs:50-52` uses `localMovie.Size`, which is set by `Aggregation/AggregationService.cs:55` and `ImportDecisionMaker.cs:124` via `GetFileSize(localMovie.Path)` → both throw for a disc folder.
- Nothing in `HealthCheck/Checks/*` stats MovieFile paths (only `[CheckOn(typeof(MovieFileImportedEvent))]` triggers in `RecyclingBinCheck.cs:10`, `ImportListRootFolderCheck.cs:20`), and no housekeeper touches the filesystem for MovieFiles.

## 7. Deletion / upgrade

- `UpgradeMediaFileService.UpgradeMovieFile` (`:36-84`): root-folder existence guard `:47`, then `FileExists(movieFilePath)` `:58` → `_recycleBinProvider.DeleteFile(...)`; if the old file is a **folder**, `FileExists` is false so it logs "Existing movie file missing from disk" `:65`, deletes the DB row `:69`, and **leaves the entire old disc folder on disk**. Needs a folder branch calling `DeleteFolder`.
- `MediaFileDeletionService.DeleteMovieFile` (`:51-89`): same `FileExists` gate `:68` — a disc folder is silently skipped on disk, only the DB row is removed.
- `RecycleBinProvider` (`$ROOT/src/NzbDrone.Core/MediaFiles/RecycleBinProvider.cs`) **already has both**: `DeleteFolder(path)` `:40-67` (`TransferFolder` Move, or `DeleteFolder(path,true)` when no bin configured) and `DeleteFile` `:69-136`. `DeleteFolder` currently ignores the `subfolder` arg and flattens into `recyclingBin/<dirname>`, and dedupes nothing (collision on same-named disc). `DeleteFile` on a directory path would throw at `new FileInfo(path)`/`DeleteFile`. So the fork mostly needs the callers to route to `DeleteFolder`, plus a collision suffix.
- `Cleanup()` `:161-201` only walks files → recycled disc folders are cleaned file-by-file then `RemoveEmptySubfolders`; fine.

## 8. API surface — `$ROOT/src/Radarr.Api.V3/MovieFiles/`

- `MovieFileResource.cs:16-32`: MovieId, RelativePath, Path, Size, DateAdded, SceneName, ReleaseGroup, Edition, Languages, Quality, CustomFormats, CustomFormatScore, IndexerFlags, MediaInfo, OriginalFilePath, QualityCutoffNotMet.
- `:78` `Path = Path.Combine(movie.Path, model.RelativePath)` — the API **computes** Path from the movie folder; a `RelativePath` pointing at a folder Just Works here.
- The private `ToResource(this MovieFile)` `:37-63` deliberately omits Path (`// Path` comment `:51`).
- `MovieFileController.cs`: `GetResourceById` `:51-59`, `GetMovieFiles` `:61-83` (movieId or movieFileIds), `SetMovieFile` PUT `:85-106` (quality/languages/edition/releaseGroup/sceneName/indexerFlags editable — nothing path-related), obsolete bulk editor `:108+`, plus DELETE and SignalR handlers `:241-249`.
- Adding `IsDisc`/`DiscType` to the resource is additive and safe; `MediaInfo` already serializes as `null`.

## Conclusion — safest disc representation

**Recommended: `RelativePath` = the disc folder (or `.iso` file) relative to `Movie.Path`, i.e. `Path` resolves to the folder itself, plus a persisted `DiscType` enum column (`None|Bluray|Dvd|Iso`).**

Rationale from the code:
- `Path` is transient and always recomputed as `Combine(movie.Path, RelativePath)` (`TableMapping.cs:114`), so there is exactly one concept to redefine; the API already derives `Path` this way (`MovieFileResource.cs:78`).
- `hasFile`, missing/cutoff queries and `SizeOnDisk` (`Movie.cs:38`, `MovieRepository.cs:252,266`, `MovieStatisticsRepository.cs:76`) are pure DB — a folder-valued RelativePath satisfies all of them with zero changes.
- MediaInfo null is already a first-class state (`MediaFileRepository.cs:37`, `VideoFileInfoReader.cs:58-63`, `FileNameBuilder.cs:374`), so discs need no ffprobe.
- Only ~15 stat/open sites need an `IsDisc` branch, and they cluster in 6 files (DiskScanService, MediaFileTableCleanupService, MediaFileDeletionService, UpgradeMediaFileService, MovieFileMovingService, ManualImportService).

Alternatives considered:
- **Path = the movie folder itself** (disc placed directly at `Movie (2024)/BDMV/`): makes `RelativePath` empty/`"."`, breaks `GetFilesWithRelativePath` (`MediaFileRepository.cs:47`), `GetSceneOrFileName` (`MovieFile.cs:44`), custom-format release-title derivation (`CustomFormatCalculationService.cs:192`), and makes the `DeleteEmptyFolders` handler (`MediaFileDeletionService.cs:136-152`) walk above the movie folder and delete it. Reject.
- **Path = `BDMV` subfolder**: doesn't generalize to VIDEO_TS or ISO, and the atomic unit the user reflinks is the disc folder, not `BDMV`. Reject.
- **Path = `index.bdmv` sentinel file**: maximal compatibility — every `FileExists`/`GetFileSize`/ffprobe site keeps working unchanged (`GetFileSize` returns ~few KB, so `SizeOnDisk` is wrong; `MediaFileTableCleanupService` survives only if `index.bdmv` reaches the scan list, which requires adding `.bdmv` to `MediaFileExtensions`, which would then also make it a *candidate for import as a video file*). Delete/upgrade would remove only the sentinel and orphan the disc. No sentinel exists for VIDEO_TS (`VIDEO_TS.IFO` works) or ISO. Reject as the primary model; it is a viable *fallback* only if you want zero changes to the 15 stat sites.

Minimum change set implied: `DiscType` column + property; `DiskScanService` disc discovery + `GetFolderSize` instead of `GetFileSize` (`:152`); `MediaFileTableCleanupService.Clean` disc-aware existence check (`:38`); `AggregationService.cs:55` / `ImportDecisionMaker.cs:124` / `ImportApprovedMovie.cs:92` / `ManualImportService.cs:397,163,288,315,331,367` size via folder; `MovieFileMovingService.TransferFile` folder transfer + skip internal rename (`:64,76,88,108,143`); `UpgradeMediaFileService.cs:58` and `MediaFileDeletionService.cs:68` route to `RecycleBinProvider.DeleteFolder`; `MediaFileDeletionService.cs:136` guard the empty-folder walk.
