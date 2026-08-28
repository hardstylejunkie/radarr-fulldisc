using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NzbDrone.Common;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;

namespace NzbDrone.Core.MediaFiles
{
    public interface IDiscPathService
    {
        DiscType GetDiscType(string path);
        List<string> FindDiscPayloads(string basePath, IEnumerable<string> filesOnDisk);
        bool ContainsDiscPayload(string folderPath);
        bool TryGetPayloadPath(string folderPath, out string payloadPath, out DiscType discType);
        List<string> GetDiscSetPaths(string moviePath, string payloadPath);
        string GetMainVideoFile(string payloadPath, DiscType discType);
    }

    public class DiscPathService : IDiscPathService
    {
        private const string BlurayPayloadName = "BDMV";
        private const string DvdPayloadName = "VIDEO_TS";
        private const string BlurayMarkerFile = "index.bdmv";
        private const string DvdMarkerFile = "VIDEO_TS.IFO";

        private static readonly string[] PayloadNames = { BlurayPayloadName, DvdPayloadName };

        // Companion structures live beside the payload and belong to the disc, never to extras
        private static readonly string[] CompanionNames = { "CERTIFICATE", "AUDIO_TS" };
        private static readonly string[] StructureNames = PayloadNames.Concat(CompanionNames).ToArray();

        private static readonly HashSet<string> IsoExtensions = new(new[] { ".iso", ".img" }, StringComparer.OrdinalIgnoreCase);
        private static readonly char[] Separators = { '\\', '/' };

        private readonly IDiskProvider _diskProvider;

        public DiscPathService(IDiskProvider diskProvider)
        {
            _diskProvider = diskProvider;
        }

