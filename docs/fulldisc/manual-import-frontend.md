ROOT = `/volume1/.@plugins/AppCentral/entware/opt/tmp/claude-1000/-volume1-projects-homelab/d751d8ee-1cc9-4b4f-9291-9539dcc70d01/scratchpad/radarr-src` (all paths below are `ROOT/...`, i.e. absolute).

# 1. ManualImportService — how folders are listed

`ROOT/src/NzbDrone.Core/MediaFiles/MovieImport/Manual/ManualImportService.cs`

- **Two entry points.** `GetMediaFiles(int movieId)` :75 (library/"Manage Files" path) and `GetMediaFiles(path, downloadId, movieId, filterExistingFiles)` :104 (download/folder path). `ReprocessItem(...)` :132 recomputes one row after the user changes movie/quality/language.
- **:83** library listing = `_diskScanService.FilterPaths(movie.Path, _diskScanService.GetVideoFiles(movie.Path))` → **only files with video extensions**. A `Movie (2009)/BDMV/STREAM/*.m2ts` tree yields N m2ts rows, not one disc row. A `.iso` yields nothing (not a video extension).
- **:118-129** is the fork's key branch: if `path` is a folder → `ProcessFolder`; if it's a file → single `ProcessFile`. There is **no third case for "folder that is itself the item"**. A disc-aware fork needs a check right at :118 (`IsDiscFolder(path)` → return one item) and inside `ProcessFolder` :234-239 where subfolders are recursed into blindly (`GetDirectories(baseFolder)` then `SelectMany(ProcessFolder)`) — BDMV/ and VIDEO_TS/ subfolders get recursed and exploded there.
- **:243-246** the "movie known" branch: `GetVideoFiles(baseFolder)` → `_importDecisionMaker.GetImportDecisions(movieFiles, ...)`, one item per file.
- **Size is computed from a file, always.** `MapItem` :367 and :397, plus :97, :288, :315, :331, :163 all call `_diskProvider.GetFileSize(path)`. `DiskProviderBase.GetFileSize` (`ROOT/src/NzbDrone.Common/Disk/DiskProviderBase.cs:183-190`) **throws `FileNotFoundException` if the path is a directory**. So the moment a disc folder path reaches any of these, manual import throws (caught at :304 for `ProcessFile`, uncaught in `MapItem`/:397 for the movieFile-backed variant). This is the single highest-value backend change for this surface: a `GetPathSize()` that folder-walks.
- **:363** `item.Name = Path.GetFileNameWithoutExtension(path)` — for `.../Movie (2009) BDMV` gives `Movie (2009) BDMV`; for `Movie.iso` strips `.iso`. Acceptable but worth a disc-aware override.
- **`ManualImportItem`** (`.../Manual/ManualImportItem.cs:9-26`) is the DTO: Path/RelativePath/FolderName/Name/Size/Movie/MovieFileId/Quality/Languages/ReleaseGroup/DownloadId/CustomFormats/CustomFormatScore/IndexerFlags/Rejections. **Add `DiscType` (None/Bdmv/VideoTs/Iso) here**; it flows to the API resource unchanged.
- **`ManualImportFile`** (`.../Manual/ManualImportFile.cs:36-45`) is the POST-back shape (Path, FolderName, Quality, Languages, ReleaseGroup, IndexerFlags, DownloadId, MovieId). `Execute(ManualImportCommand)` :405-507 builds a `LocalMovie` with `Size = 0` (:432) and hands it to `_importApprovedMovie.Import`; `existingFile` at :419 is `movie.Path.IsParentPath(file.Path)` — this works unchanged for a disc folder already inside the movie folder, which is exactly the user's reflink-placement scenario.
- **:491-499** post-import folder cleanup uses `ShouldDeleteFolder` — must not nuke a disc folder that was reflinked in place.

# 2. Radarr.Api.V3 request/response shapes

