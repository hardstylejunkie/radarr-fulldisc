Findings below. All paths are under `/volume1/.@plugins/AppCentral/entware/opt/tmp/claude-1000/-volume1-projects-homelab/d751d8ee-1cc9-4b4f-9291-9539dcc70d01/scratchpad/radarr-src/` (abbreviated `$SRC`).

## 1. BR-DISK detection & ranking

`$SRC/src/NzbDrone.Core/Parser/QualityParser.cs`
- `:17-37` `SourceRegex`; the `bluray` group at `:18` already includes `BDISO|BD25|BD50|BR[-_. ]?DISK|UHD2?BD`. A disc folder name must match this group first or nothing downstream fires.
- `:44-45` `BRDISKRegex` — the whole BR-DISK gate. Positive branches: `(Bluray|BD|HD-DVD) AND (AVC|HEVC|VC-1|MVC|MPEG-2|BDMV|ISO)`, or `COMPLETE|Disc|Disk` + `Bluray/HD-DVD`, or `3D-BD`, `BR-DISK`, `Full-Bluray`, `(BD|UHD)(25|50|66|100|ISO)`. Leading negative lookahead kills it on `DVD` (non-HD), `BDRip`, `720p`, `MKV`, `XviD`, `WMV`, `REMUX`, `1080p+HEVC`, `x264/x265`. Note: `VIDEO_TS`, `BDMV` alone (without a Bluray/BD token), `.iso` as an *extension*, and plain `DISC1`/`Disc 1` do **not** match.
- `:88-110` `ParseQuality(name)` → `ParseQualityName`, then extension fallback at `:93-107` (`GetQualityForExtension`), stamping `QualityDetectionSource.Extension` on all three detection sources.
- `:112-122` `ParseQualityName`; `:122` `brDiskMatch`; `:124` RawHD is suppressed when `brDiskMatch`.
- `:142-148` the only place `Quality.BRDISK` is assigned: requires `sourceMatch.Groups["bluray"].Success` **and** `brDiskMatch`, then early-returns. Resolution is ignored.

`$SRC/src/NzbDrone.Core/Qualities/Quality.cs`
- `:116` `BRDISK => new Quality(22, "BR-DISK", QualitySource.BLURAY, 1080, Modifier.BRDISK)` — resolution is hard-coded 1080 (so a UHD disc still lands as BR-DISK).
- `:158` membership in `All`; `:203` `QualityDefinition(BRDISK) { Weight = 25, MinSize = 0, MaxSize = null }` — second-highest weight, above Remux-2160p (24), below RAWHD (26). `MaxSize = null` ⇒ no size cap, which is what a 40 GB folder needs.

`$SRC/src/NzbDrone.Core/Qualities/Modifier.cs:9` `BRDISK = 4` (between `RAWHD` and `REMUX`). `$SRC/src/NzbDrone.Core/Qualities/QualitySource.cs:14` `BLURAY = 9` (max).
`$SRC/src/NzbDrone.Core/Profiles/Qualities/QualityProfileService.cs:160` — BRDISK is in the default *unselected/last* group of new quality profiles.

`$SRC/src/NzbDrone.Core/MediaFiles/MediaFileExtensions.cs`
- `:56` **`{ ".iso", Quality.DVD }`** — an ISO imported today gets DVD, not BR-DISK. `:55` `.img`→DVD, `:57` `.vob`→DVD, `:66` `.m2ts`→`Bluray720p`, `:23` `.ifo`→SDTV.
- `:69` `Extensions` (= all keys, so `.iso`/`.img`/`.vob`/`.ifo`/`.m2ts` count as "media files"), `:71` `DiskExtensions = [".img", ".iso", ".vob"]`, `:75` `GetQualityForExtension`.
- `DiskExtensions` is referenced in exactly one place: `$SRC/src/NzbDrone.Core/MediaFiles/MediaInfo/VideoFileInfoReader.cs:58-59` (skip MediaInfo probe). It is **not** used to gate importing.

## 2. How Quality is decided at import

Pipeline: `ImportDecisionMaker.GetDecision` → `AggregationService.Augment` → `AggregateQuality` (Order 1) → 5 `IAugmentQuality` augmenters merged by confidence.