        public static bool HasDiscPayloadName(string path)
        {
            var name = GetLeafName(path);

            return PayloadNames.Any(p => p.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsCompanionName(string name)
        {
            return CompanionNames.Any(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        // True for strict children of a disc structure only: the payload root itself must survive
        // every filter so it can be tracked as the movie's file.
        public static bool IsUnderDiscPayload(string basePath, string path)
        {
            var segments = basePath.GetRelativePath(path).Split(Separators, StringSplitOptions.RemoveEmptyEntries);

            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (StructureNames.Any(n => n.Equals(segments[i], StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        public DiscType GetDiscType(string path)
        {
            if (_diskProvider.FileExists(path))
            {
                return IsoExtensions.Contains(Path.GetExtension(path)) ? DiscType.Iso : DiscType.None;
            }

            if (!_diskProvider.FolderExists(path))
            {
                return DiscType.None;
            }

            var name = GetLeafName(path);

            if (BlurayPayloadName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return HasMarkerFile(path, BlurayMarkerFile) ? DiscType.BlurayFolder : DiscType.None;
            }

            if (DvdPayloadName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return HasMarkerFile(path, DvdMarkerFile) ? DiscType.DvdFolder : DiscType.None;
            }

            return DiscType.None;
        }

        public List<string> FindDiscPayloads(string basePath, IEnumerable<string> filesOnDisk)
        {
            var files = filesOnDisk.ToList();
            var payloads = new List<string>();
            var seen = new HashSet<string>(PathEqualityComparer.Instance);

            foreach (var file in files)
            {
                var segments = basePath.GetRelativePath(file).Split(Separators, StringSplitOptions.RemoveEmptyEntries);
                var payloadIndex = -1;

                for (var i = 0; i < segments.Length - 1; i++)
                {
                    // Dot-prefixed dirs are invisible to scanning (in-progress import temp lives there)
                    if (segments[i].StartsWith("."))
                    {
                        break;
                    }

                    if (PayloadNames.Any(p => p.Equals(segments[i], StringComparison.OrdinalIgnoreCase)))
                    {
                        payloadIndex = i;
                        break;
                    }
                }

                if (payloadIndex < 0)
                {
                    continue;
                }

                // Built from the enumerated path so casing is byte-identical to what
                // MediaFileTableCleanupService will compare against on the next scan.
                var root = basePath;

                for (var i = 0; i <= payloadIndex; i++)
                {
                    root = Path.Combine(root, segments[i]);
                }

                if (!seen.Add(root))
                {
                    continue;
                }

                var marker = BlurayPayloadName.Equals(segments[payloadIndex], StringComparison.OrdinalIgnoreCase)
                    ? BlurayMarkerFile
                    : DvdMarkerFile;

                var markerPath = Path.Combine(root, marker);

                if (files.Any(f => string.Equals(f, markerPath, StringComparison.OrdinalIgnoreCase)))
                {
                    payloads.Add(root);
                }
            }

            return payloads.OrderBy(p => p).ToList();
        }

        public bool ContainsDiscPayload(string folderPath)
        {
            if (!_diskProvider.FolderExists(folderPath))
            {
                return false;
            }

            if (TryGetPayloadPath(folderPath, out _, out _))
            {
                return true;
            }

            return _diskProvider.GetDirectories(folderPath)
                                .Any(d => !GetLeafName(d).StartsWith(".") && TryGetPayloadPath(d, out _, out _));
        }

        public bool TryGetPayloadPath(string folderPath, out string payloadPath, out DiscType discType)
        {
            discType = GetDiscType(folderPath);

            if (discType != DiscType.None)
            {
                payloadPath = folderPath;
                return true;
            }

            if (_diskProvider.FolderExists(folderPath))
            {
                foreach (var dir in _diskProvider.GetDirectories(folderPath))
                {
                    if (!HasDiscPayloadName(dir))
                    {
                        continue;
                    }

                    var type = GetDiscType(dir);

                    if (type != DiscType.None)
                    {
                        payloadPath = dir;
                        discType = type;
                        return true;
                    }
                }
            }

            payloadPath = null;
            return false;
        }

        // The removable unit of a disc: for a flat payload that is the payload plus its
        // sibling companions (never posters/nfo/extras); for a nested payload it is the
        // containing release folder; ISO deletes are just the file and don't come here.
        public List<string> GetDiscSetPaths(string moviePath, string payloadPath)
        {
            var parent = payloadPath.GetParentPath();

            if (parent.IsNotNullOrWhiteSpace() && !parent.PathEquals(moviePath))
            {
                return new List<string> { parent };
            }

            var set = new List<string> { payloadPath };

            foreach (var dir in _diskProvider.GetDirectories(moviePath))
            {
                if (IsCompanionName(GetLeafName(dir)))
                {
                    set.Add(dir);
                }
            }

            var releaseInfo = Path.Combine(moviePath, "release-info.txt");

            if (_diskProvider.FileExists(releaseInfo))
            {
                set.Add(releaseInfo);
            }

            return set;
        }

        // The disc's main feature stream (largest .m2ts / .VOB): probing it with ffprobe
        // gives real MediaInfo for a disc without ever touching the structure.
        public string GetMainVideoFile(string payloadPath, DiscType discType)
        {
            string extension;

            switch (discType)
            {
                case DiscType.BlurayFolder:
                    extension = ".m2ts";
                    break;
                case DiscType.DvdFolder:
                    extension = ".vob";
                    break;
                default:
                    return null;
            }

            if (!_diskProvider.FolderExists(payloadPath))
            {
                return null;
            }

            string mainFile = null;
            long mainSize = -1;

            foreach (var file in _diskProvider.GetFiles(payloadPath, true))
            {
                if (!extension.Equals(Path.GetExtension(file), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                long size;

                try
                {
                    size = _diskProvider.GetFileSize(file);
                }
                catch (IOException)
                {
                    continue;
                }

                if (size > mainSize)
                {
                    mainSize = size;
                    mainFile = file;
                }
            }

            return mainFile;
        }

        private bool HasMarkerFile(string folderPath, string markerName)
        {
            return _diskProvider.GetFiles(folderPath, false)
                                .Any(f => markerName.Equals(Path.GetFileName(f), StringComparison.OrdinalIgnoreCase));
        }

        private static string GetLeafName(string path)
        {
            return path.TrimEnd(Separators).Split(Separators, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        }
    }
}