- `ROOT/src/Radarr.Api.V3/ManualImport/ManualImportController.cs:27` `GET /api/v3/manualimport?folder=&downloadId=&movieId=&filterExistingFiles=`; :39 `POST` reprocess (body `List<ManualImportReprocessResource>`). :80 `AddQualityWeight` does `Quality.DefaultQualityDefinitions.Single(q => q.Quality == item.Quality.Quality)` — **`.Single()` throws if a new custom quality id is introduced** and not registered in `Quality.DefaultQualityDefinitions`. If the fork adds a synthetic disc quality rather than reusing BR-DISK, this line breaks the whole listing. Reusing existing `Quality.BRDISK` (id 22, `ROOT/src/NzbDrone.Core/Qualities/Quality.cs:116`, weight 25 at :203) / `Quality.DVDR` (id 23, :93) avoids this entirely.
- `ROOT/src/Radarr.Api.V3/ManualImport/ManualImportResource.cs:17-32` response fields; `ToResource` :37-67 sets `Id = HashConverter.GetHashInt31(model.Path)` (path-derived id — stable for a folder path, no change needed). **Add `DiscType` at :31-ish and map it at :65.**
- `ROOT/src/Radarr.Api.V3/ManualImport/ManualImportReprocessResource.cs` — reprocess request body.
- `ROOT/src/Radarr.Api.V3/MovieFiles/MovieFileResource.cs:16-32` — `MovieId, RelativePath, Path, Size, DateAdded, SceneName, ReleaseGroup, Edition, Languages, Quality, CustomFormats, CustomFormatScore, IndexerFlags, MediaInfo, OriginalFilePath, QualityCutoffNotMet`. `MediaInfo` is already nullable via `MediaInfoResourceMapper.ToResource` (`ROOT/src/Radarr.Api.V3/MovieFiles/MediaInfoResource.cs:29-34`, `if (model == null) return null;`). **Add `DiscType` here** — one field, mapped in both `ToResource` overloads (:44-62 and :72-90).
- `ROOT/src/Radarr.Api.V3/MovieFiles/MovieFileController.cs` — `GET` :63 (by movieId/movieFileIds), `PUT` by id :87, `PUT editor` :111 (obsolete), `PUT bulk` :193, `DELETE` :157, `DELETE bulk` :173. All are metadata-only edits (quality/languages/edition/releaseGroup/sceneName/indexerFlags); none touches path. Nothing here breaks for a disc — **but `DELETE` routes into `_mediaFileDeletionService.DeleteMovieFile` which does a file delete, not a recursive folder delete.**
- `ROOT/src/Radarr.Api.V3/Movies/RenameMovieController.cs` + `RenameMovieResource.cs:8-14` (`MovieId, MovieFileId, ExistingPath, NewPath`) feed the rename/organize preview. For a disc the fork should return **no** preview rows (never rename internals) — easiest guard is in the backend preview generator, so the UI naturally shows "everything is named correctly".
- `ROOT/src/Radarr.Api.V3/FileSystem/FileSystemController.cs` — powers the folder browser used by the interactive-import folder picker.

# 3. Frontend components that render MovieFile / import data

