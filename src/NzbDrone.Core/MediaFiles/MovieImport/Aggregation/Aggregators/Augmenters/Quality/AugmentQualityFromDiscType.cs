using NzbDrone.Core.Download;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.MovieImport.Aggregation.Aggregators.Augmenters.Quality
{
    public class AugmentQualityFromDiscType : IAugmentQuality
    {
        private const long DvdIsoMaxBytes = 10L * 1024 * 1024 * 1024;

        public int Order => 6;
        public string Name => "DiscType";

        public AugmentQualityResult AugmentQuality(LocalMovie localMovie, DownloadClientItem downloadClientItem)
        {
            switch (localMovie.DiscType)
            {
                case DiscType.BlurayFolder:
                    return BlurayDisc();
                case DiscType.DvdFolder:
                    return DvdDisc();
                case DiscType.Iso:
                    return IsoQuality(localMovie);
                default:
                    return null;
            }
        }

        // Resolution must be exactly 1080/480: QualityFinder has no (BLURAY, 2160, BRDISK)
        // entry, so a UHD disc reported as 2160 would resolve to Quality.Unknown.
        private static AugmentQualityResult BlurayDisc()
        {
            return AugmentQualityResult.SourceAndResolutionOnly(QualitySource.BLURAY, Confidence.MediaInfo, 1080, Confidence.MediaInfo, Modifier.BRDISK, Confidence.MediaInfo);
        }

        private static AugmentQualityResult DvdDisc()
        {
            return AugmentQualityResult.SourceAndResolutionOnly(QualitySource.DVD, Confidence.MediaInfo, 480, Confidence.MediaInfo, Modifier.REMUX, Confidence.MediaInfo);
        }

        private static AugmentQualityResult IsoQuality(LocalMovie localMovie)
        {
            var parsed = localMovie.FileMovieInfo?.Quality ?? localMovie.FolderMovieInfo?.Quality ?? localMovie.DownloadClientMovieInfo?.Quality;

            if (parsed?.SourceDetectionSource == QualityDetectionSource.Name)
            {
                if (parsed.Quality.Source == QualitySource.DVD)
                {
                    return DvdDisc();
                }

                if (parsed.Quality.Source == QualitySource.BLURAY)
                {
                    return BlurayDisc();
                }
            }

            return localMovie.Size > DvdIsoMaxBytes ? BlurayDisc() : DvdDisc();
        }
    }
}
