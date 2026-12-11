using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using Jc.MediaImporter.Core;
using Jc.MediaImporter.Helpers;
using ReactiveUI;

namespace Jc.MediaImporter.ViewModels.Import;

public class ImportingViewModel : ViewModelBase
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly ImportViewModel _import;

    private readonly IReadOnlyList<MediaFileViewModel> _photos;
    public IReadOnlyList<MediaFileViewModel> Photos => _photos;

    private readonly IReadOnlyList<MediaFileViewModel> _videos;
    public IReadOnlyList<MediaFileViewModel> Videos => _videos;

    public ImportingViewModel(ImportViewModel import, List<MediaFileViewModel> photos, List<MediaFileViewModel> videos)
    {
        _import = import ?? throw new ArgumentNullException(nameof(import));
        _photos = photos;
        _videos = videos;

        _totalFiles = _photos.Count + _videos.Count;

        RestartCommand = ReactiveCommand.Create(Restart);

        Task.Run(ImportAsync);
    }

    public ICommand RestartCommand { get; }

    private bool _isSeedingDirectories = true;
    public bool IsSeedingDirectories
    {
        get => _isSeedingDirectories;
        set => this.RaiseAndSetIfChanged(ref _isSeedingDirectories, value);
    }

    private bool _isImporting;

    public bool IsImporting
    {
        get => _isImporting;
        set => this.RaiseAndSetIfChanged(ref _isImporting, value);
    }

    private MediaFileViewModel? _currentFile;

    public MediaFileViewModel? CurrentFile
    {
        get => _currentFile;
        set => this.RaiseAndSetIfChanged(ref _currentFile, value);
    }

    private int _totalFiles;

    public int TotalFiles
    {
        get => _totalFiles;
        set => this.RaiseAndSetIfChanged(ref _totalFiles, value);
    }

    private int _completedFiles = 0;

    public int CompletedFiles
    {
        get => _completedFiles;
        set => this.RaiseAndSetIfChanged(ref _completedFiles, value);
    }

    private sealed class TargetFolderState
    {
        private readonly object _lock = new();
        private readonly HashSet<string> _existingFileNames;

        public TargetFolderState(string directoryPath)
        {
            _existingFileNames = new HashSet<string>(PathComparer);
            foreach (var existingFile in Directory.EnumerateFiles(directoryPath))
            {
                _existingFileNames.Add(Path.GetFileName(existingFile));
            }
        }

        public string ReserveUniqueFileName(string baseName, string extension)
        {
            lock (_lock)
            {
                var candidate = $"{baseName}{extension}";
                if (_existingFileNames.Add(candidate))
                {
                    return candidate;
                }

                var suffix = 1;
                while (true)
                {
                    candidate = $"{baseName}_{suffix}{extension}";
                    if (_existingFileNames.Add(candidate))
                    {
                        return candidate;
                    }
                    suffix++;
                }
            }
        }
    }

    private async Task ImportAsync()
    {
        Dispatcher.UIThread.Post(() => IsSeedingDirectories = true);

        var photosRoot = SettingsViewModel.Instance.DefaultPhotosDirectory;
        var videosRoot = SettingsViewModel.Instance.DefaultVideosDirectory;
        var manageVm = ManageViewModel.Instance;

        var workItems = new List<(MediaFileViewModel File, string TargetDir)>(_photos.Count + _videos.Count);
        var targetFolders = new Dictionary<string, TargetFolderState>(PathComparer);

        void PrepareItems(IReadOnlyList<MediaFileViewModel> items, string root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            foreach (var file in items)
            {
                var monthFolder = $"{file.Date.Year}-{file.Date.Month:00}";
                var targetDir = Path.Combine(root, monthFolder);

                if (!targetFolders.ContainsKey(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                    targetFolders[targetDir] = new TargetFolderState(targetDir);
                }

                workItems.Add((file, targetDir));
            }
        }

        PrepareItems(_photos, photosRoot);
        PrepareItems(_videos, videosRoot);

        Dispatcher.UIThread.Post(() =>
        {
            TotalFiles = workItems.Count;
            IsSeedingDirectories = false;
            IsImporting = true;
        });

        var sourceDirsToCheck = new ConcurrentDictionary<string, byte>(PathComparer);
        var completed = 0;
        var lastProgressTicks = 0L;

        await Files.ProcessParallelAsync(workItems, (item, _) =>
        {
            var (file, targetDir) = item;
            var folderState = targetFolders[targetDir];

            try
            {
                var sourceInfo = new FileInfo(file.Path);
                var size = sourceInfo.Exists ? sourceInfo.Length : 0;
                var lastWriteUtcTicks = sourceInfo.Exists ? sourceInfo.LastWriteTimeUtc.Ticks : 0;

                var fileName = folderState.ReserveUniqueFileName(file.SortedName, file.Extension);
                var destinationPath = Path.Combine(targetDir, fileName);

                File.Move(file.Path, destinationPath);

                if (file.Type == MediaType.Photo)
                {
                    manageVm.RegisterImportedFile(destinationPath, size, lastWriteUtcTicks);
                }
            }
            catch (IOException ex)
            {
                Console.WriteLine(ex);
            }
            finally
            {
                var dir = Path.GetDirectoryName(file.Path);
                if (!string.IsNullOrEmpty(dir))
                {
                    sourceDirsToCheck[dir] = 0;
                }
            }

            var done = Interlocked.Increment(ref completed);
            ReportProgressThrottled(ref lastProgressTicks, done, file);
            return ValueTask.CompletedTask;
        }, maxDegreeOfParallelism: Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

        // Clean up emptied source directories once at the end (deepest paths first)
        foreach (var dir in sourceDirsToCheck.Keys.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(dir) &&
                    Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                        .All(x => x.EndsWith("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
                                  x.EndsWith(".DS_Store", StringComparison.OrdinalIgnoreCase)))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        manageVm.PersistIndexIfDirty();

        var finalCompleted = completed;
        Dispatcher.UIThread.Post(() =>
        {
            CompletedFiles = finalCompleted;
            IsImporting = false;
        });
    }

    private void ReportProgressThrottled(ref long lastTimestamp, int completedCount, MediaFileViewModel file)
    {
        var now = Stopwatch.GetTimestamp();
        var prev = Interlocked.Read(ref lastTimestamp);
        if ((now - prev) * 1000 / Stopwatch.Frequency < 75)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref lastTimestamp, now, prev) == prev)
        {
            Dispatcher.UIThread.Post(() =>
            {
                CurrentFile = file;
                CompletedFiles = completedCount;
            });
        }
    }

    private void Restart()
    {
        Dispatcher.UIThread.Post(() => _import.StopImportCommand.Execute(null));
    }
}