Interactive import:
- `ROOT/frontend/src/InteractiveImport/InteractiveImport.ts:20-35` — TS model of the API resource (**add `discType?`**).
- `ROOT/frontend/src/InteractiveImport/InteractiveImportModal.tsx` — modal shell.
- `ROOT/frontend/src/InteractiveImport/Interactive/InteractiveImportModalContent.tsx` — columns defined :78-134 (`relativePath, movie, releaseGroup, quality, languages, size, customFormats, indexerFlags, rejections`); import submit at :426-542, builds `InteractiveImportCommandOptions` :492-502 and the "metadata-only update of an existing MovieFile" path :476-490.
- `ROOT/frontend/src/InteractiveImport/Interactive/InteractiveImportRow.tsx` — the row. `relativePath` cell :277-279; quality :306-316; size `formatBytes(size)` :330. **:108 auto-select requires `size > 0`** — a disc whose size comes back 0 (because `GetFileSize` failed) silently won't auto-select. **:330 is where a `Full Disc (BDMV)` / `Full Disc (ISO)` badge slots in most naturally** (next to relativePath at :277, or as a `Label` beside `MovieQuality` at :314).
- `ROOT/frontend/src/InteractiveImport/Interactive/InteractiveImportRowCellPlaceholder.tsx`
- `ROOT/frontend/src/InteractiveImport/Folder/InteractiveImportSelectFolderModalContent.tsx` (+ `FavoriteFolderRow.tsx`, `RecentFolderRow.tsx`) — folder picker, `onFolderSelect(folder)` :57.
- Sub-pickers: `Movie/SelectMovieModal(.Content|Row|TableHeader).tsx`, `Quality/SelectQualityModal(.Content).tsx`, `Language/SelectLanguageModal(.Content).tsx`, `ReleaseGroup/SelectReleaseGroupModal(.Content).tsx`, `IndexerFlags/SelectIndexerFlagsModal(.Content).tsx` — all under `ROOT/frontend/src/InteractiveImport/`.
- `ROOT/frontend/src/Store/Actions/interactiveImportActions.js` — `defaultState` :26, `sortKey: 'relativePath'` :33.

MovieFile surfaces:
- `ROOT/frontend/src/MovieFile/MovieFile.ts:7-22` — TS model. **Note: `edition` is missing from this interface** even though the API returns it and `FileEditModalContentConnector.js:34` reads `movieFile.edition`. Add `discType` here too.
- `ROOT/frontend/src/MovieFile/Editor/MovieFileEditorRow.js` — **the movie-details file table row**; column switch at :106-348: `relativePath` :116, `customFormats` :128, `customFormatScore` :138, `indexerFlags` :156, `languages` :174, `quality` :197, `audioInfo` :221, `audioLanguages` :235, `subtitleLanguages` :249, `videoCodec` :263, `videoDynamicRangeType` :277, `size` :291, `releaseGroup` :303, `dateAdded` :314, `actions` :324.
- `ROOT/frontend/src/MovieFile/Editor/MovieFileEditorTable.js`, `MovieFileEditorTableContent.js` (:45-55 maps rows), `MovieFileEditorTableContentConnector.js` (:27 filters `movieFiles.items` by movieId).
- `ROOT/frontend/src/MovieFile/MediaInfo.tsx:48-93` — per-cell media info; **:52 `if (!movieFile?.mediaInfo) return null;` → already null-safe**, cells just render empty.
- `ROOT/frontend/src/MovieFile/Editor/MediaInfo.tsx:8-36` — the details-modal body; iterates `getEntries(props)` and skips falsy values (:16-18). With `mediaInfo === null` from the API, `<MediaInfo {...mediaInfo} />` in `FileDetailsModal.js:34` **spreads null → renders an empty `DescriptionList`, no crash** (JSX spread of null is legal). Cosmetically bad, not broken. This is the natural home for a "Full Disc" description item.
- `ROOT/frontend/src/MovieFile/FileDetailsModal.js` — details modal.
- `ROOT/frontend/src/MovieFile/Edit/FileEditModal.js`, `FileEditModalContent.js` (edition input :183-184), `FileEditModalContentConnector.js` (:34 edition, :67/:94 save) — quality/edition/releaseGroup/language/indexerFlags editor.
- `ROOT/frontend/src/MovieFile/MovieFileLanguages.tsx:12` — `movieFile?.languages ?? []`, null-safe.
- `ROOT/frontend/src/MovieFile/useMovieFile.ts`, `ROOT/frontend/src/Store/Selectors/createMovieFileSelector.ts`, `ROOT/frontend/src/Store/Actions/movieFileActions.js` (column defs :41-123, same names as the row switch above), `ROOT/frontend/src/MovieFile/mediaInfoTypes.js`.
- `ROOT/frontend/src/MovieFile/Extras/ExtraFileTable.js` / `ExtraFileTableContent.js` / `ExtraFileRow.js` / `ExtraFileDetailsPopover.tsx` / `ExtraFile.ts` — extras table; a disc's internal files must **not** leak in here.

