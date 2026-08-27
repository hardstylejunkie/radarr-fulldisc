ROOT `$R` = `/volume1/.@plugins/AppCentral/entware/opt/tmp/claude-1000/-volume1-projects-homelab/d751d8ee-1cc9-4b4f-9291-9539dcc70d01/scratchpad/radarr-src` (all paths below are `$R/...`, i.e. absolute when prefixed).

## 1. Scan flow — `$R/src/NzbDrone.Core/MediaFiles/DiskScanService.cs`

- `Scan(Movie)` `:77`. Guards: movie folder missing `:83-98`, root folder missing/empty → `MovieScanSkippedEvent` `:88`,`:95`.
- **The one enumeration point**: `:130` `var mediaFileList = FilterPaths(movie.Path, GetVideoFiles(movie.Path)).ToList();` — a flat, fully-recursive list of *files only*. Directories are never candidates.
- `:134` `CleanMediaFiles` → `MediaFileTableCleanupService.Clean` (`$R/src/NzbDrone.Core/MediaFiles/MediaFileTableCleanupService.cs:30-47`) deletes any DB `MovieFile` whose `Path.Combine(movie.Path, RelativePath)` is not in that flat file list. **A folder-valued `MovieFile` would be deleted on every rescan here** (`:42`).
- `:137` `MediaFileService.FilterExistingFiles` (static, `$R/src/NzbDrone.Core/MediaFiles/MediaFileService.cs:126`) removes already-known paths; `:140` `GetImportDecisions(unmappedFiles, movie, false)`; `:143` `Import(decisions, false)`.
- `:149-165` size-refresh loop calls `_diskProvider.GetFileSize(path)` on each existing `MovieFile` — throws `FileNotFoundException` for a directory path (`$R/src/NzbDrone.Common/Disk/DiskProviderBase.cs:187-190`); the exception is **not** caught in `Scan`, so a folder-valued MovieFile would abort the whole scan.
- `:176-177` non-video leftovers → extras.
- `GetVideoFiles` `:195-208`: `_diskProvider.GetFiles(path, allDirectories)` then `.Where(MediaFileExtensions.Extensions.Contains(Path.GetExtension(file)))`. Underlying enumerator `$R/src/NzbDrone.Common/Disk/DiskProviderBase.cs:164-172` (`Directory.EnumerateFiles`, files only).
- `FilterPaths` `:225-239` applies four regexes defined at `:72-75`:
  - `ExcludedExtrasSubFolderRegex :72` — extras/extrafanart/behind the scenes/deleted scenes/featurettes/interviews/**other**/**scenes**/sample(s)/shorts/trailers
  - `ExcludedSubFoldersRegex :73` — `@eadir`, `.@__thumb`, `plex versions`, **any dot-prefixed folder**
  - `ExcludedExtraFilesRegex :74`, `ExcludedFilesRegex :75`
  - **None of these match `BDMV/`, `CERTIFICATE/`, `STREAM/`, `PLAYLIST/`, `CLIPINF/`, `BACKUP/`, `VIDEO_TS/`.** So disc payload files *are* returned by the scan; the failure is later (§5a).

## 2. Extension table — `$R/src/NzbDrone.Core/MediaFiles/MediaFileExtensions.cs`

- `.iso` **is** listed, `:56` → `Quality.DVD`. Also `.img :55` → DVD, `.vob :57` → DVD, `.ifo :23` → SDTV, `.m2ts :66` → `Quality.Bluray720p`, `.bin :38`/`.dat :39` → SDTV (BDMV `.bdmv`/`.mpls`/`.clpi`/`.bdjo` are **not** listed).
- `DiskExtensions :71` = `.img/.iso/.vob`; `StreamingExtensions :73`. Used only at `$R/src/NzbDrone.Core/MediaFiles/MediaInfo/VideoFileInfoReader.cs:58-63` → `GetMediaInfo` returns `null` (no ffprobe) for those.
- `GetQualityForExtension :75` consumed at `$R/src/NzbDrone.Core/Parser/QualityParser.cs:97` and `:509` (fallback when the name yields `Quality.Unknown`). So a bare `Movie.iso` gets **DVD**, and a bare `00000.m2ts` would get **Bluray720p** — never `BR-DISK`.
- `Quality.BRDISK` exists: `$R/src/NzbDrone.Core/Qualities/Quality.cs:116` (id 22, BLURAY/1080/`Modifier.BRDISK`), weight `:203`. It is only reachable via the **name** regex `BRDISKRegex` at `$R/src/NzbDrone.Core/Parser/QualityParser.cs:44` (which already matches the tokens `BDMV`, `ISO`, `BR-DISK`, `Full Blu-ray`, `COMPLETE…Bluray`, `BD25/50/66/100`), applied at `:122` and `:146`. Never from an extension.