`$SRC/src/NzbDrone.Core/MediaFiles/MovieImport/ImportDecisionMaker.cs`
- `:121` `localMovie.FileMovieInfo = Parser.Parser.ParseMoviePath(localMovie.Path)` — for a **disc folder path** `Parser.cs:152-171` does `new FileInfo(path)`, so `fileInfo.Name` is the *folder* name and `ParseMovieTitle(name, isDir: true)` runs on it. So a folder literally named `Movie.2020.COMPLETE.BLURAY-1080p-GRP` already yields BR-DISK via the FileName augmenter. A folder named `Movie (2020)` yields Unknown.
- `:124` `localMovie.Size = _diskProvider.GetFileSize(localMovie.Path)` — **throws for a directory**; caught by `:154` generic catch → `ImportRejectionReason.Error`. First hard blocker for disc folders.
- `:60-70` / `:89-99` `LocalMovie` construction; `FolderMovieInfo = folderInfo` (`:94`).

`$SRC/src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/AggregationService.cs`
- `:43` `isMediaFile` = extension in `MediaFileExtensions.Extensions` (false for a folder, **true** for `.iso`).
- `:45-53` throws `AugmentingFailedException` only when all three ParsedMovieInfos are null *and* it is a media file.
- `:55` second `GetFileSize(localMovie.Path)` — same directory problem.
- `:58-61` MediaInfo probe (skipped for folders because `isMediaFile` false; for `.iso` `VideoFileInfoReader.cs:58` skips it).

`$SRC/.../Aggregation/Aggregators/AggregateQuality.cs`
- `:36-86` merge loop. `:46-51` source: **first non-Unknown wins** unless a later augmenter has strictly higher `Confidence`. `:60-65` modifier: a *numerically higher* modifier wins outright (so `BRDISK`(4) beats `NONE/REGIONAL/SCREENER/RAWHD`, but `REMUX`(5) from any later augmenter would override BR-DISK).
- `:90` `QualityFinder.FindBySourceAndResolution(source, resolution, modifier)` — for `(BLURAY, 1080, BRDISK)` this exact-matches `Quality.BRDISK` (`QualityFinder.cs:14`). For `(BLURAY, 2160, BRDISK)` there is **no** exact match and no unknown-resolution match, so `:42-57` falls through to `Quality.Unknown`. Any disc intercept must force resolution 1080 (or bypass the finder).
- `:118` `localMovie.Quality = quality`.

Augmenter order / sources (`Confidence.cs`: `Fallback < Default < Tag < MediaInfo`):
- `AugmentQualityFromFileName.cs:9` Order 1 ← `localMovie.FileMovieInfo` (parsed from the item path).
- `AugmentQualityFromFolder.cs:9` Order 2 ← `localMovie.FolderMovieInfo` (the *download* folder, set only from `DownloadedMovieImportService.cs:195`).
- `AugmentQualityFromDownloadClientItem.cs:9` Order 3 ← download-client item title.
- `AugmentQualityFromMediaInfo.cs:14` Order 4 ← `Confidence.MediaInfo`, the strongest; harmless for discs since MediaInfo is skipped.
- `AugmentQualityFromReleaseName.cs:11,:29-35` Order 5 ← **grab-history fallback**: `_downloadHistoryService.GetLatestGrab(downloadClientItem.DownloadId)` then `QualityParser.ParseQuality(history.SourceTitle)`. Returns null when `downloadClientItem == null`, i.e. **unavailable on library rescan**.

Consequence for a disc already placed on disk: `DiskScanService.cs:130,140` calls `GetImportDecisions(unmappedFiles, movie, false)` → `ImportDecisionMaker.cs:60-63` passes `downloadClientItem = null, folderInfo = null`. Only the FileName augmenter runs. Quality for a rescanned disc must therefore come from the **disc folder's own name** or from a new disc-aware augmenter.

## 3. Custom-format score on import

