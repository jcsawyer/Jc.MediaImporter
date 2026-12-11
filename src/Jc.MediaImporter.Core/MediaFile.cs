using System.Globalization;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.FileSystem;
using MetadataExtractor.Formats.QuickTime;

namespace Jc.MediaImporter.Core;

public sealed class MediaFile
{
    private static readonly HashSet<string> _photoExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".png", ".jpeg", ".gif", ".nef", ".heic" };
    private static readonly HashSet<string> _videoExtensions = new(StringComparer.OrdinalIgnoreCase) { ".avi", ".mov", ".mp4" };
    private static readonly HashSet<string> _audioExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".flac", ".wma" };

    public MediaFile(string path, IEnumerable<MetadataExtractor.Directory?> directories)
    {
        Path = !string.IsNullOrEmpty(path) ? path : throw new ArgumentNullException(nameof(path));
        if (directories is null)
        {
            throw new ArgumentNullException(nameof(directories));
        }

        Name = System.IO.Path.GetFileNameWithoutExtension(Path);
        Extension = System.IO.Path.GetExtension(Path);
        Type = GetMediaType(Extension);

        FileMetadataDirectory? fileDir = null;
        ExifSubIfdDirectory? exifDir = null;
        QuickTimeMovieHeaderDirectory? qtDir = null;

        foreach (var dir in directories)
        {
            if (dir is null)
            {
                continue;
            }

            if (fileDir is null && dir is FileMetadataDirectory f)
            {
                fileDir = f;
            }
            else if (exifDir is null && dir is ExifSubIfdDirectory e)
            {
                exifDir = e;
            }
            else if (qtDir is null && dir is QuickTimeMovieHeaderDirectory q)
            {
                qtDir = q;
            }
        }

        Date = ComputeDate(fileDir, exifDir, qtDir);
        SortedName = $"{Date.Year}{Date.Month:00}{Date.Day:00}_{Date.Hour:00}{Date.Minute:00}{Date.Second:00}";
        Duration = Type == MediaType.Video && TryGetQuickTimeMovieDuration(qtDir, out var duration)
            ? duration
            : null;
    }

    public static bool IsSupportedMedia(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var ext = System.IO.Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && (_photoExtensions.Contains(ext) || _videoExtensions.Contains(ext));
    }

    public static MediaType GetMediaType(string extension) =>
        _photoExtensions.Contains(extension)
            ? MediaType.Photo
            : _videoExtensions.Contains(extension)
                ? MediaType.Video
                : MediaType.Other;

    public MediaType Type { get; }

    public string Path { get; }

    public string Name { get; }

    public string Extension { get; }

    public string SortedName { get; }

    public DateTime Date { get; }

    public TimeSpan? Duration { get; }

    public override int GetHashCode()
    {
        return StringComparer.OrdinalIgnoreCase.GetHashCode(Path);
    }

    public override bool Equals(object? obj)
    {
        return obj is MediaFile mediaFile && mediaFile.Path.Equals(Path, StringComparison.OrdinalIgnoreCase);
    }

    private static DateTime ComputeDate(
        FileMetadataDirectory? fileDir,
        ExifSubIfdDirectory? exifDir,
        QuickTimeMovieHeaderDirectory? qtDir)
    {
        var hasFileDate = TryGetFileDate(fileDir, out var fileDate) && fileDate.Year > 1990;

        if (!TryGetExifDate(exifDir, out var value))
        {
            TryGetQuickTimeMovieDate(qtDir, out value);
        }

        // Return file date when it's less than the metadata value but greater than a nonsense date
        return value == DateTime.MinValue || (hasFileDate && fileDate < value)
            ? fileDate
            : value;
    }

    private static bool TryGetFileDate(FileMetadataDirectory? fileDir, out DateTime dateTime)
    {
        var dateTimeOriginal = fileDir?.GetDescription(FileMetadataDirectory.TagFileModifiedDate);
        if (!string.IsNullOrEmpty(dateTimeOriginal))
        {
            if (dateTimeOriginal.Contains("Sept"))
            {
                dateTimeOriginal = dateTimeOriginal.Replace("Sept", "Sep");
            }
            if (DateTime.TryParseExact(dateTimeOriginal, "ddd MMM dd HH:mm:ss zzz yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out dateTime))
            {
                return true;
            }
        }
        dateTime = DateTime.MinValue;
        return false;
    }

    private static bool TryGetExifDate(ExifSubIfdDirectory? exifDir, out DateTime dateTime)
    {
        var dateTimeOriginal = exifDir?.GetDescription(ExifDirectoryBase.TagDateTimeOriginal);
        if (!string.IsNullOrWhiteSpace(dateTimeOriginal))
        {
            if (dateTimeOriginal.Contains("Sept"))
            {
                dateTimeOriginal = dateTimeOriginal.Replace("Sept", "Sep");
            }
            if (DateTime.TryParse(dateTimeOriginal, out dateTime) ||
                DateTime.TryParseExact(dateTimeOriginal, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out dateTime))
            {
                return true;
            }
        }
        dateTime = DateTime.MinValue;
        return false;
    }

    private static bool TryGetQuickTimeMovieDate(QuickTimeMovieHeaderDirectory? qtDir, out DateTime dateTime)
    {
        var dateTimeOriginal = qtDir?.GetDescription(QuickTimeMovieHeaderDirectory.TagCreated);
        if (!string.IsNullOrWhiteSpace(dateTimeOriginal))
        {
            if (dateTimeOriginal.Contains("Sept"))
            {
                dateTimeOriginal = dateTimeOriginal.Replace("Sept", "Sep");
            }
            if (DateTime.TryParseExact(dateTimeOriginal, "ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out dateTime))
            {
                if (dateTime.Year < 2000)
                {
                    dateTime = DateTime.MinValue;
                    return false;
                }
                return true;
            }
        }
        dateTime = DateTime.MinValue;
        return false;
    }

    private static bool TryGetQuickTimeMovieDuration(QuickTimeMovieHeaderDirectory? qtDir, out TimeSpan? duration)
    {
        var durationOriginal = qtDir?.GetDescription(QuickTimeMovieHeaderDirectory.TagDuration);
        if (!string.IsNullOrWhiteSpace(durationOriginal) &&
            TimeSpan.TryParse(durationOriginal, CultureInfo.InvariantCulture, out var parsed))
        {
            duration = parsed;
            return true;
        }
        duration = null;
        return false;
    }
}