## 3. `MovieImport/` decision path

`$R/src/NzbDrone.Core/MediaFiles/MovieImport/ImportDecisionMaker.cs`
- `:70-105` builds one `LocalMovie` **per file**; `ExistingFile = movie.Path.IsParentPath(file)` `:97`; `OtherVideoFiles` `:98`.
- `:121` `Parser.ParseMoviePath(localMovie.Path)`; `:124` `_diskProvider.GetFileSize(localMovie.Path)` (directory ⇒ throws); `:126` `_aggregationService.Augment`.
- `:150-153` `AugmentingFailedException` → `ImportRejectionReason.UnableToParse`. **This is the disc killer** (§5a).

`$R/src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/AggregationService.cs`
- `:43` `isMediaFile` = extension in `MediaFileExtensions.Extensions`.
- `:45-53` if `DownloadClientMovieInfo == null && FolderMovieInfo == null && FileMovieInfo == null` **and** `isMediaFile` → `throw new AugmentingFailedException`.
- `:55` `GetFileSize` again; `:58-61` MediaInfo (skipped for iso/img/vob).

Specifications (`$R/src/NzbDrone.Core/MediaFiles/MovieImport/Specifications/`), disc-relevance:

| Spec | Verdict for a disc |
|---|---|
| `NotSampleSpecification.cs:21` accepts if `ExistingFile`; `:27` else `DetectSample` | **OK.** `DetectSample.cs:44-48` already hard-skips `.iso/.img/.m2ts`. `.vob`/`.ifo` are **not** skipped → ffprobe runtime check runs; short VOBs/IFOs → `Sample` (`:71`) or `Indeterminate` (`:57`) if ffprobe fails. VIDEO_TS discs are at risk here. |
| `FreeSpaceSpecification.cs:35` accepts when `ExistingFile`; `:50` compares `localMovie.Size` | Scan-path OK. CDH path: `Size` is the *single file's* size, not the disc's → free-space check will under-estimate a full-folder import. |
| `NotUnpackingSpecification.cs:27` accepts `ExistingFile` | OK. |
| `HasAudioTrackSpecification.cs:18` accepts when `MediaInfo == null` | OK for iso; for `.m2ts` MediaInfo is read → menu/short `.m2ts` may be rejected `NoAudio :28`. |
| `NotMultiPartSpecification.cs:13-17,30` matches `cd|dvd|p(art)?|dis[ck]` + digit anywhere **in the full path** | Fires for release folders named `…Disc 1…`; only rejects if two sibling files collapse to the same string, so usually survives — but a real risk for `VTS_01_*.VOB` sets under a `Disc N` folder. |
| `MatchesFolderSpecification.cs:19` / `MatchesGrabSpecification.cs:20` | accept when `ExistingFile`; CDH path compares folder-vs-file parse. |
| `UpgradeSpecification.cs:32-48` | Once a disc is a MovieFile at BR-DISK (weight 25), any later import is "Not an upgrade" — desired. Conversely a `Bluray720p`-typed m2ts import is trivially replaced. |
| `AlreadyImportedSpecification.cs`, `GrabbedReleaseQualitySpecification.cs:42` | `GrabbedReleaseQuality` will reject when the grabbed release parsed as BR-DISK but the extracted `.m2ts` parses as Bluray720p — **quality mismatch rejection is a real second failure for CDH**. |

## 4. Every existing disc mention in the codebase

Non-test, non-fixture hits only:
- `$R/src/NzbDrone.Core/MediaFiles/MediaFileExtensions.cs:55-57,66,71` — `.img/.iso/.vob/.m2ts` extensions + `DiskExtensions`.
- `$R/src/NzbDrone.Core/MediaFiles/MovieImport/DetectSample.cs:44-48` — sample check skipped for `.iso/.img/.m2ts` (already disc-aware).
- `$R/src/NzbDrone.Core/MediaFiles/MediaInfo/VideoFileInfoReader.cs:58-63` — ffprobe skipped for `DiskExtensions`.
- `$R/src/NzbDrone.Core/Parser/QualityParser.cs:44` — `BRDISKRegex` mentions `BDMV` and `ISO` **as name tokens**; applied `:122`,`:146`.
- `$R/src/NzbDrone.Core/DecisionEngine/Specifications/RawDiskSpecification.cs:11-16` disc-name regexes, `:18` `_dvdContainerTypes = {vob, iso}`, `:19` `_blurayContainerTypes = {m2ts}` → `:43/:55/:61` **hard-rejects every raw-disc release at grab time** (`RejectionType.Permanent`). Must be removed/made optional in the fork.
- Frontend: **zero** hits for `BR-DISK`, `BDMV`, `VIDEO_TS`, disc handling. Only test fixtures (`RawDiskSpecificationFixture.cs:57`, PTP json) elsewhere.

