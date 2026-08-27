using System;
using System.Collections.Generic;
using System.IO;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Download;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport.Aggregation.Aggregators;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.MovieImport.Aggregation.Aggregators
{
    [TestFixture]
    public class AggregateDiscSceneNameFixture : CoreTest<AggregateDiscSceneName>
    {
        private const string DiscGrabTitle = "Movie.2022.2160p.UHD.Blu-ray.HEVC.TrueHD.Atmos-GRP";
        private const string NonDiscGrabTitle = "Movie.2022.1080p.WEB-DL";

        private string _moviePath;
        private LocalMovie _localMovie;

        [SetUp]
        public void Setup()
        {
            _moviePath = @"C:\Test\Movies\Movie (2022)".AsOsAgnostic();

            var movie = Builder<Movie>.CreateNew()
                                      .With(m => m.Path = _moviePath)
                                      .Build();

            _localMovie = new LocalMovie
            {
                Movie = movie,
                Path = Path.Combine(_moviePath, "BDMV"),
                DiscType = DiscType.BlurayFolder,
                ExistingFile = true
            };

            Mocker.GetMock<IHistoryService>()
                  .Setup(s => s.GetByMovieId(movie.Id, MovieHistoryEventType.Grabbed))
                  .Returns(new List<MovieHistory>());

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FileExists(It.IsAny<string>()))
                  .Returns(false);
        }

        private void GivenGrabHistory()
        {
            var history = new List<MovieHistory>
            {
                Builder<MovieHistory>.CreateNew()
                                     .With(h => h.SourceTitle = NonDiscGrabTitle)
                                     .With(h => h.EventType = MovieHistoryEventType.Grabbed)
                                     .With(h => h.Date = DateTime.UtcNow.AddDays(-2))
                                     .Build(),
                Builder<MovieHistory>.CreateNew()
                                     .With(h => h.SourceTitle = DiscGrabTitle)
                                     .With(h => h.EventType = MovieHistoryEventType.Grabbed)
                                     .With(h => h.Date = DateTime.UtcNow.AddDays(-1))
                                     .Build()
            };

            Mocker.GetMock<IHistoryService>()
                  .Setup(s => s.GetByMovieId(_localMovie.Movie.Id, MovieHistoryEventType.Grabbed))
                  .Returns(history);
        }

        private void GivenReleaseInfoFile(string content)
        {
            var infoPath = Path.Combine(_moviePath, "release-info.txt");

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FileExists(infoPath))
                  .Returns(true);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.ReadAllText(infoPath))
                  .Returns(content);
        }

        [Test]
        public void should_backfill_scene_name_from_latest_disc_grab_in_history()
        {
            GivenGrabHistory();

            Subject.Aggregate(_localMovie, null);

            _localMovie.SceneName.Should().Be(DiscGrabTitle);
            _localMovie.ReleaseGroup.Should().Be("GRP");
        }

        [Test]
        public void should_backfill_scene_name_from_release_info_file_when_no_history()
        {
            GivenReleaseInfoFile("Movie.2022.COMPLETE.BLURAY-GRP\ngrabbed: 2026-08-27T12:00:00Z");

            Subject.Aggregate(_localMovie, null);

            _localMovie.SceneName.Should().Be("Movie.2022.COMPLETE.BLURAY-GRP");
        }

        [Test]
        public void should_not_touch_scene_name_when_download_client_item_is_present()
        {
            GivenGrabHistory();

            Subject.Aggregate(_localMovie, new DownloadClientItem());

            _localMovie.SceneName.Should().BeNull();

            Mocker.GetMock<IHistoryService>()
                  .Verify(v => v.GetByMovieId(It.IsAny<int>(), It.IsAny<MovieHistoryEventType?>()), Times.Never());
        }

        [Test]
        public void should_not_touch_scene_name_when_already_set()
        {
            GivenGrabHistory();

            _localMovie.SceneName = "Existing.Scene.Name";

            Subject.Aggregate(_localMovie, null);

            _localMovie.SceneName.Should().Be("Existing.Scene.Name");

            Mocker.GetMock<IHistoryService>()
                  .Verify(v => v.GetByMovieId(It.IsAny<int>(), It.IsAny<MovieHistoryEventType?>()), Times.Never());
        }

        [Test]
        public void should_leave_scene_name_null_when_no_sources_available()
        {
            Subject.Aggregate(_localMovie, null);

            _localMovie.SceneName.Should().BeNull();
        }
    }
}
