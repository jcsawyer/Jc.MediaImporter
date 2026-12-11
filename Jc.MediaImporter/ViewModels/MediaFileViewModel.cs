using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Jc.MediaImporter.Core;
using ReactiveUI;

namespace Jc.MediaImporter.ViewModels;

public sealed class MediaFileViewModel : ViewModelBase
{
    private const int ThumbnailWidth = 100;
    private const int MaxExifHeaderBytes = 64 * 1024;

    private static readonly Bitmap DefaultThumbnail =
        new Bitmap(AssetLoader.Open(new Uri("avares://Jc.MediaImporter/Assets/Placeholder Image.png")));

    private static readonly SemaphoreSlim PhotoThumbnailSemaphore =
        new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

    private static readonly SemaphoreSlim VideoThumbnailSemaphore = new(2);

    private static readonly string FfmpegPath = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location) ?? AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");

    private readonly MediaFile _mediaFile;

    public MediaFileViewModel(MediaFile mediaFile)
    {
        _mediaFile = mediaFile;
    }

    public MediaType Type => _mediaFile.Type;

    public string Path => _mediaFile.Path;

    public string Name => _mediaFile.Name;

    public string Extension => _mediaFile.Extension;

    public string SortedName => _mediaFile.SortedName;

    public DateTime Date => _mediaFile.Date;

    private Bitmap? _thumbnail = DefaultThumbnail;

    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        private set => this.RaiseAndSetIfChanged(ref _thumbnail, value);
    }

    private bool _isDuplicate;

    public bool IsDuplicate
    {
        get => _isDuplicate;
        set => this.RaiseAndSetIfChanged(ref _isDuplicate, value);
    }

    public async Task LoadThumbnailAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (Type is MediaType.Photo)
        {
            await PhotoThumbnailSemaphore.WaitAsync(cancellationToken);
            try
            {
                var bitmap = await Task.Run(() => DecodePhotoThumbnail(Path, Extension), cancellationToken);
                if (bitmap is not null && !cancellationToken.IsCancellationRequested)
                {
                    Dispatcher.UIThread.Post(() => Thumbnail = bitmap);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                Dispatcher.UIThread.Post(() => Thumbnail = DefaultThumbnail);
            }
            finally
            {
                PhotoThumbnailSemaphore.Release();
            }
        }
        else if (Type is MediaType.Video)
        {
            await VideoThumbnailSemaphore.WaitAsync(cancellationToken);
            try
            {
                var bitmap = await CreateVideoThumbnailUsingFfmpegAsync(Path, "5", cancellationToken)
                             ?? await CreateVideoThumbnailUsingFfmpegAsync(Path, "0", cancellationToken);

                if (!cancellationToken.IsCancellationRequested)
                {
                    Dispatcher.UIThread.Post(() => Thumbnail = bitmap ?? DefaultThumbnail);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                Dispatcher.UIThread.Post(() => Thumbnail = DefaultThumbnail);
            }
            finally
            {
                VideoThumbnailSemaphore.Release();
            }
        }
        else
        {
            Dispatcher.UIThread.Post(() => Thumbnail = DefaultThumbnail);
        }
    }

    private static Bitmap? DecodePhotoThumbnail(string path, string extension)
    {
        if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            var exifBitmap = TryDecodeEmbeddedJpegThumbnail(path);
            if (exifBitmap is not null)
            {
                return exifBitmap;
            }
        }

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);
        return Bitmap.DecodeToWidth(stream, ThumbnailWidth);
    }

    private static Bitmap? TryDecodeEmbeddedJpegThumbnail(string path)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxExifHeaderBytes);
        try
        {
            int bytesRead;
            using (var stream = File.OpenRead(path))
            {
                bytesRead = stream.Read(buffer, 0, MaxExifHeaderBytes);
            }

            if (bytesRead < 16 || buffer[0] != 0xFF || buffer[1] != 0xD8)
            {
                return null;
            }

            var pos = 2;
            while (pos + 4 < bytesRead && buffer[pos] == 0xFF)
            {
                var marker = buffer[pos + 1];
                if (marker == 0xDA || marker == 0xD9) // SOS or EOI
                {
                    break;
                }

                var segLen = (buffer[pos + 2] << 8) | buffer[pos + 3];
                if (segLen < 2)
                {
                    break;
                }

                var segDataStart = pos + 4;
                var segEnd = Math.Min(pos + 2 + segLen, bytesRead);

                // APP1 Exif segment
                if (marker == 0xE1 && segEnd - segDataStart > 16 &&
                    buffer[segDataStart] == 'E' && buffer[segDataStart + 1] == 'x' &&
                    buffer[segDataStart + 2] == 'i' && buffer[segDataStart + 3] == 'f' &&
                    buffer[segDataStart + 4] == 0 && buffer[segDataStart + 5] == 0)
                {
                    var thumbStart = -1;
                    for (var i = segDataStart + 6; i + 2 < segEnd; i++)
                    {
                        if (buffer[i] == 0xFF && buffer[i + 1] == 0xD8 && buffer[i + 2] == 0xFF)
                        {
                            thumbStart = i;
                            break;
                        }
                    }

                    if (thumbStart >= 0)
                    {
                        var thumbEnd = -1;
                        for (var i = segEnd - 2; i > thumbStart + 2; i--)
                        {
                            if (buffer[i] == 0xFF && buffer[i + 1] == 0xD9)
                            {
                                thumbEnd = i + 2;
                                break;
                            }
                        }

                        if (thumbEnd > thumbStart)
                        {
                            using var thumbStream = new MemoryStream(buffer, thumbStart, thumbEnd - thumbStart, writable: false);
                            return Bitmap.DecodeToWidth(thumbStream, ThumbnailWidth);
                        }
                    }

                    break;
                }

                pos += 2 + segLen;
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return null;
    }

    private static async Task<Bitmap?> CreateVideoThumbnailUsingFfmpegAsync(
        string path,
        string seekSeconds,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-ss");
        startInfo.ArgumentList.Add(seekSeconds);
        startInfo.ArgumentList.Add("-an");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(path);
        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add($"scale={ThumbnailWidth}:-1");
        startInfo.ArgumentList.Add("-vframes");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("image2pipe");
        startInfo.ArgumentList.Add("-vcodec");
        startInfo.ArgumentList.Add("mjpeg");
        startInfo.ArgumentList.Add("pipe:1");

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            return null;
        }

        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        });

        using var outputStream = new MemoryStream();
        var copyTask = process.StandardOutput.BaseStream.CopyToAsync(outputStream, cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await Task.WhenAll(copyTask, stderrTask);
        await process.WaitForExitAsync(cancellationToken);

        if (outputStream.Length == 0)
        {
            return null;
        }

        outputStream.Position = 0;
        return new Bitmap(outputStream);
    }
}