using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport.Aggregation.Aggregators;
using NzbDrone.Core.MediaFiles.MovieImport.Aggregation.Aggregators.Augmenters.Quality;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles.MovieImport.Aggregation.Aggregators.Augmenters.Quality
{
    [TestFixture]
    public class AugmentQualityFromDiscTypeFixture : CoreTest<AugmentQualityFromDiscType>
    {
        private LocalMovie GivenLocalMovie(DiscType discType)
        {
            return new LocalMovie
            {
                DiscType = discType
            };
        }

        private static void ShouldBeBlurayDisc(AugmentQualityResult result)
        {
            result.Should().NotBeNull();
            result.Source.Should().Be(QualitySource.BLURAY);
            result.SourceConfidence.Should().Be(Confidence.MediaInfo);
            result.Resolution.Should().Be(1080);
            result.ResolutionConfidence.Should().Be(Confidence.MediaInfo);
            result.Modifier.Should().Be(Modifier.BRDISK);
            result.ModifierConfidence.Should().Be(Confidence.MediaInfo);
        }

        private static void ShouldBeDvdDisc(AugmentQualityResult result)
        {
            result.Should().NotBeNull();
            result.Source.Should().Be(QualitySource.DVD);
            result.SourceConfidence.Should().Be(Confidence.MediaInfo);
            result.Resolution.Should().Be(480);
            result.ResolutionConfidence.Should().Be(Confidence.MediaInfo);
            result.Modifier.Should().Be(Modifier.REMUX);
            result.ModifierConfidence.Should().Be(Confidence.MediaInfo);
        }

        [Test]
        public void should_return_bluray_disc_for_bluray_folder()
        {
            var result = Subject.AugmentQuality(GivenLocalMovie(DiscType.BlurayFolder), null);

            ShouldBeBlurayDisc(result);
        }

        [Test]
        public void should_return_dvd_disc_for_dvd_folder()
        {
            var result = Subject.AugmentQuality(GivenLocalMovie(DiscType.DvdFolder), null);

            ShouldBeDvdDisc(result);
        }

        [Test]
        public void should_return_dvd_disc_for_iso_parsed_as_dvd_by_name()
        {
            var localMovie = GivenLocalMovie(DiscType.Iso);

            localMovie.Size = 40.Gigabytes();
            localMovie.FileMovieInfo = new ParsedMovieInfo
            {
                Quality = new QualityModel(Core.Qualities.Quality.DVD)
                {
                    SourceDetectionSource = QualityDetectionSource.Name
                }
            };

            var result = Subject.AugmentQuality(localMovie, null);

            ShouldBeDvdDisc(result);
        }

        [Test]
        public void should_return_bluray_disc_for_large_iso_without_parse_info()
        {
            var localMovie = GivenLocalMovie(DiscType.Iso);

            localMovie.Size = 40.Gigabytes();

            var result = Subject.AugmentQuality(localMovie, null);

            ShouldBeBlurayDisc(result);
        }

        [Test]
        public void should_return_dvd_disc_for_small_iso_without_parse_info()
        {
            var localMovie = GivenLocalMovie(DiscType.Iso);

            localMovie.Size = 2.Gigabytes();

            var result = Subject.AugmentQuality(localMovie, null);

            ShouldBeDvdDisc(result);
        }

        [Test]
        public void should_return_null_when_not_a_disc()
        {
            Subject.AugmentQuality(GivenLocalMovie(DiscType.None), null).Should().BeNull();
        }
    }

    [TestFixture]
    public class AugmentQualityFromDiscTypeAggregationFixture : CoreTest<AggregateQuality>
    {
        [SetUp]
        public void Setup()
        {
            Mocker.SetConstant<IEnumerable<IAugmentQuality>>(new List<IAugmentQuality> { new AugmentQualityFromDiscType() });
        }

        [Test]
        public void should_aggregate_bluray_folder_to_brdisk()
        {
            var localMovie = new LocalMovie
            {
                DiscType = DiscType.BlurayFolder
            };

            var result = Subject.Aggregate(localMovie, null);

            result.Quality.Quality.Should().Be(Core.Qualities.Quality.BRDISK);
        }

        [Test]
        public void should_aggregate_dvd_folder_to_dvdr()
        {
            var localMovie = new LocalMovie
            {
                DiscType = DiscType.DvdFolder
            };

            var result = Subject.Aggregate(localMovie, null);

            result.Quality.Quality.Should().Be(Core.Qualities.Quality.DVDR);
        }
    }
}
