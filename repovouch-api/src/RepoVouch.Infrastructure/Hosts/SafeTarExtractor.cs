using System.Formats.Tar;
using System.IO.Compression;
using RepoVouch.Core.Review;

namespace RepoVouch.Infrastructure.Hosts;

public sealed class SnapshotTooLargeException(string message) : Exception(message);

public sealed record ExtractionResult(IReadOnlyList<SnapshotFile> Files, int SkippedEntries, long TotalBytes);

/// <summary>
/// Extracts a host tarball (gzip) defensively: only regular files and directories are written; symlinks, hard links,
/// devices and FIFOs are skipped; paths are confined to the destination (no absolute paths, no "..", no drive or
/// stream syntax); total size and entry count are bounded. Nothing extracted is ever executed, and no file mode bits
/// from the archive are applied.
/// </summary>
public static class SafeTarExtractor
{
    /// <param name="stripFirstComponent">GitHub tarballs wrap everything in one "{owner}-{repo}-{sha}/" directory.</param>
    public static ExtractionResult Extract(Stream gzipTar, string destination, long maxTotalBytes, int maxEntries, bool stripFirstComponent = true,
        CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(destination);
        Directory.CreateDirectory(root);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

        var files = new List<SnapshotFile>();
        var skipped = 0;
        long total = 0;
        var entries = 0;

        using var gz = new GZipStream(gzipTar, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new TarReader(gz, leaveOpen: true);
        var buffer = new byte[81920];

        TarEntry? entry;
        while ((entry = reader.GetNextEntry(copyData: false)) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++entries > maxEntries) throw new SnapshotTooLargeException($"The snapshot has more than {maxEntries} entries.");

            var isFile = entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile;
            var isDir = entry.EntryType == TarEntryType.Directory;
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes) continue;
            if (!isFile && !isDir)
            {
                skipped++; // symlinks, hard links, devices, FIFOs, sparse files: never materialized
                continue;
            }

            var relative = SafeRelativePath(entry.Name, stripFirstComponent);
            if (relative is null)
            {
                if (!IsWrapperDirectory(entry.Name, stripFirstComponent, isDir)) skipped++;
                continue;
            }

            var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(rootWithSep, StringComparison.Ordinal))
            {
                skipped++;
                continue;
            }

            if (isDir)
            {
                TryCreateDirectory(full);
                continue;
            }

            if (entry.Length < 0 || total + entry.Length > maxTotalBytes)
                throw new SnapshotTooLargeException($"The snapshot exceeds the limit of {maxTotalBytes / (1024 * 1024)} MB.");

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                // CreateNew: a duplicate path (or a path colliding with a directory) is skipped, never overwritten through.
                using var output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                long written = 0;
                if (entry.DataStream is { } data)
                {
                    int read;
                    while ((read = data.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        written += read;
                        if (total + written > maxTotalBytes)
                            throw new SnapshotTooLargeException($"The snapshot exceeds the limit of {maxTotalBytes / (1024 * 1024)} MB.");
                        output.Write(buffer, 0, read);
                    }
                }
                total += written;
                files.Add(new SnapshotFile(relative, full, written));
            }
            catch (IOException)
            {
                skipped++;
            }
            catch (UnauthorizedAccessException)
            {
                skipped++;
            }
            catch (ArgumentException)
            {
                skipped++;
            }
            catch (NotSupportedException)
            {
                skipped++;
            }
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new ExtractionResult(files, skipped, total);
    }

    private static bool IsWrapperDirectory(string name, bool strip, bool isDir) =>
        strip && isDir && name.TrimEnd('/').IndexOf('/') < 0;

    /// <summary>Returns a normalized relative path with '/' separators, or null when the entry name is unsafe or empty.</summary>
    public static string? SafeRelativePath(string name, bool stripFirstComponent)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('\\') || name.Contains('\0')) return null;
        if (name.StartsWith('/')) return null;
        var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (stripFirstComponent)
        {
            if (segments.Count <= 1) return null;
            segments.RemoveAt(0);
        }
        if (segments.Count == 0) return null;
        foreach (var s in segments)
        {
            if (s is "." or "..") return null;
            if (s.Contains(':')) return null; // drive letters, NTFS alternate data streams
            if (s.Any(c => c < 0x20)) return null;
            if (s.Length > 255) return null;
            if (OperatingSystem.IsWindows() && IsWindowsReserved(s)) return null;
        }
        return string.Join('/', segments);
    }

    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static bool IsWindowsReserved(string segment)
    {
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return true;
        if (segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0) return true;
        var stem = segment.Split('.')[0];
        return WindowsDeviceNames.Contains(stem);
    }

    private static void TryCreateDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