- Computed at `$SRC/src/NzbDrone.Core/MediaFiles/MovieImport/ImportDecisionMaker.cs:144-145`: `_formatCalculator.ParseCustomFormat(localMovie)` then `QualityProfile.CalculateCustomFormatScore(...)` into `localMovie.CustomFormatScore`.
- **It is not persisted.** `$SRC/src/NzbDrone.Core/MediaFiles/MovieFile.cs:13-28` has no score/CustomFormats column. It is recomputed on read at `$SRC/src/Radarr.Api.V3/MovieFiles/MovieFileResource.cs:92-99` via `ParseCustomFormat(model, movie)`.
- Recompute source-of-truth: `$SRC/src/NzbDrone.Core/CustomFormats/CustomFormatCalculationService.cs:175-214` — release title is `SceneName` → `OriginalFilePath` → `Path.GetFileName(RelativePath)` (`:179-193`), plus `Size = movieFile.Size` (`:210`) and `Filename = Path.GetFileName(RelativePath)` (`:213`). For a disc MovieFile these all resolve to the disc **folder** name, so setting `SceneName` to the release name at import keeps CF scores stable and size-based CFs correct (given folder size).
- The **grabbed release's score is not reused** for the MovieFile; only `IndexerFlags` are carried over from grab history (`$SRC/src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs:100-114`). The grab score is stored only in history data (`$SRC/src/NzbDrone.Core/History/HistoryService.cs:155`, `$SRC/src/NzbDrone.Core/Download/History/DownloadHistoryService.cs:119`).
- LocalMovie variant: `CustomFormatCalculationService.cs:120-125` uses `SceneName ?? Path.GetFileName(localMovie.Path)` — folder name works unchanged.

## 4. Rename / move paths that can touch a MovieFile

Every rename or move funnels through **one** interface, `IMoveMovieFiles`:

`$SRC/src/NzbDrone.Core/MediaFiles/MovieFileMovingService.cs`
- `:61-71` `MoveMovieFile(movieFile, movie)` — the *rename in place* path. `:64` `BuildFilePath(movie, newFileName, Path.GetExtension(movieFile.RelativePath))`.
- `:73-83` `MoveMovieFile(movieFile, localMovie)` — import-move.
- `:85-100` `CopyMovieFile(movieFile, localMovie)` — import-copy/hardlink (`:92` `CopyUsingHardlinks`).
- `:102-160` `TransferFile` — `:110` `_diskProvider.FileExists` throws `FileNotFoundException` for a folder (second hard blocker); `:143` `_diskTransferService.TransferFile` (file-only, no `TransferFolder`); `:127-139` script-import escape hatch that can recursively re-invoke `MoveMovieFile` on `RenameRequested`.
- `:162-204` `EnsureMovieFolder` / `:206-226` `CreateFolder` — folder creation + permissions; reusable for discs.

Only two callers exist (verified by grep, no others):
- `$SRC/src/NzbDrone.Core/MediaFiles/UpgradeMediaFileService.cs:74-81` — import path (`CopyMovieFile`/`MoveMovieFile`), reached from `ImportApprovedMovie.cs:136` when `newDownload`.
- `$SRC/src/NzbDrone.Core/MediaFiles/RenameMovieFileService.cs:101` — the rename path.

`$SRC/src/NzbDrone.Core/MediaFiles/RenameMovieFileService.cs`
- `:52-64` `GetRenamePreviews` (API `GET /api/v3/rename?movieId=`, `$SRC/src/Radarr.Api.V3/Movies/RenameMovieController.cs:27`).
- `:66-87` `GetPreviews` — `:73` `BuildFilePath(..., Path.GetExtension(movieFilePath))`. For an **extensionless disc folder** this hits `FileNameBuilder.cs:163` `Ensure(extension).IsNotNullOrWhiteSpace()` → throws, **uncaught** here (preview endpoint 500s). For an `.iso` it succeeds and the ISO **will** be renamed.
- `:89-138` `RenameFiles` — `:101` move, `:103-104` DB update, `:114` `MovieFileRenamedEvent`, `:132` `RemoveEmptySubfolders(movie.Path)` (dangerous near disc internals? no — BDMV dirs are non-empty), `:134` `MovieRenamedEvent`.
- `:140-150` `Execute(RenameFilesCommand)`, `:152-166` `Execute(RenameMovieCommand)`.

