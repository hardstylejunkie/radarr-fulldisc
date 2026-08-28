using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class DiscPathServiceFixture : CoreTest<DiscPathService>
    {
        private readonly string _moviePath = @"C:\Test\Movies\Movie (2022)".AsOsAgnostic();

        private void GivenFolder(string path, params string[] files)
        {
            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FolderExists(path))
                  .Returns(true);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetFiles(path, false))
                  .Returns(files);
        }

        private void GivenFile(string path)
        {
            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FileExists(path))
                  .Returns(true);
        }

        [Test]
        public void get_disc_type_should_detect_bdmv_folder_with_marker()
        {
            var payload = Path.Combine(_moviePath, "BDMV");

            GivenFolder(payload, Path.Combine(payload, "index.bdmv"), Path.Combine(payload, "MovieObject.bdmv"));

            Subject.GetDiscType(payload).Should().Be(DiscType.BlurayFolder);
        }

        [Test]
        public void get_disc_type_should_reject_bdmv_folder_without_marker()
        {
            var payload = Path.Combine(_moviePath, "BDMV");

            GivenFolder(payload, Path.Combine(payload, "somefile.txt"));

            Subject.GetDiscType(payload).Should().Be(DiscType.None);
        }

        [Test]
        public void get_disc_type_should_detect_video_ts_folder_with_marker()
        {
            var payload = Path.Combine(_moviePath, "VIDEO_TS");

            GivenFolder(payload, Path.Combine(payload, "VIDEO_TS.IFO"), Path.Combine(payload, "VTS_01_1.VOB"));

            Subject.GetDiscType(payload).Should().Be(DiscType.DvdFolder);
        }

        [Test]
        public void get_disc_type_should_detect_marker_case_insensitively()
        {
            var payload = Path.Combine(_moviePath, "bdmv");

            GivenFolder(payload, Path.Combine(payload, "INDEX.BDMV"));

            Subject.GetDiscType(payload).Should().Be(DiscType.BlurayFolder);
        }

        [Test]
        public void get_disc_type_should_detect_iso_file()
        {
            var path = Path.Combine(_moviePath, "Movie.2022.iso");

            GivenFile(path);

            Subject.GetDiscType(path).Should().Be(DiscType.Iso);
        }

        [Test]
        public void get_disc_type_should_return_none_for_regular_video_file()
        {
            var path = Path.Combine(_moviePath, "Movie.2022.mkv");

            GivenFile(path);

            Subject.GetDiscType(path).Should().Be(DiscType.None);
        }

        [Test]
        public void get_disc_type_should_return_none_for_regular_folder()
        {
            GivenFolder(_moviePath);

            Subject.GetDiscType(_moviePath).Should().Be(DiscType.None);
        }

        [Test]
        public void find_disc_payloads_should_find_flat_bdmv()
        {
            var files = new List<string>
            {
                Path.Combine(_moviePath, "BDMV", "index.bdmv"),
                Path.Combine(_moviePath, "BDMV", "STREAM", "00000.m2ts"),
                Path.Combine(_moviePath, "CERTIFICATE", "id.bdmv"),
                Path.Combine(_moviePath, "release-info.txt")
            };

            Subject.FindDiscPayloads(_moviePath, files).Should().BeEquivalentTo(new List<string> { Path.Combine(_moviePath, "BDMV") });
        }

        [Test]
        public void find_disc_payloads_should_find_nested_bdmv()
        {
            var files = new List<string>
            {
                Path.Combine(_moviePath, "Movie.2022.COMPLETE.BLURAY-GRP", "BDMV", "index.bdmv"),
                Path.Combine(_moviePath, "Movie.2022.COMPLETE.BLURAY-GRP", "BDMV", "STREAM", "00000.m2ts")
            };

            Subject.FindDiscPayloads(_moviePath, files).Should().BeEquivalentTo(new List<string> { Path.Combine(_moviePath, "Movie.2022.COMPLETE.BLURAY-GRP", "BDMV") });
        }

        [Test]
        public void find_disc_payloads_should_preserve_on_disk_casing()
        {
            var files = new List<string>
            {
                Path.Combine(_moviePath, "bdmv", "index.bdmv"),
                Path.Combine(_moviePath, "bdmv", "STREAM", "00000.m2ts")
            };

            Subject.FindDiscPayloads(_moviePath, files).Should().BeEquivalentTo(new List<string> { Path.Combine(_moviePath, "bdmv") });
        }

        [Test]
        public void find_disc_payloads_should_require_marker_file()
        {
            var files = new List<string>
            {
                Path.Combine(_moviePath, "BDMV", "STREAM", "00000.m2ts")
            };

            Subject.FindDiscPayloads(_moviePath, files).Should().BeEmpty();
        }

        [Test]
        public void find_disc_payloads_should_skip_dot_prefixed_folders()
        {
            var files = new List<string>
            {
                Path.Combine(_moviePath, ".BDMV.importing~", "index.bdmv"),
                Path.Combine(_moviePath, ".tmp", "BDMV", "index.bdmv")
            };

            Subject.FindDiscPayloads(_moviePath, files).Should().BeEmpty();
        }

        [Test]
        public void find_disc_payloads_should_find_video_ts()
        {
            var files = new List<string>
            {
                Path.Combine(_moviePath, "VIDEO_TS", "VIDEO_TS.IFO"),
                Path.Combine(_moviePath, "VIDEO_TS", "VTS_01_1.VOB")
            };

            Subject.FindDiscPayloads(_moviePath, files).Should().BeEquivalentTo(new List<string> { Path.Combine(_moviePath, "VIDEO_TS") });
        }

        [Test]
        public void is_under_disc_payload_should_not_suppress_the_payload_root()
        {
            DiscPathService.IsUnderDiscPayload(_moviePath, Path.Combine(_moviePath, "BDMV")).Should().BeFalse();
            DiscPathService.IsUnderDiscPayload(_moviePath, Path.Combine(_moviePath, "Release", "BDMV")).Should().BeFalse();
        }

        [Test]
        public void is_under_disc_payload_should_suppress_children_and_companions()
        {
            DiscPathService.IsUnderDiscPayload(_moviePath, Path.Combine(_moviePath, "BDMV", "STREAM", "00000.m2ts")).Should().BeTrue();
            DiscPathService.IsUnderDiscPayload(_moviePath, Path.Combine(_moviePath, "BDMV", "index.bdmv")).Should().BeTrue();
            DiscPathService.IsUnderDiscPayload(_moviePath, Path.Combine(_moviePath, "CERTIFICATE", "id.bdmv")).Should().BeTrue();
            DiscPathService.IsUnderDiscPayload(_moviePath, Path.Combine(_moviePath, "Release", "BDMV", "index.bdmv")).Should().BeTrue();
        }

        [Test]
        public void is_under_disc_payload_should_not_suppress_regular_files()
        {
            DiscPathService.IsUnderDiscPayload(_moviePath, Path.Combine(_moviePath, "Movie.2022.mkv")).Should().BeFalse();
            DiscPathService.IsUnderDiscPayload(_moviePath, Path.Combine(_moviePath, "release-info.txt")).Should().BeFalse();
        }

        [Test]
        public void has_disc_payload_name_should_match_payload_names_only()
        {
            DiscPathService.HasDiscPayloadName(Path.Combine(_moviePath, "BDMV")).Should().BeTrue();
            DiscPathService.HasDiscPayloadName(Path.Combine(_moviePath, "video_ts")).Should().BeTrue();
            DiscPathService.HasDiscPayloadName(Path.Combine(_moviePath, "Movie.2022.mkv")).Should().BeFalse();
            DiscPathService.HasDiscPayloadName(_moviePath).Should().BeFalse();
        }

        [Test]
        public void try_get_payload_path_should_resolve_folder_that_is_payload()
        {
            var payload = Path.Combine(_moviePath, "BDMV");

            GivenFolder(payload, Path.Combine(payload, "index.bdmv"));

            Subject.TryGetPayloadPath(payload, out var resolved, out var discType).Should().BeTrue();
            resolved.Should().Be(payload);
            discType.Should().Be(DiscType.BlurayFolder);
        }

        [Test]
        public void try_get_payload_path_should_resolve_direct_child_payload()
        {
            var payload = Path.Combine(_moviePath, "BDMV");

            GivenFolder(_moviePath);
            GivenFolder(payload, Path.Combine(payload, "index.bdmv"));

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetDirectories(_moviePath))
                  .Returns(new[] { Path.Combine(_moviePath, "CERTIFICATE"), payload });

            Subject.TryGetPayloadPath(_moviePath, out var resolved, out var discType).Should().BeTrue();
            resolved.Should().Be(payload);
            discType.Should().Be(DiscType.BlurayFolder);
        }

        [Test]
        public void contains_disc_payload_should_find_nested_payload()
        {
            var releaseFolder = Path.Combine(_moviePath, "Movie.2022.COMPLETE.BLURAY-GRP");
            var payload = Path.Combine(releaseFolder, "BDMV");

            GivenFolder(_moviePath);
            GivenFolder(releaseFolder);
            GivenFolder(payload, Path.Combine(payload, "index.bdmv"));

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetDirectories(_moviePath))
                  .Returns(new[] { releaseFolder });

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetDirectories(releaseFolder))
                  .Returns(new[] { payload });

            Subject.ContainsDiscPayload(_moviePath).Should().BeTrue();
        }

        [Test]
        public void get_main_video_file_should_return_largest_m2ts()
        {
            var payload = Path.Combine(_moviePath, "BDMV");
            var small = Path.Combine(payload, "STREAM", "00001.m2ts");
            var big = Path.Combine(payload, "STREAM", "00800.m2ts");
            var other = Path.Combine(payload, "index.bdmv");

            Mocker.GetMock<IDiskProvider>().Setup(s => s.FolderExists(payload)).Returns(true);
            Mocker.GetMock<IDiskProvider>().Setup(s => s.GetFiles(payload, true)).Returns(new[] { other, small, big });
            Mocker.GetMock<IDiskProvider>().Setup(s => s.GetFileSize(small)).Returns(100);
            Mocker.GetMock<IDiskProvider>().Setup(s => s.GetFileSize(big)).Returns(5000);

            Subject.GetMainVideoFile(payload, DiscType.BlurayFolder).Should().Be(big);
        }

        [Test]
        public void get_main_video_file_should_return_largest_vob_for_dvd()
        {
            var payload = Path.Combine(_moviePath, "VIDEO_TS");
            var menu = Path.Combine(payload, "VIDEO_TS.VOB");
            var feature = Path.Combine(payload, "VTS_01_1.VOB");

            Mocker.GetMock<IDiskProvider>().Setup(s => s.FolderExists(payload)).Returns(true);
            Mocker.GetMock<IDiskProvider>().Setup(s => s.GetFiles(payload, true)).Returns(new[] { menu, feature });
            Mocker.GetMock<IDiskProvider>().Setup(s => s.GetFileSize(menu)).Returns(50);
            Mocker.GetMock<IDiskProvider>().Setup(s => s.GetFileSize(feature)).Returns(9000);

            Subject.GetMainVideoFile(payload, DiscType.DvdFolder).Should().Be(feature);
        }

        [Test]
        public void get_main_video_file_should_return_null_for_iso()
        {
            Subject.GetMainVideoFile(Path.Combine(_moviePath, "Movie.2022.iso"), DiscType.Iso).Should().BeNull();
        }

        [Test]
        public void contains_disc_payload_should_be_false_without_discs()
        {
            GivenFolder(_moviePath);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.GetDirectories(_moviePath))
                  .Returns(System.Array.Empty<string>());

            Subject.ContainsDiscPayload(_moviePath).Should().BeFalse();
        }
    }
}