**No code anywhere treats a directory as an importable unit.** Every path in scan/import is file-scoped.

## 5. Exact failure mechanics

### (a) RescanMovie attaches nothing for `…/Movie (2020)/BDMV/…`
It is **not** a `FilterPaths` drop — no regex at `DiskScanService.cs:72-75` matches `BDMV`/`STREAM`/`VIDEO_TS`. The files reach `ImportDecisionMaker`. The kill is the **parser**:

1. `ImportDecisionMaker.cs:121` → `Parser.ParseMoviePath` (`$R/src/NzbDrone.Core/Parser/Parser.cs:152-171`). It tries exactly three strings: `"00000.m2ts"`, `"STREAM 00000.m2ts"` (`:161`, immediate parent only), `"STREAM.m2ts"` (`:167`). It **never walks up to the disc/movie folder name.**
2. Every regex in `ReportMovieTitleRegex` (`Parser.cs:25-65`) and `ReportMovieTitleFolderRegex` (`:67-71`) **requires a `(?<year>(1[89]|20)\d{2})` group**. `00000`, `STREAM`, `VTS_01_1`, `VIDEO_TS` contain no year ⇒ all three attempts return `null` at `Parser.cs:323-324`.
3. `localMovie.FileMovieInfo = null`; scan passes `folderInfo = null` (`DiskScanService.cs:140` → `GetImportDecisions(files, movie, null, null, false, …)`) and `downloadClientItem = null`.
4. `AggregationService.cs:45-52`: all three infos null **and** `isMediaFile` true (`.m2ts`/`.vob` are in the extension table) ⇒ `throw new AugmentingFailedException`.
5. `ImportDecisionMaker.cs:150-153` catches it ⇒ `ImportRejection(UnableToParse, "Unable to parse file")` ⇒ `ImportDecision.Approved == false` ⇒ `ImportApprovedMovie` skips it (`ImportApprovedMovie.cs:63-64` filters `decision.Approved`) ⇒ no `MovieFile` row ⇒ `hasFile` stays false.