UI entry points for "Rename Files":
- `$SRC/frontend/src/Organize/OrganizePreviewModalContent.tsx:92-104` → `executeCommand({ name: commandNames.RENAME_FILES, files, movieId })` (`$SRC/frontend/src/Commands/commandNames.js:15`). Preview data comes from `organizePreviewActions` → `GET /rename`.
- `$SRC/frontend/src/Movie/Index/Select/MovieIndexSelectFooter.tsx:6,47,169` → `RENAME_MOVIE` bulk command (`commandNames.js:16`).
- `$SRC/frontend/src/Movie/Details/MovieDetails.tsx:206-219,268-273,597,928-931` — the per-movie Organize button + spinner state.

Downstream rename fan-out that would otherwise walk into disc internals: `$SRC/src/NzbDrone.Core/Extras/ExtraService.cs:143-162` (`MoveFilesAfterRename` on `MovieRenamedEvent`, and `ImportApprovedMovie.cs:160-165`), implemented in `$SRC/src/NzbDrone.Core/Extras/Files/ExtraFileManager.cs:51` and subclasses (`SubtitleService.cs:66`, `OtherExtraService.cs:59`, `MetadataService.cs:155`).

FileNameBuilder surface: `$SRC/src/NzbDrone.Core/Organizer/FileNameBuilder.cs:105-159` `BuildFileName` (`:112-115` — when `namingConfig.RenameMovies == false` it returns `GetOriginalTitle(movieFile, false)`, i.e. the existing basename, which for a disc = the folder name), `:161-168` `BuildFilePath` (requires non-empty extension), `:644-667` `GetOriginalTitle`/`GetOriginalFileName`.

## 5. Movie FOLDER rename/move — safe for discs

There is **no** folder-rename-on-refresh in Radarr. `RefreshMovieService.cs` never touches `movie.Path` (only `:145` reads it for root-folder detection). Folder renames are explicit and user-triggered:

- `$SRC/src/Radarr.Api.V3/Movies/MovieController.cs:249-265` — `PUT /movie?moveFiles=true` pushes `MoveMovieCommand`.
- `$SRC/src/Radarr.Api.V3/Movies/MovieEditorController.cs:106-113` — bulk edit pushes `BulkMoveMovieCommand`; `:121` `UpdateMovie(list, useExistingRelativeFolder: !MoveFiles)`.
- `$SRC/src/NzbDrone.Core/Movies/MoveMovieService.cs:61-82` — `_diskTransferService.**TransferFolder**(sourcePath, destinationPath, TransferMode.Move)`, i.e. the whole movie folder moves as a unit; `:92-96` `MoveMovieCommand`, `:98-115` `BulkMoveMovieCommand` with `:109` `GetMovieFolder(movie)`.
- `$SRC/src/NzbDrone.Core/Movies/MovieService.cs:258-271` + `$SRC/src/NzbDrone.Core/Movies/MoviePathBuilder.cs:28-42` recompute `movie.Path` from `FileNameBuilder.GetMovieFolder` (`FileNameBuilder.cs:170-205`, folder-token only — no file/quality tokens).

**Verdict:** movie-folder rename/move is disc-safe as-is — it is a single `TransferFolder` and never inspects or renames anything inside. The only follow-up needed is that `MovieFile.RelativePath` stays valid (it is relative to `movie.Path`, so it survives), and a rescan afterwards must re-recognize the disc.

## Conclusion — exact intercept list

