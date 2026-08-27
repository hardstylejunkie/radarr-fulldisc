using System;
using System.IO;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.EnsureThat;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.MediaFiles
{
    public interface IMoveMovieFiles
    {
        MovieFile MoveMovieFile(MovieFile movieFile, Movie movie);
        MovieFile MoveMovieFile(MovieFile movieFile, LocalMovie localMovie);
        MovieFile CopyMovieFile(MovieFile movieFile, LocalMovie localMovie);
    }

    public class MovieFileMovingService : IMoveMovieFiles
    {
        private readonly IUpdateMovieFileService _updateMovieFileService;
        private readonly IBuildFileNames _buildFileNames;
        private readonly IDiskTransferService _diskTransferService;
        private readonly IDiskProvider _diskProvider;
        private readonly IMediaFileAttributeService _mediaFileAttributeService;
        private readonly IImportScript _scriptImportDecider;
        private readonly IRootFolderService _rootFolderService;
        private readonly IEventAggregator _eventAggregator;
        private readonly IConfigService _configService;
        private readonly Logger _logger;

        public MovieFileMovingService(IUpdateMovieFileService updateMovieFileService,
                                IBuildFileNames buildFileNames,
                                IDiskTransferService diskTransferService,
                                IDiskProvider diskProvider,
                                IMediaFileAttributeService mediaFileAttributeService,
                                IImportScript scriptImportDecider,
                                IRootFolderService rootFolderService,
                                IEventAggregator eventAggregator,
                                IConfigService configService,
                                Logger logger)
        {
            _updateMovieFileService = updateMovieFileService;
            _buildFileNames = buildFileNames;
            _diskTransferService = diskTransferService;
            _diskProvider = diskProvider;
            _mediaFileAttributeService = mediaFileAttributeService;
            _scriptImportDecider = scriptImportDecider;
            _rootFolderService = rootFolderService;
            _eventAggregator = eventAggregator;
            _configService = configService;
            _logger = logger;
        }

        public MovieFile MoveMovieFile(MovieFile movieFile, Movie movie)
        {
            if (movieFile.IsDiscFolder)
            {
                // Disc internals reference each other by name; a disc structure is never renamed
                _logger.Debug("Skipping rename of disc structure: {0}", movieFile);
                return movieFile;
            }

            var newFileName = _buildFileNames.BuildFileName(movie, movieFile);
            var filePath = _buildFileNames.BuildFilePath(movie, newFileName, Path.GetExtension(movieFile.RelativePath));

            EnsureMovieFolder(movieFile, movie, filePath);

            _logger.Debug("Renaming movie file: {0} to {1}", movieFile, filePath);

            return TransferFile(movieFile, movie, filePath, TransferMode.Move);
        }

        public MovieFile MoveMovieFile(MovieFile movieFile, LocalMovie localMovie)
        {
            if (localMovie.IsDiscFolder)
            {
                return TransferDisc(movieFile, localMovie, TransferMode.Move);
            }

            var newFileName = _buildFileNames.BuildFileName(localMovie.Movie, movieFile, null, localMovie.CustomFormats);
            var filePath = _buildFileNames.BuildFilePath(localMovie.Movie, newFileName, Path.GetExtension(localMovie.Path));

            EnsureMovieFolder(movieFile, localMovie, filePath);

            _logger.Debug("Moving movie file: {0} to {1}", movieFile.Path, filePath);

            return TransferFile(movieFile, localMovie.Movie, filePath, TransferMode.Move, localMovie);
        }

        public MovieFile CopyMovieFile(MovieFile movieFile, LocalMovie localMovie)
        {
            if (localMovie.IsDiscFolder)
            {
                // Never hardlink disc contents - thousands of inodes shared with the seeding
                // source break when the torrent is removed. Copy mode reflinks on btrfs.
                return TransferDisc(movieFile, localMovie, TransferMode.Copy);
            }

            var newFileName = _buildFileNames.BuildFileName(localMovie.Movie, movieFile, null, localMovie.CustomFormats);
            var filePath = _buildFileNames.BuildFilePath(localMovie.Movie, newFileName, Path.GetExtension(localMovie.Path));

            EnsureMovieFolder(movieFile, localMovie, filePath);

            if (_configService.CopyUsingHardlinks)
            {
                _logger.Debug("Attempting to hardlink movie file: {0} to {1}", movieFile.Path, filePath);
                return TransferFile(movieFile, localMovie.Movie, filePath, TransferMode.HardLinkOrCopy, localMovie);
            }

            _logger.Debug("Copying movie file: {0} to {1}", movieFile.Path, filePath);
            return TransferFile(movieFile, localMovie.Movie, filePath, TransferMode.Copy, localMovie);
        }

        private MovieFile TransferDisc(MovieFile movieFile, LocalMovie localMovie, TransferMode mode)
        {
            Ensure.That(movieFile, () => movieFile).IsNotNull();
            Ensure.That(localMovie.Movie, () => localMovie.Movie).IsNotNull();

            var movie = localMovie.Movie;
            var sourcePath = movieFile.Path ?? Path.Combine(movie.Path, movieFile.RelativePath);
            var payloadName = new DirectoryInfo(sourcePath).Name;
            var destinationPath = Path.Combine(movie.Path, payloadName);

            if (!_diskProvider.FolderExists(sourcePath))
            {
                throw new DirectoryNotFoundException($"Disc structure path does not exist: {sourcePath}");
            }

            EnsureMovieFolder(movieFile, movie, destinationPath);

            movieFile.RelativePath = movie.Path.GetRelativePath(destinationPath);
            localMovie.FileNameBeforeRename = movieFile.RelativePath;

            if (sourcePath.PathEquals(destinationPath))
            {
                // Manual import of a disc already sitting in the movie folder: track it in place
                _logger.Debug("Disc structure is already in place: {0}", destinationPath);
                return movieFile;
            }

            if (_diskProvider.FolderExists(destinationPath))
            {
                throw new DestinationAlreadyExistsException($"{destinationPath} already exists - refusing to merge disc structures");
            }

            // Stage into a scan-invisible dot-folder and rename into place, so a crash
            // mid-transfer can never leave a partial disc where a scan would adopt it
            var stagingPath = Path.Combine(movie.Path, "." + payloadName + ".importing~");

            if (_diskProvider.FolderExists(stagingPath))
            {
                _logger.Debug("Removing stale disc import staging folder: {0}", stagingPath);
                _diskProvider.DeleteFolder(stagingPath, true);
            }

            var sourceSize = _diskProvider.GetFolderSize(sourcePath);

            _logger.Debug("Transferring ({0}) disc structure {1} to {2}", mode, sourcePath, destinationPath);
            _diskTransferService.TransferFolder(sourcePath, stagingPath, mode);

            if (mode == TransferMode.Copy)
            {
                var stagedSize = _diskProvider.GetFolderSize(stagingPath);

                if (stagedSize != sourceSize)
                {
                    _diskProvider.DeleteFolder(stagingPath, true);
                    throw new IOException($"Disc copy verification failed for {sourcePath}: staged {stagedSize} bytes, expected {sourceSize}");
                }
            }

            _diskProvider.MoveFolder(stagingPath, destinationPath);

            TransferDiscCompanions(sourcePath, movie.Path, mode);

            try
            {
                _mediaFileAttributeService.SetFolderLastWriteTime(movie.Path, movieFile.DateAdded);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Unable to set last write time");
            }

            _mediaFileAttributeService.SetFolderPermissions(destinationPath);

            return movieFile;
        }

        private void TransferDiscCompanions(string payloadSourcePath, string movieFolder, TransferMode mode)
        {
            var sourceParent = payloadSourcePath.GetParentPath();

            if (sourceParent.IsNullOrWhiteSpace() || sourceParent.PathEquals(movieFolder))
            {
                return;
            }

            foreach (var dir in _diskProvider.GetDirectories(sourceParent))
            {
                var name = new DirectoryInfo(dir).Name;

                if (!DiscPathService.IsCompanionName(name))
                {
                    continue;
                }

                var destination = Path.Combine(movieFolder, name);

                if (_diskProvider.FolderExists(destination))
                {
                    continue;
                }

                try
                {
                    _diskTransferService.TransferFolder(dir, destination, mode);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Unable to transfer disc companion folder {0}", dir);
                }
            }
        }

        private MovieFile TransferFile(MovieFile movieFile, Movie movie, string destinationFilePath, TransferMode mode, LocalMovie localMovie = null)
        {
            Ensure.That(movieFile, () => movieFile).IsNotNull();
            Ensure.That(movie, () => movie).IsNotNull();
            Ensure.That(destinationFilePath, () => destinationFilePath).IsValidPath(PathValidationType.CurrentOs);

            var movieFilePath = movieFile.Path ?? Path.Combine(movie.Path, movieFile.RelativePath);

            if (!_diskProvider.FileExists(movieFilePath))
            {
                throw new FileNotFoundException("Movie file path does not exist", movieFilePath);
            }

            if (movieFilePath == destinationFilePath)
            {
                throw new SameFilenameException("File not moved, source and destination are the same", movieFilePath);
            }

            movieFile.RelativePath = movie.Path.GetRelativePath(destinationFilePath);

            if (localMovie is not null)
            {
                localMovie.FileNameBeforeRename = movieFile.RelativePath;
            }

            if (localMovie is not null && _scriptImportDecider.TryImport(movieFilePath, destinationFilePath, localMovie, movieFile, mode) is var scriptImportDecision && scriptImportDecision != ScriptImportDecision.DeferMove)
            {
                if (scriptImportDecision == ScriptImportDecision.RenameRequested)
                {
                    try
                    {
                        MoveMovieFile(movieFile, movie);
                    }
                    catch (SameFilenameException)
                    {
                        _logger.Debug("No rename was required. File already exists at destination.");
                    }
                }
            }
            else
            {
                _diskTransferService.TransferFile(movieFilePath, destinationFilePath, mode);
            }

            _updateMovieFileService.ChangeFileDateForFile(movieFile, movie);

            try
            {
                _mediaFileAttributeService.SetFolderLastWriteTime(movie.Path, movieFile.DateAdded);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Unable to set last write time");
            }

            _mediaFileAttributeService.SetFilePermissions(destinationFilePath);

            return movieFile;
        }

        private void EnsureMovieFolder(MovieFile movieFile, LocalMovie localMovie, string filePath)
        {
            EnsureMovieFolder(movieFile, localMovie.Movie, filePath);
        }

        private void EnsureMovieFolder(MovieFile movieFile, Movie movie, string filePath)
        {
            var movieFileFolder = Path.GetDirectoryName(filePath);
            var movieFolder = movie.Path;
            var rootFolder = _rootFolderService.GetBestRootFolderPath(movieFolder);

            if (rootFolder.IsNullOrWhiteSpace())
            {
                throw new RootFolderNotFoundException($"Root folder was not found, '{movieFolder}' is not a subdirectory of a defined root folder.");
            }

            if (!_diskProvider.FolderExists(rootFolder))
            {
                throw new RootFolderNotFoundException($"Root folder '{rootFolder}' was not found.");
            }

            var changed = false;
            var newEvent = new MovieFolderCreatedEvent(movie, movieFile);

            if (!_diskProvider.FolderExists(movieFolder))
            {
                CreateFolder(movieFolder);
                newEvent.MovieFolder = movieFolder;
                changed = true;
            }

            if (movieFolder != movieFileFolder && !_diskProvider.FolderExists(movieFileFolder))
            {
                CreateFolder(movieFileFolder);
                newEvent.MovieFileFolder = movieFileFolder;
                changed = true;
            }

            if (changed)
            {
                _eventAggregator.PublishEvent(newEvent);
            }
        }

        private void CreateFolder(string directoryName)
        {
            Ensure.That(directoryName, () => directoryName).IsNotNullOrWhiteSpace();

            var parentFolder = new OsPath(directoryName).Directory.FullPath;
            if (!_diskProvider.FolderExists(parentFolder))
            {
                CreateFolder(parentFolder);
            }

            try
            {
                _diskProvider.CreateFolder(directoryName);
            }
            catch (IOException ex)
            {
                _logger.Error(ex, "Unable to create directory: {0}", directoryName);
            }

            _mediaFileAttributeService.SetFolderPermissions(directoryName);
        }
    }
}
