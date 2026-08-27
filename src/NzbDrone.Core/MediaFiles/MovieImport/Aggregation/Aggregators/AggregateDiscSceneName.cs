using System;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Download;
using NzbDrone.Core.History;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.MovieImport.Aggregation.Aggregators
{
    // Discs adopted by library rescan have no download client item and their payload name
    // ("BDMV") carries no release information, so the custom format score would be garbage.
    // Backfill SceneName from the movie's grab history (or the hook-era release-info.txt).
    public class AggregateDiscSceneName : IAggregateLocalMovie
    {
        private readonly IHistoryService _historyService;
        private readonly IDiskProvider _diskProvider;
        private readonly Logger _logger;

        public int Order => 10;

        public AggregateDiscSceneName(IHistoryService historyService, IDiskProvider diskProvider, Logger logger)
        {
            _historyService = historyService;
            _diskProvider = diskProvider;
            _logger = logger;
        }

        public LocalMovie Aggregate(LocalMovie localMovie, DownloadClientItem downloadClientItem)
        {
            if (localMovie.DiscType == DiscType.None ||
                downloadClientItem != null ||
                !localMovie.ExistingFile ||
                localMovie.SceneName.IsNotNullOrWhiteSpace() ||
                localMovie.Movie == null)
            {
                return localMovie;
            }

            var sceneName = GetTitleFromHistory(localMovie) ?? GetTitleFromReleaseInfo(localMovie);

            if (sceneName.IsNullOrWhiteSpace())
            {
                _logger.Debug("No release name found for disc at {0} - custom format scoring will be limited until one is set on the file", localMovie.Path);
                return localMovie;
            }

            _logger.Debug("Using release name '{0}' for disc at {1}", sceneName, localMovie.Path);
            localMovie.SceneName = sceneName;

            var parsed = Parser.Parser.ParseMovieTitle(sceneName);

            if (parsed != null)
            {
                if (localMovie.ReleaseGroup.IsNullOrWhiteSpace())
                {
                    localMovie.ReleaseGroup = parsed.ReleaseGroup;
                }

                if (localMovie.Edition.IsNullOrWhiteSpace())
                {
                    localMovie.Edition = parsed.Edition;
                }
            }

            return localMovie;
        }

        private string GetTitleFromHistory(LocalMovie localMovie)
        {
            return _historyService.GetByMovieId(localMovie.Movie.Id, MovieHistoryEventType.Grabbed)
                                  .OrderByDescending(h => h.Date)
                                  .Select(h => h.SourceTitle)
                                  .FirstOrDefault(t => t.IsNotNullOrWhiteSpace() && IsDiscTitle(t));
        }

        private string GetTitleFromReleaseInfo(LocalMovie localMovie)
        {
            try
            {
                var infoPath = Path.Combine(localMovie.Path.GetParentPath(), "release-info.txt");

                if (!_diskProvider.FileExists(infoPath))
                {
                    return null;
                }

                var firstLine = _diskProvider.ReadAllText(infoPath)?
                                             .Split('\n')
                                             .Select(l => l.Trim())
                                             .FirstOrDefault(l => l.IsNotNullOrWhiteSpace());

                return firstLine;
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Unable to read release-info.txt beside {0}", localMovie.Path);
                return null;
            }
        }

        private static bool IsDiscTitle(string title)
        {
            var quality = QualityParser.ParseQualityName(title)?.Quality;

            return quality == Quality.BRDISK || quality == Quality.DVDR;
        }
    }
}