Movie details / index / wanted:
- `ROOT/frontend/src/Movie/Details/MovieDetails.tsx` — `path` :793, `sizeOnDisk` :828-830, Files fieldset :909-913 (`MovieFileEditorTable` + `ExtraFileTable`), Organize modal :928-931, InteractiveImportModal :953-957 (passes `folder={path}`).
- `ROOT/frontend/src/Movie/Details/MovieStatusLabel.tsx`, `ROOT/frontend/src/Movie/MovieStatus.tsx:29-31` (`hasMovieFile = !!movieFile`), `ROOT/frontend/src/Movie/MovieQuality.tsx` (renders the quality `Label`; tooltip :8-33 — the badge could also be appended here), `ROOT/frontend/src/Movie/MovieLanguages.tsx`, `ROOT/frontend/src/Movie/MovieFormats.tsx`, `ROOT/frontend/src/Movie/IndexerFlags.tsx`.
- `ROOT/frontend/src/Movie/Index/Table/MovieIndexRow.tsx` (:83-84, :362 movieFile→progress bar), `ROOT/frontend/src/Movie/Index/ProgressBar/MovieIndexProgressBar.tsx`, `ROOT/frontend/src/Movie/Index/Overview/MovieIndexOverview.tsx`, `ROOT/frontend/src/Movie/Index/Posters/MovieIndexPoster.tsx`, `ROOT/frontend/src/Movie/Index/MovieIndexFooter.tsx`.
- `ROOT/frontend/src/Wanted/CutoffUnmet/CutoffUnmetRow.tsx` (:43 `if (!movieFileId)`, :107 languages, :127 MediaInfo), `ROOT/frontend/src/Wanted/Missing/MissingRow.tsx`.
- `ROOT/frontend/src/Activity/History/Details/HistoryDetails.tsx`, `HistoryDetailsModal.tsx`, `ROOT/frontend/src/Calendar/Events/CalendarEvent.tsx`, `ROOT/frontend/src/Calendar/Agenda/AgendaEvent.tsx`, `ROOT/frontend/src/Collection/Overview/CollectionMovieLabel.js`.

Rename / Organize:
- `ROOT/frontend/src/Organize/OrganizePreviewModal.tsx`, `OrganizePreviewModalContent.tsx` (:155-162 maps items keyed by `movieFileId`), `OrganizePreviewRow.tsx` (:48 `existingPath`, :54 `newPath`).
- `ROOT/frontend/src/App/State/OrganizePreviewAppState.ts:4-9`, `ROOT/frontend/src/Store/Actions/organizePreviewActions.js`.
- `ROOT/frontend/src/Movie/Index/Select/Organize/OrganizeMoviesModal.tsx` + `OrganizeMoviesModalContent.tsx` — bulk organize from the index.
- `ROOT/frontend/src/Settings/MediaManagement/Naming/NamingModal.tsx` — the only other `mediaInfo` consumer (token help text; disc has no tokens to offer).

# 4. What a disc-type MovieFile looks like in these surfaces

