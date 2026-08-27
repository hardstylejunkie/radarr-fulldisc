using NLog;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;

namespace NzbDrone.Core.MediaFiles
{
    // Optional hook-era contract: unmonitor a movie once its disc lands, so upgrades
    // stay a deliberate human decision (Settings > Media Management).
    public class DiscImportUnmonitorService : IHandle<MovieFileImportedEvent>
    {
        private readonly IConfigService _configService;
        private readonly IMovieService _movieService;
        private readonly Logger _logger;

        public DiscImportUnmonitorService(IConfigService configService,
                                          IMovieService movieService,
                                          Logger logger)
        {
            _configService = configService;
            _movieService = movieService;
            _logger = logger;
        }

        public void Handle(MovieFileImportedEvent message)
        {
            if (!message.NewDownload || message.ImportedMovie == null || message.ImportedMovie.DiscType == DiscType.None)
            {
                return;
            }

            if (!_configService.UnmonitorImportedDiscs)
            {
                return;
            }

            var movie = message.MovieInfo.Movie;

            if (movie == null || !movie.Monitored)
            {
                return;
            }

            movie.Monitored = false;
            _movieService.UpdateMovie(movie);
            _logger.Info("Unmonitored {0} after full disc import", movie);
        }
    }
}
