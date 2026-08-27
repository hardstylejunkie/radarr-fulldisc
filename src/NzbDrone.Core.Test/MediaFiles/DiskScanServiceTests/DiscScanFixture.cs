using System.Collections.Generic;
using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.DiskScanServiceTests
{
    [TestFixture]
    public class DiscScanFixture : CoreTest<DiskScanService>
    {
        private Movie _movie;
        private string _rootFolder;

        [SetUp]
        public void Setup()
        {
            _rootFolder = @"C:\Test\Movies".AsOsAgnostic();
            var movieFolder = @"C:\Test\Movies\Movie (2022)".AsOsAgnostic();

            _movie = Builder<Movie>.CreateNew()
                                   .With(s => s.Path = movieFolder)
                                   .Build();

            // Real DiscPathService backed by the shared IDiskProvider mock so payload
            // discovery/suppression behaves exactly as in production.
            Mocker.SetConstant<IDiscPathService>(new DiscPathService(Mocker.GetMock<IDiskProvider>().Object));

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FolderExists(It.IsAny<string>()))
                  .Returns(false);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetParentFolder(It.IsAny<string>()))
                  .Returns((string path) => Directory.GetParent(path).FullName);

            Mocker.GetMock<IRootFolderService>()
                  .Setup(s => s.GetBestRootFolderPath(It.IsAny<string>(), null))
                  .Returns(_rootFolder);

            Mocker.GetMock<IMediaFileService>()
                  .Setup(s => s.GetFilesByMovie(It.IsAny<int>()))
                  .Returns(new List<MovieFile>());
        }

        private void GivenMovieFolder()
        {
            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FolderExists(_rootFolder))
                  .Returns(true);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetDirectories(_rootFolder))
                  .Returns(new[] { _movie.Path });

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FolderEmpty(_rootFolder))
                  .Returns(false);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FolderExists(_movie.Path))
                  .Returns(true);
        }

        private void GivenFiles(IEnumerable<string> files)
        {
            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetFiles(It.IsAny<string>(), true))
                  .Returns(files.ToArray());
        }

        private List<string> GivenFlatBdmvFiles()
        {
            var files = new List<string>
            {
                Path.Combine(_movie.Path, "BDMV", "index.bdmv"),
                Path.Combine(_movie.Path, "BDMV", "STREAM", "00000.m2ts"),
                Path.Combine(_movie.Path, "BDMV", "STREAM", "00001.m2ts"),
                Path.Combine(_movie.Path, "CERTIFICATE", "id.bdmv"),
                Path.Combine(_movie.Path, "release-info.txt")
            };

            GivenFiles(files);

            return files;
        }

        private MovieFile GivenExistingDiscRow(long size)
        {
            var discFile = Builder<MovieFile>.CreateNew()
                                             .With(f => f.RelativePath = "BDMV")
                                             .With(f => f.DiscType = DiscType.BlurayFolder)
                                             .With(f => f.Size = size)
                                             .Build();

            Mocker.GetMock<IMediaFileService>()
                  .Setup(s => s.GetFilesByMovie(It.IsAny<int>()))
                  .Returns(new List<MovieFile> { discFile });

            return discFile;
        }

        [Test]
        public void should_emit_payload_root_as_only_candidate_and_suppress_children()
        {
            GivenMovieFolder();
            GivenFlatBdmvFiles();

            var payloadPath = Path.Combine(_movie.Path, "BDMV");

            Subject.Scan(_movie);

            Mocker.GetMock<IMakeImportDecision>()
                  .Verify(v => v.GetImportDecisions(It.Is<List<string>>(l => l.Count == 1 && l[0] == payloadPath), _movie, false), Times.Once());
        }

        [Test]
        public void should_keep_existing_disc_row_and_refresh_size_with_folder_size()
        {
            GivenMovieFolder();
            GivenFlatBdmvFiles();

            var payloadPath = Path.Combine(_movie.Path, "BDMV");
            var discFile = GivenExistingDiscRow(40.Gigabytes());

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetFolderSize(payloadPath))
                  .Returns(discFile.Size);

            Subject.Scan(_movie);

            Mocker.GetMock<IMediaFileTableCleanupService>()
                  .Verify(v => v.Clean(_movie, It.Is<List<string>>(l => l.Contains(payloadPath))), Times.Once());

            Mocker.GetMock<IMakeImportDecision>()
                  .Verify(v => v.GetImportDecisions(It.Is<List<string>>(l => l.Count == 0), _movie, false), Times.Once());

            Mocker.GetMock<IDiskProvider>()
                  .Verify(v => v.GetFolderSize(payloadPath), Times.Once());

            Mocker.GetMock<IDiskProvider>()
                  .Verify(v => v.GetFileSize(It.IsAny<string>()), Times.Never());

            Mocker.GetMock<IEventAggregator>()
                  .Verify(v => v.PublishEvent(It.IsAny<MovieScannedEvent>()), Times.Once());
        }

        [Test]
        public void should_pass_empty_list_to_cleanup_when_disc_payload_no_longer_on_disk()
        {
            GivenMovieFolder();
            GivenFiles(new List<string>());

            GivenExistingDiscRow(40.Gigabytes());

            Subject.Scan(_movie);

            Mocker.GetMock<IMediaFileTableCleanupService>()
                  .Verify(v => v.Clean(_movie, It.Is<List<string>>(l => l.Count == 0)), Times.Once());
        }

        [Test]
        public void should_complete_scan_when_size_refresh_throws_for_one_file()
        {
            GivenMovieFolder();

            var goodPath = Path.Combine(_movie.Path, "Movie (2022) Bluray-1080p.mkv");
            var missingPath = Path.Combine(_movie.Path, "Movie (2022) Missing.mkv");

            GivenFiles(new List<string> { missingPath, goodPath });

            var missingFile = Builder<MovieFile>.CreateNew()
                                                .With(f => f.Id = 1)
                                                .With(f => f.RelativePath = "Movie (2022) Missing.mkv")
                                                .With(f => f.DiscType = DiscType.None)
                                                .With(f => f.Size = 1.Gigabytes())
                                                .Build();

            var goodFile = Builder<MovieFile>.CreateNew()
                                             .With(f => f.Id = 2)
                                             .With(f => f.RelativePath = "Movie (2022) Bluray-1080p.mkv")
                                             .With(f => f.DiscType = DiscType.None)
                                             .With(f => f.Size = 1.Gigabytes())
                                             .Build();

            Mocker.GetMock<IMediaFileService>()
                  .Setup(s => s.GetFilesByMovie(It.IsAny<int>()))
                  .Returns(new List<MovieFile> { missingFile, goodFile });

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetFileSize(missingPath))
                  .Throws(new FileNotFoundException());

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetFileSize(goodPath))
                  .Returns(2.Gigabytes());

            Subject.Scan(_movie);

            ExceptionVerification.ExpectedWarns(1);

            Mocker.GetMock<IDiskProvider>()
                  .Verify(v => v.GetFileSize(goodPath), Times.Once());

            Mocker.GetMock<IMediaFileService>()
                  .Verify(v => v.Update(It.Is<List<MovieFile>>(l => l.Count == 1 && l[0].Id == goodFile.Id)), Times.Once());

            Mocker.GetMock<IEventAggregator>()
                  .Verify(v => v.PublishEvent(It.IsAny<MovieScannedEvent>()), Times.Once());
        }
    }
}