(`.bdmv/.mpls/.clpi` files are additionally invisible: not in `MediaFileExtensions.Extensions`, dropped at `DiskScanService.cs:201`. `VIDEO_TS.IFO`/`.VOB` survive step 1–2 the same way and die identically at step 4/5, or later at `NotSampleSpecification` since `.vob` is not in `DetectSample.cs:44`'s skip list.)

### (b) CDH import keeps only the largest file
Two stacked places:
1. `$R/src/NzbDrone.Core/MediaFiles/DownloadedMovieImportService.cs:202` flattens the download into `FilterPaths(dir, GetVideoFiles(dir))` — N separate `.m2ts` candidates; `:218` `GetImportDecisions(videoFiles, …)` — one decision per file. Here `folderInfo` **is** non-null (`:195`, parsed from the release folder name), so `AugmentingFailedException` does *not* fire and the m2ts files become approved candidates.
2. `$R/src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs:63-73` sorts approved decisions by quality then `LocalMovie.Size` descending (`:68`, `:73`), then `:81-86` — the moment one decision for `Movie.Id` has been imported, **every subsequent decision for the same movie returns `"Movie has already been imported"`**. Exactly one file (the largest `.m2ts`) becomes the `MovieFile`; menus, playlists, `CLIPINF`, `BDMV/BACKUP` are dropped. It is then renamed via `UpgradeMediaFileService.cs:36` → `MovieFileMovingService.cs:73-83` (`BuildFileName`/`BuildFilePath`, `TransferMode.Move`), and `DownloadedMovieImportService.cs:226-239` deletes the source folder.

## 6. Minimal intercept set for "disc folder or ISO = one importable item"

**Discovery (must return the folder as a candidate):**
1. `$R/src/NzbDrone.Core/MediaFiles/DiskScanService.cs:195-208` `GetVideoFiles` — add disc-root detection: before/while enumerating, if a directory contains `BDMV/` or `VIDEO_TS/`, emit that **directory path** as a single candidate and suppress all files beneath it. (Symmetrically `GetNonVideoFiles :210-223` must suppress them too, or every disc file becomes an "extra".)
2. `$R/src/NzbDrone.Core/MediaFiles/DiskScanService.cs:225-239` `FilterPaths` — ensure the disc root survives and its children are dropped (cheapest place to enforce the suppression, since `ManualImportService.cs:83,225,234,243` and `DownloadedMovieImportService.cs:202` all funnel through it).
3. `$R/src/NzbDrone.Core/MediaFiles/DiskScanService.cs:149-165` — guard the size-refresh loop: use `GetFolderSize` when the `MovieFile` path is a directory (else `DiskProviderBase.cs:187-190` throws and aborts the scan).
4. `$R/src/NzbDrone.Core/MediaFiles/MediaFileTableCleanupService.cs:42` — the disc-root path must be in `filesOnDisk` or the record is deleted each rescan; (1)+(2) satisfy this only if the emitted path is byte-identical to the stored `RelativePath` join.

**Sizing / metadata:**
5. `$R/src/NzbDrone.Core/MediaFiles/MovieImport/ImportDecisionMaker.cs:124` and `$R/src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/AggregationService.cs:55` — `GetFileSize` → `GetFolderSize` (`$R/src/NzbDrone.Common/Disk/DiskProviderBase.cs:176-181`) when path is a directory.
6. `$R/src/NzbDrone.Core/MediaFiles/MovieImport/ImportApprovedMovie.cs:92` — same substitution when writing `movieFile.Size`.
7. `$R/src/NzbDrone.Core/MediaFiles/MovieImport/Aggregation/AggregationService.cs:58-61` — skip ffprobe for disc roots (mirror the `VideoFileInfoReader.cs:58-63` guard, or extend `DiskExtensions` concept to a `IsDiscPath()` helper).

**Parsing / quality (fixes §5a):**
8. `$R/src/NzbDrone.Core/Parser/Parser.cs:152-171` `ParseMoviePath` — for a disc root, parse the **directory's own name** (and, for a nested `…/Movie (2020)/Disc/BDMV`, walk ancestors) instead of `fileInfo.Name`. Without this, `AggregationService.cs:45-52` still throws.
9. `$R/src/NzbDrone.Core/MediaFiles/MediaFileExtensions.cs:56,66` + `$R/src/NzbDrone.Core/Parser/QualityParser.cs:97,509` — force `Quality.BRDISK` for disc roots and `.iso`, rather than `DVD`/`Bluray720p`. Cheapest single hook: an early return in `QualityParser.ParseQuality` when `IsDiscPath(name)`. `BRDISKRegex` (`QualityParser.cs:44`) already handles well-named releases; only the bare-path case needs the new branch.

**Specification bypass:**
10. `$R/src/NzbDrone.Core/MediaFiles/MovieImport/DetectSample.cs:44-48` — extend the skip set with disc roots and `.vob`/`.ifo` (otherwise `NotSampleSpecification.cs:29-36` rejects VIDEO_TS on `Indeterminate`).
11. `$R/src/NzbDrone.Core/MediaFiles/MovieImport/Specifications/NotMultiPartSpecification.cs:30` — early-accept disc roots (`Disc N` release names match the regex at `:15`).
12. `$R/src/NzbDrone.Core/DecisionEngine/Specifications/RawDiskSpecification.cs:31-64` — must become opt-out (config flag) or the fork can never *grab* a disc release.
13. Optional: `$R/src/NzbDrone.Core/MediaFiles/MovieImport/Specifications/GrabbedReleaseQualitySpecification.cs:42` — with (9) the grabbed BR-DISK quality now matches the imported quality, so no change needed once 9 lands.

**Atomic import / transfer (fixes §5b):**
14. `$R/src/NzbDrone.Core/MediaFiles/DownloadedMovieImportService.cs:202` — same disc-root collapse as (1); this alone reduces N decisions to 1 and makes `ImportApprovedMovie.cs:81-86`'s "already imported" short-circuit a no-op.
15. `$R/src/NzbDrone.Core/MediaFiles/MovieFileMovingService.cs:73-100` (`MoveMovieFile`/`CopyMovieFile`) and `:102-143` `TransferFile` — for a disc root, skip `BuildFileName`/`BuildFilePath` renaming (`:75-76`, `:87-88`), keep the folder name verbatim, and route to `$R/src/NzbDrone.Common/Disk/DiskTransferService.cs:44` `TransferFolder` (recursive, `:109`) instead of `TransferFile` (`:256`). `TransferFile` also asserts `_diskProvider.FileExists(movieFilePath)` at `MovieFileMovingService.cs:110`.
16. `$R/src/NzbDrone.Common/Disk/TransferMode.cs` — no reflink mode exists (`Move|Copy|HardLink` only); a `Reflink` flag + `DiskTransferService.cs:319-324`-style `TryCreate…` branch is the place to add btrfs cloning.
17. `$R/src/NzbDrone.Core/MediaFiles/DownloadedMovieImportService.cs:116-161` `ShouldDeleteFolder` — will see non-sample video files inside the disc and return false at `:138`; needs a disc-aware branch so `Move`-mode imports clean up.

Smallest viable core: a single `IsDiscPath(path)` helper + hooks **1, 2, 5, 6, 8, 9, 15** (scan path becomes functional with 1,2,5,6,8,9; CDH additionally needs 14,15).
