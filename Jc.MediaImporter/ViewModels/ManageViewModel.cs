using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using DynamicData;
using DynamicData.Binding;
using Jc.MediaImporter.Core;
using Jc.MediaImporter.Helpers;
using Jc.MediaImporter.Native;
using MessagePack;
using MetadataExtractor;
using ReactiveUI;
using Directory = System.IO.Directory;

namespace Jc.MediaImporter.ViewModels;

public class ManageViewModel : ViewModelBase
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static ManageViewModel? _instance;
    public static ManageViewModel Instance => _instance ??= new ManageViewModel();

    private readonly object _persistLock = new();
    private string? _indexedRootPath;
    private int _isIndexDirty;

    private ManageViewModel()
    {
        var settings = SettingsViewModel.Instance;
        settings.WhenPropertyChanged<SettingsViewModel, string>(x => x.DefaultPhotosDirectory)
            .DistinctUntilChanged()
            .Throttle(TimeSpan.FromMilliseconds(50))
            .Subscribe(_ => Task.Run(() => PrepareAndIndexAsync(settings.DefaultPhotosDirectory)));
    }

    private CancellationTokenSource? _cancellationTokenSource;
    public ConcurrentDictionary<string, FileData> FileIndex = new(PathComparer);
    private ConcurrentDictionary<long, ConcurrentDictionary<string, byte>> _sizeIndex = new();
    private ConcurrentDictionary<string, byte> _hashIndex = new(StringComparer.OrdinalIgnoreCase);

    private readonly ReadOnlyObservableCollection<MediaFileViewModel>? _photos;
    public ReadOnlyObservableCollection<MediaFileViewModel>? Photos => _photos;

    private bool _isPreparing = true;

    public bool IsPreparing
    {
        get => _isPreparing;
        set => this.RaiseAndSetIfChanged(ref _isPreparing, value);
    }

    private bool _isIndexing = false;

    public bool IsIndexing
    {
        get => _isIndexing;
        set => this.RaiseAndSetIfChanged(ref _isIndexing, value);
    }

    private bool _isLoading = false;

    public bool IsLoading
    {
        get => _isLoading;
        set => this.RaiseAndSetIfChanged(ref _isLoading, value);
    }

    private string _loadingState = string.Empty;

    public string LoadingState
    {
        get => _loadingState;
        set => this.RaiseAndSetIfChanged(ref _loadingState, value);
    }

    private int _totalItems;

    public int TotalItems
    {
        get => _totalItems;
        set => this.RaiseAndSetIfChanged(ref _totalItems, value);
    }

    private int _indexedItems;

    public int IndexedItems
    {
        get => _indexedItems;
        set => this.RaiseAndSetIfChanged(ref _indexedItems, value);
    }

    private int _totalIndexedFiles;

    public int TotalIndexedFiles
    {
        get => _totalIndexedFiles;
        set => this.RaiseAndSetIfChanged(ref _totalIndexedFiles, value);
    }

    private SourceCache<MediaFileViewModel, string> _mediaCache =
        new SourceCache<MediaFileViewModel, string>(x => x.Path);

    private ObservableCollection<MediaFileViewModel>? _media;

    public ObservableCollection<MediaFileViewModel>? Media
    {
        get => _media;
        set => this.RaiseAndSetIfChanged(ref _media, value);
    }

    private ObservableCollection<MediaFileViewModel>? _duplicates;

    public ObservableCollection<MediaFileViewModel>? Duplicates
    {
        get => _duplicates;
        set => this.RaiseAndSetIfChanged(ref _duplicates, value);
    }

    private static string GetIndexFilePath(string rootPath)
    {
        var sanitized = rootPath.Replace('/', '_').Replace('\\', '_').Replace(':', '_');
        return Path.Combine(OS.DataDir, "indexes", sanitized, "files.v2.index");
    }

    private async Task PrepareAndIndexAsync(string? path)
    {
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource = new CancellationTokenSource();
        var cancellationToken = _cancellationTokenSource.Token;

        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsPreparing = false;
                IsIndexing = false;
                LoadingState = string.Empty;
            });
            return;
        }

        _indexedRootPath = path;
        Interlocked.Exchange(ref _isIndexDirty, 0);

        Dispatcher.UIThread.Post(() =>
        {
            IsPreparing = true;
            IsIndexing = false;
            LoadingState = "Scanning target directory...";
        });

        var sw = Stopwatch.StartNew();
        var indexFile = GetIndexFilePath(path);
        var loadedIndex = LoadPersistedIndex(indexFile);
        var newSizeIndex = new ConcurrentDictionary<long, ConcurrentDictionary<string, byte>>();
        var isDirty = false;
        var scannedCount = 0;
        var lastUiUpdateMs = 0L;

        try
        {
            // Single flat OS enumeration pass: retrieves Path, Size, and LastWriteUtcTicks without extra stat() calls
            foreach (var entry in Files.EnumerateFileEntries(path))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (loadedIndex.TryGetValue(entry.Path, out var existing) &&
                    existing.Size == entry.Size &&
                    existing.LastWriteUtcTicks == entry.LastWriteUtcTicks)
                {
                    existing.IsIndexed = true;
                }
                else
                {
                    loadedIndex[entry.Path] = new FileData
                    {
                        Path = entry.Path,
                        Size = entry.Size,
                        LastWriteUtcTicks = entry.LastWriteUtcTicks,
                        IsIndexed = true
                    };
                    isDirty = true;
                }

                var sizeBucket = newSizeIndex.GetOrAdd(entry.Size, _ => new ConcurrentDictionary<string, byte>(PathComparer));
                sizeBucket[entry.Path] = 0;

                scannedCount++;
                var elapsed = sw.ElapsedMilliseconds;
                if (elapsed - lastUiUpdateMs >= 100)
                {
                    lastUiUpdateMs = elapsed;
                    var countSnapshot = scannedCount;
                    Dispatcher.UIThread.Post(() => LoadingState = $"Scanned {countSnapshot} files...");
                }
            }

            foreach (var kvp in loadedIndex)
            {
                if (!kvp.Value.IsIndexed)
                {
                    loadedIndex.TryRemove(kvp.Key, out _);
                    isDirty = true;
                }
            }

            FileIndex = loadedIndex;
            _sizeIndex = newSizeIndex;

            // Size-first duplicate detection: only hash files that share a byte size with another file
            var sizeCollisionCandidates = new List<FileData>();
            foreach (var bucket in newSizeIndex.Values)
            {
                if (bucket.Count > 1)
                {
                    foreach (var candidatePath in bucket.Keys)
                    {
                        if (loadedIndex.TryGetValue(candidatePath, out var data))
                        {
                            sizeCollisionCandidates.Add(data);
                        }
                    }
                }
            }

            var needPartialHash = sizeCollisionCandidates
                .Where(d => string.IsNullOrEmpty(d.PartialHash))
                .ToList();

            Dispatcher.UIThread.Post(() =>
            {
                IsPreparing = false;
                IsIndexing = true;
                TotalItems = needPartialHash.Count;
                IndexedItems = 0;
                LoadingState = needPartialHash.Count > 0
                    ? $"Computing fast fingerprints for {needPartialHash.Count} size-matched files..."
                    : "Checking duplicate index...";
            });

            if (needPartialHash.Count > 0)
            {
                var completed = 0;
                var lastProgressTicks = Stopwatch.GetTimestamp();

                await Files.ProcessParallelAsync(needPartialHash, (data, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var partialHash = Files.GetPartialChecksum(data.Path, data.Size);
                        var updated = data with { PartialHash = partialHash, IsIndexed = true };
                        loadedIndex[data.Path] = updated;
                        isDirty = true;
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }

                    var done = Interlocked.Increment(ref completed);
                    ReportProgressThrottled(ref lastProgressTicks, done, $"Fingerprinting {done}/{needPartialHash.Count}...");
                    return ValueTask.CompletedTask;
                }, cancellationToken: cancellationToken);

                Dispatcher.UIThread.Post(() => IndexedItems = completed);
            }

            // Tier 2: only compute full XxHash128 when (Size, PartialHash) collides
            var partialCollisionGroups = sizeCollisionCandidates
                .Select(d => loadedIndex.TryGetValue(d.Path, out var latest) ? latest : d)
                .Where(d => !string.IsNullOrEmpty(d.PartialHash))
                .GroupBy(d => (d.Size, d.PartialHash))
                .Where(g => g.Count() > 1)
                .SelectMany(g => g)
                .ToList();

            var needFullHash = partialCollisionGroups
                .Where(d => string.IsNullOrEmpty(d.Hash))
                .ToList();

            if (needFullHash.Count > 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    TotalItems = needFullHash.Count;
                    IndexedItems = 0;
                    LoadingState = $"Verifying {needFullHash.Count} candidate duplicates...";
                });

                var completed = 0;
                var lastProgressTicks = Stopwatch.GetTimestamp();

                await Files.ProcessParallelAsync(needFullHash, (data, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var fullHash = Files.GetChecksum(data.Path);
                        var updated = data with { Hash = fullHash, IsIndexed = true };
                        loadedIndex[data.Path] = updated;
                        isDirty = true;
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }

                    var done = Interlocked.Increment(ref completed);
                    ReportProgressThrottled(ref lastProgressTicks, done, $"Verifying {done}/{needFullHash.Count}...");
                    return ValueTask.CompletedTask;
                }, cancellationToken: cancellationToken);

                Dispatcher.UIThread.Post(() => IndexedItems = completed);
            }

            var newHashIndex = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            foreach (var data in loadedIndex.Values)
            {
                if (!string.IsNullOrEmpty(data.Hash))
                {
                    newHashIndex[data.Hash] = 0;
                }
            }
            _hashIndex = newHashIndex;

            if (isDirty)
            {
                Interlocked.Exchange(ref _isIndexDirty, 1);
                PersistIndexIfDirty();
            }
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Indexing was cancelled.");
        }

        Console.WriteLine("Indexed {0} files in {1}ms", scannedCount, sw.ElapsedMilliseconds);

        var totalCount = FileIndex.Count;
        Dispatcher.UIThread.Post(() =>
        {
            TotalIndexedFiles = totalCount;
            IsPreparing = false;
            IsIndexing = false;
            LoadingState = string.Empty;
        });

        if (!cancellationToken.IsCancellationRequested)
        {
            await LoadDuplicatesAsync(cancellationToken);
        }
    }

    public bool IsDuplicate(string sourcePath, long sourceSize, string? expectedTargetPath)
    {
        if (!string.IsNullOrEmpty(expectedTargetPath) && FileIndex.ContainsKey(expectedTargetPath))
        {
            return true;
        }

        if (!_sizeIndex.TryGetValue(sourceSize, out var sameSizePaths) || sameSizePaths.IsEmpty)
        {
            return false;
        }

        string? sourcePartialHash = null;
        string? sourceFullHash = null;

        foreach (var targetPath in sameSizePaths.Keys)
        {
            if (!FileIndex.TryGetValue(targetPath, out var targetData))
            {
                continue;
            }

            var targetPartial = targetData.PartialHash;
            if (string.IsNullOrEmpty(targetPartial))
            {
                try
                {
                    targetPartial = Files.GetPartialChecksum(targetData.Path, targetData.Size);
                    targetData = targetData with { PartialHash = targetPartial, IsIndexed = true };
                    FileIndex[targetPath] = targetData;
                    Interlocked.Exchange(ref _isIndexDirty, 1);
                }
                catch
                {
                    continue;
                }
            }

            sourcePartialHash ??= Files.GetPartialChecksum(sourcePath, sourceSize);
            if (!string.Equals(sourcePartialHash, targetPartial, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var targetFull = targetData.Hash;
            if (string.IsNullOrEmpty(targetFull))
            {
                try
                {
                    targetFull = Files.GetChecksum(targetData.Path);
                    targetData = targetData with { Hash = targetFull, IsIndexed = true };
                    FileIndex[targetPath] = targetData;
                    _hashIndex[targetFull] = 0;
                    Interlocked.Exchange(ref _isIndexDirty, 1);
                }
                catch
                {
                    continue;
                }
            }

            sourceFullHash ??= Files.GetChecksum(sourcePath);
            if (string.Equals(sourceFullHash, targetFull, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public void RegisterImportedFile(string targetPath, long size, long lastWriteUtcTicks)
    {
        var data = new FileData
        {
            Path = targetPath,
            Size = size,
            LastWriteUtcTicks = lastWriteUtcTicks,
            IsIndexed = true
        };

        FileIndex[targetPath] = data;
        var bucket = _sizeIndex.GetOrAdd(size, _ => new ConcurrentDictionary<string, byte>(PathComparer));
        bucket[targetPath] = 0;
        Interlocked.Exchange(ref _isIndexDirty, 1);
        var newCount = FileIndex.Count;
        Dispatcher.UIThread.Post(() => TotalIndexedFiles = newCount);
    }

    public void PersistIndexIfDirty()
    {
        var root = _indexedRootPath;
        if (string.IsNullOrEmpty(root) || Interlocked.Exchange(ref _isIndexDirty, 0) == 0)
        {
            return;
        }

        var indexFile = GetIndexFilePath(root);
        lock (_persistLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(indexFile);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var tempFile = indexFile + ".tmp";
                var snapshot = FileIndex.Values.ToList();
                using (var stream = File.Create(tempFile))
                {
                    MessagePackSerializer.Serialize(stream, snapshot);
                }
                File.Move(tempFile, indexFile, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to persist index: {ex.Message}");
            }
        }
    }

    private static ConcurrentDictionary<string, FileData> LoadPersistedIndex(string indexFile)
    {
        var result = new ConcurrentDictionary<string, FileData>(PathComparer);
        if (!File.Exists(indexFile))
        {
            return result;
        }

        try
        {
            using var stream = File.OpenRead(indexFile);
            var items = MessagePackSerializer.Deserialize<List<FileData>>(stream);
            if (items is not null)
            {
                foreach (var item in items)
                {
                    if (!string.IsNullOrEmpty(item.Path))
                    {
                        item.IsIndexed = false;
                        result[item.Path] = item;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load index, rebuilding: {ex.Message}");
        }

        return result;
    }

    private void ReportProgressThrottled(ref long lastTimestamp, int completedCount, string stateText)
    {
        var now = Stopwatch.GetTimestamp();
        var prev = Interlocked.Read(ref lastTimestamp);
        if ((now - prev) * 1000 / Stopwatch.Frequency < 100)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref lastTimestamp, now, prev) == prev)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IndexedItems = completedCount;
                LoadingState = stateText;
            });
        }
    }

    private async Task LoadDuplicatesAsync(CancellationToken cancellationToken)
    {
        var duplicatePaths = FileIndex
            .Where(x => !string.IsNullOrEmpty(x.Value.Hash))
            .GroupBy(x => x.Value.Hash!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .SelectMany(g => g.Select(x => x.Key))
            .Where(MediaFile.IsSupportedMedia)
            .ToList();

        if (duplicatePaths.Count == 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                LoadingState = string.Empty;
                IsLoading = false;
                Duplicates = new ObservableCollection<MediaFileViewModel>();
            });
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            IsLoading = true;
            LoadingState = $"Loading {duplicatePaths.Count} duplicate items...";
        });

        var result = new ConcurrentBag<MediaFileViewModel>();

        try
        {
            await Files.ProcessParallelAsync(duplicatePaths, (file, ct) =>
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var directories = ImageMetadataReader.ReadMetadata(file);
                    result.Add(new MediaFileViewModel(new MediaFile(file, directories)));
                }
                catch
                {
                }

                return ValueTask.CompletedTask;
            }, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var sortedDuplicates = result
            .OrderByDescending(x => x.SortedName, StringComparer.Ordinal)
            .ToList();

        Dispatcher.UIThread.Post(() =>
        {
            LoadingState = string.Empty;
            IsLoading = false;
            Duplicates = new ObservableCollection<MediaFileViewModel>(sortedDuplicates);
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Files.ProcessParallelAsync(sortedDuplicates, async (vm, ct) =>
                {
                    await vm.LoadThumbnailAsync(ct);
                }, maxDegreeOfParallelism: Math.Clamp(Environment.ProcessorCount / 2, 2, 4), cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }, cancellationToken);
    }

    [MessagePackObject]
    public record FileData
    {
        [Key(0)] public required string Path { get; init; }

        [Key(1)] public long Size { get; init; }

        [Key(2)] public string? Hash { get; init; }

        [Key(3)] public long LastWriteUtcTicks { get; init; }

        [Key(4)] public string? PartialHash { get; init; }

        [IgnoreMember] public bool IsIndexed { get; set; }
    }
}