- **Badge placement.** Cheapest coherent design: a new `discType` field on `MovieFileResource`/`ManualImportResource`, rendered as a `Components/Label` in exactly three places — `MovieFileEditorRow.js:116` (relativePath cell, badge after the path text), `InteractiveImportRow.tsx:277` (same cell in the import table), and `MovieFile/Editor/MediaInfo.tsx` as a first `DescriptionListItem` so the details modal isn't blank. Optionally a `Full Disc` line in `MovieDetails.tsx` near :793. Strings go in `ROOT/src/NzbDrone.Core/Localization/Core/en.json` and are read via `translate('FullDiscBdmv')`.
- **Quality cell.** Reuse `Quality.BRDISK` (id 22) for BDMV/ISO-of-BD and `Quality.DVDR` (id 23) for VIDEO_TS. `MovieQuality` renders these today with no change, and `ManualImportController.cs:80` `.Single()` stays safe. Do **not** invent a new Quality id without also adding a `QualityDefinition`.
- **Null MediaInfo.** Genuinely safe everywhere: `MediaInfoResource.cs:31-33` returns null; `MovieFile/MediaInfo.tsx:52` early-returns null so `videoCodec`/`audioInfo`/`audioLanguages`/`subtitleLanguages`/`videoDynamicRangeType` cells render blank; `MovieFile/Editor/MediaInfo.tsx:16-18` skips falsy entries so the details modal renders an empty list rather than crashing. The only real gap is aesthetic (five empty columns + an empty modal). `MovieFileEditorRow.propTypes` :391 already declares `mediaInfo` optional.
- **Size / path row.** `relativePath` for a disc is the folder name (`Movie (2009)/` or `Movie (2009).iso`) — renders fine as a string. `size` must be a folder-walked total; if it stays 0 the row shows "0 B" and, in interactive import, **fails the `size > 0` auto-select guard at `InteractiveImportRow.tsx:108`**. `MovieDetails.tsx:828` `sizeOnDisk` comes from movie statistics, which must count the disc's total.
- **Rename/Organize.** Best outcome is server-side suppression so `RenameMovieController` returns zero previews for disc files → `OrganizePreviewModalContent.tsx:122` shows the "nothing to rename" branch with no UI change at all. If instead a preview row leaks through, `OrganizePreviewRow.tsx` would happily offer to rename the disc folder's contents.
- **Delete.** `MovieFileController.cs:157/:173` → `IDeleteMediaFiles.DeleteMovieFile`; for a disc this needs to become a recursive folder delete, or the DB row is removed while the folder stays.

# 5. Frontend build (one paragraph)

`ROOT/package.json:5-15` — webpack-based, no CRA/Vite: `yarn build` (→ `webpack --config ./frontend/build/webpack.config.js`, with a `prebuild` that runs `clean` = `rimraf ./_output/UI`), `yarn start`/`yarn watch` for `--watch` dev builds, `yarn lint` (eslint with `frontend/.eslintrc.js` + `frontend/.eslintignore`), `yarn lint-fix`, and `stylelint-linux`/`stylelint-windows`. Output lands in `_output/UI`, which the .NET host serves. CSS Modules are typed via committed `*.css.d.ts` files sitting beside each `.css` — **if you add a CSS class for a disc badge you must add the matching entry to the checked-in `.css.d.ts`** or TS compilation fails. Mixed `.js`/`.jsx` (legacy, PropTypes + connected components) and `.tsx` (modern, hooks + typed) coexist; `MovieFile/Editor/*` is still legacy JS while `InteractiveImport/*` is mostly TS.

# 6. Touchpoint inventory

Backend — needs code changes:
- `ROOT/src/NzbDrone.Core/MediaFiles/MovieImport/Manual/ManualImportService.cs` — disc detection at :118 and :234-239; folder-size everywhere `GetFileSize` is called (:97,:163,:288,:315,:331,:367,:397); `Name` at :363.
- `ROOT/src/NzbDrone.Core/MediaFiles/MovieImport/Manual/ManualImportItem.cs` — add `DiscType`.
- `ROOT/src/NzbDrone.Common/Disk/DiskProviderBase.cs:183` — needs a sibling `GetPathSize` (throws today on a directory).
- `ROOT/src/Radarr.Api.V3/ManualImport/ManualImportResource.cs` — expose `DiscType` (:31, map at :65).
- `ROOT/src/Radarr.Api.V3/MovieFiles/MovieFileResource.cs` — expose `DiscType` in both mappers (:44, :72).
- `ROOT/src/Radarr.Api.V3/Movies/RenameMovieController.cs` — suppress previews for disc files.
- `ROOT/src/NzbDrone.Core/Localization/Core/en.json` — new `FullDiscBdmv` / `FullDiscIso` strings.