**(a) Quality assignment for a disc item**
1. `QualityParser.cs:44` — extend `BRDISKRegex` (or add a sibling `DiscStructureRegex`) so bare `BDMV`, `VIDEO_TS`, `Disc`/`Disk` without a Bluray token, and `.iso`/`.img` filenames qualify; the current `(?<!HD[._ -]|HD)DVD` veto also kills DVD-Video discs.
2. `QualityParser.cs:142-148` — the sole `Quality.BRDISK` assignment; requires `SourceRegex` `bluray` group to have matched (`:18`). A pure `VIDEO_TS`/`BDMV` folder name matches neither.
3. **Preferred single intercept:** add `AugmentQualityFromDiscStructure : IAugmentQuality` (new file next to `.../Augmenters/Quality/`) returning `AugmentQualityResult(BLURAY, Confidence.MediaInfo, 1080, Confidence.MediaInfo, Modifier.BRDISK, Confidence.MediaInfo, ...)` when the path is a disc, and register it. `Confidence.MediaInfo` is the top rank at `AggregateQuality.cs:46-65`, and `Modifier.BRDISK`(4) survives everything except `REMUX`. Order must be ≥ 5 so it runs last. Watch `AggregateQuality.cs:90` + `QualityFinder.cs:11-22`: resolution must be forced to **1080** or `FindBySourceAndResolution` returns `Unknown` for 2160.
4. `MediaFileExtensions.cs:56` — remap `.iso` (and `.img`) from `Quality.DVD` to BR-DISK, or exclude them from the extension fallback at `QualityParser.cs:93-107`.
5. `MediaFileExtensions.cs:71` `DiskExtensions` — the natural existing constant to key ISO handling off; today used only by `VideoFileInfoReader.cs:58`.
6. Enabling prerequisites (blockers, not quality logic): `ImportDecisionMaker.cs:124` and `AggregationService.cs:55` both call `GetFileSize` on the item path — must branch to a recursive folder-size for disc items (this is also where `MovieFile.Size` = folder size originates, since `ImportApprovedMovie` copies `localMovie.Size`).
7. `ImportDecisionMaker.cs:121` (`ParseMoviePath` on a directory) already yields the disc folder name as `FileMovieInfo`; setting `localMovie.SceneName` to that name keeps CF scoring intact via `CustomFormatCalculationService.cs:179-193`.

**(b) Making disc MovieFiles rename-proof while keeping folder rename**

Single choke point — everything routes through `IMoveMovieFiles` (`MovieFileMovingService.cs:18-23`); only 2 callers.

1. `MovieFileMovingService.cs:61` `MoveMovieFile(movieFile, movie)` — **primary guard**: if `movieFile` is a disc item, return `movieFile` unchanged (or throw `SameFilenameException`, which `RenameMovieFileService.cs:120-123` already swallows and logs benignly). This alone neutralizes the entire "Rename Files"/Organize path.
2. `RenameMovieFileService.cs:66-87` `GetPreviews` — filter disc files out of the preview loop *before* `:73` `BuildFilePath`, otherwise the extensionless folder throws in `FileNameBuilder.cs:163` and 500s the `/rename` endpoint; and `.iso` files would be offered for rename.
3. `RenameMovieFileService.cs:93` — skip disc entries in the `RenameFiles` loop (belt-and-braces, keeps `RenamedMovieFile`/`MovieRenamedEvent` clean so `ExtraService.cs:153-162` never fans out over disc internals).
4. `MovieFileMovingService.cs:73` / `:85` (import move/copy) — do **not** block; instead branch to a folder-aware transfer. `:110` `FileExists` and `:143` `TransferFile` must become `FolderExists`/`TransferFolder` for disc items, and `:64/:76/:88` `BuildFilePath(..., Path.GetExtension(...))` must be replaced with "destination = `movie.Path` + original disc folder name" so internals are never renamed.
5. `MovieFileMovingService.cs:127-139` — the `ScriptImportDecision.RenameRequested` branch re-enters `MoveMovieFile`; guard 1 covers it, but confirm the disc case doesn't loop.
6. `ImportApprovedMovie.cs:140` (`RelativePath = movie.Path.GetRelativePath(movieFile.Path)`) — for the "already placed, rescan" case this correctly yields the disc folder name as `RelativePath`; nothing to block.
7. `FileNameBuilder.cs:112-115` is *not* a sufficient guard — it only applies when the global `RenameMovies` setting is off, and it still returns a name that `MoveMovieFile` will act on.
8. Leave untouched (already disc-safe): `MoveMovieService.cs:61-82` (`TransferFolder` of the whole movie folder), `MoviePathBuilder.cs:28-42`, `FileNameBuilder.cs:170-205` `GetMovieFolder`. Movie-folder rename never reaches inside the disc.