Backend — works as-is:
- `ROOT/src/Radarr.Api.V3/ManualImport/ManualImportController.cs` (only if disc quality reuses BRDISK/DVDR — otherwise :80 `.Single()` throws).
- `ROOT/src/Radarr.Api.V3/MovieFiles/MovieFileController.cs` (metadata edits fine; delete semantics are a separate concern).
- `ROOT/src/Radarr.Api.V3/MovieFiles/MediaInfoResource.cs` (already null-returns).
- `ROOT/src/Radarr.Api.V3/FileSystem/FileSystemController.cs`, `ROOT/src/Radarr.Api.V3/Movies/RenameMovieResource.cs`, `.../Manual/ManualImportFile.cs`, `.../Manual/ManualImportCommand.cs`.

Frontend — needs code changes:
- `ROOT/frontend/src/MovieFile/MovieFile.ts` — add `discType` (and the already-missing `edition`).
- `ROOT/frontend/src/InteractiveImport/InteractiveImport.ts` — add `discType`.
- `ROOT/frontend/src/MovieFile/Editor/MovieFileEditorRow.js:116` — badge in relativePath cell.
- `ROOT/frontend/src/InteractiveImport/Interactive/InteractiveImportRow.tsx:277` — badge; and :108 auto-select guard depends on real size.
- `ROOT/frontend/src/MovieFile/Editor/MediaInfo.tsx` — "Full Disc" item so the details modal isn't empty.
- `ROOT/frontend/src/Movie/Details/MovieDetails.tsx:793/828` — optional disc indicator near path/size.

Frontend — works as-is with null mediaInfo / no changes needed:
- `ROOT/frontend/src/MovieFile/MediaInfo.tsx` (:52 guard), `MovieFileLanguages.tsx` (:12 `?? []`), `useMovieFile.ts`, `Store/Selectors/createMovieFileSelector.ts`, `FileDetailsModal.js`, `Edit/FileEditModal*.js`, `Editor/MovieFileEditorTable*.js{,x}`, `Editor/MovieFileRowCellPlaceholder.js`, `mediaInfoTypes.js`.
- `ROOT/frontend/src/Movie/MovieQuality.tsx`, `MovieLanguages.tsx`, `MovieFormats.tsx`, `IndexerFlags.tsx`, `MovieStatus.tsx`, `Details/MovieStatusLabel.tsx`.
- `ROOT/frontend/src/Movie/Index/**` (`MovieIndexRow.tsx`, `MovieIndexProgressBar.tsx`, `MovieIndexOverview.tsx`, `MovieIndexPoster.tsx`, `MovieIndexFooter.tsx`), `Wanted/CutoffUnmet/CutoffUnmetRow.tsx`, `Wanted/Missing/MissingRow.tsx`, `Activity/History/Details/HistoryDetails.tsx`, `Calendar/Events/CalendarEvent.tsx`, `Calendar/Agenda/AgendaEvent.tsx`, `Collection/Overview/CollectionMovieLabel.js`.
- `ROOT/frontend/src/Organize/**` (`OrganizePreviewModal.tsx`, `OrganizePreviewModalContent.tsx`, `OrganizePreviewRow.tsx`), `Movie/Index/Select/Organize/OrganizeMoviesModal*.tsx`, `App/State/OrganizePreviewAppState.ts`, `Store/Actions/organizePreviewActions.js` — all fine **provided** the backend returns no rename previews for discs.
- `ROOT/frontend/src/InteractiveImport/Folder/*`, `Movie/*`, `Quality/*`, `Language/*`, `ReleaseGroup/*`, `IndexerFlags/*` sub-pickers; `Store/Actions/interactiveImportActions.js`, `Store/Actions/movieFileActions.js`.

**Effort split:** roughly 80% of the ~55 UI touchpoints already tolerate null MediaInfo and need zero edits; the real work is ~7 backend files (disc detection + folder-size + one new resource field + rename suppression) and ~6 frontend files (2 type defs, 3 badge render sites, 1 details-modal fallback). The two things that actually *break* rather than merely look empty are `DiskProviderBase.GetFileSize` throwing on a directory (cascading through 8 call sites in `ManualImportService`) and `ManualImportController.cs:80`'s `.Single()` if a non-registered Quality id is introduced.
