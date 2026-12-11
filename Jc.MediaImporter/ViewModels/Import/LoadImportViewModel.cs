using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using Jc.MediaImporter.Core;
using Jc.MediaImporter.Helpers;
using MetadataExtractor;
using ReactiveUI;
using Directory = System.IO.Directory;

namespace Jc.MediaImporter.ViewModels.Import;

public class LoadImportViewModel : ViewModelBase
{
    private readonly ImportViewModel _import;

    public LoadImportViewModel(ImportViewModel import)
    {
        _import = import ?? throw new ArgumentNullException(nameof(import));
        StopImportCommand = ReactiveCommand.Create(StopImport);
        ConfigureImportCommand = ReactiveCommand.Create(ConfigureImport);
        Task.Run(() => LoadMediaAsync(SettingsViewModel.Instance.DefaultSourceDirectory));
    }

    public ICommand StopImportCommand { get; }
    public ICommand ConfigureImportCommand { get; }

    private CancellationTokenSource? _cancellationTokenSource;

    private ObservableCollection<MediaFileViewModel>? _media;

    public ObservableCollection<MediaFileViewModel>? Media
    {
        get => _media;
        set => this.RaiseAndSetIfChanged(ref _media, value);
    }

    private ObservableCollection<MediaFileErrorViewModel>? _errorMedia;

    public ObservableCollection<MediaFileErrorViewModel>? ErrorMedia
    {
        get => _errorMedia;
        set => this.RaiseAndSetIfChanged(ref _errorMedia, value);
    }

    private bool _isLoading = true;

    public bool IsLoading
    {
        get => _isLoading;
        set => this.RaiseAndSetIfChanged(ref _isLoading, value);
    }

    private string _error = string.Empty;

    public string Error
    {
        get => _error;
        set => this.RaiseAndSetIfChanged(ref _error, value);
    }

    private string _currentFile = string.Empty;

    public string CurrentFile
    {
        get => _currentFile;
        set => this.RaiseAndSetIfChanged(ref _currentFile, value);
    }

    private void StopImport()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _cancellationTokenSource?.Cancel();
            Error = string.Empty;
            CurrentFile = string.Empty;
            _import.StopImportCommand.Execute(null);
        });
    }

    private void ConfigureImport()
    {
        Dispatcher.UIThread.Post(() => _import.ConfigureImportCommand.Execute((Media, ErrorMedia)));
    }

    private async Task LoadMediaAsync(string? sourceDirectory)
    {
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource = new CancellationTokenSource();
        var cancellationToken = _cancellationTokenSource.Token;

        Dispatcher.UIThread.Post(() => Media = null);

        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsLoading = false;
                Error = "Invalid source directory, please check your settings and try again.";
            });
            return;
        }

        var photosRoot = SettingsViewModel.Instance.DefaultPhotosDirectory;
        var videosRoot = SettingsViewModel.Instance.DefaultVideosDirectory;
        var manageVm = ManageViewModel.Instance;

        var result = new ConcurrentBag<MediaFileViewModel>();
        var errors = new ConcurrentBag<MediaFileErrorViewModel>();
        var lastUiUpdateTicks = 0L;

        var supportedEntries = Files.EnumerateFileEntries(sourceDirectory)
            .Where(entry => MediaFile.IsSupportedMedia(entry.Path));

        try
        {
            await Files.ProcessParallelAsync(supportedEntries, (entry, ct) =>
            {
                ct.ThrowIfCancellationRequested();

                ReportCurrentFileThrottled(ref lastUiUpdateTicks, entry.Path);

                IReadOnlyList<MetadataExtractor.Directory?> directories;
                try
                {
                    directories = ImageMetadataReader.ReadMetadata(entry.Path);
                }
                catch (Exception ex)
                {
                    if (!ex.Message.Equals("File format could not be determined", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(new MediaFileErrorViewModel { Path = entry.Path, Error = ex.Message });
                    }
                    return ValueTask.CompletedTask;
                }

                var mediaFile = new MediaFile(entry.Path, directories);
                var vm = new MediaFileViewModel(mediaFile);

                var targetRoot = vm.Type switch
                {
                    MediaType.Photo => photosRoot,
                    MediaType.Video => videosRoot,
                    _ => null
                };

                var expectedTargetPath = !string.IsNullOrEmpty(targetRoot)
                    ? Path.Combine(targetRoot, $"{vm.Date.Year}-{vm.Date.Month:00}", vm.SortedName + vm.Extension)
                    : null;

                vm.IsDuplicate = manageVm.IsDuplicate(vm.Path, entry.Size, expectedTargetPath);
                result.Add(vm);
                return ValueTask.CompletedTask;
            }, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        manageVm.PersistIndexIfDirty();

        var loadedMedia = result.ToList();
        var loadedErrors = errors.ToList();

        Dispatcher.UIThread.Post(() =>
        {
            Media = new ObservableCollection<MediaFileViewModel>(loadedMedia);
            ErrorMedia = new ObservableCollection<MediaFileErrorViewModel>(loadedErrors);
            CurrentFile = string.Empty;
            IsLoading = false;
        });

        // Defer thumbnail decoding until metadata loading completes, with bounded concurrency
        _ = Task.Run(async () =>
        {
            try
            {
                await Files.ProcessParallelAsync(loadedMedia, async (vm, ct) =>
                {
                    await vm.LoadThumbnailAsync(ct);
                }, maxDegreeOfParallelism: Math.Clamp(Environment.ProcessorCount / 2, 2, 4), cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }, cancellationToken);
    }

    private void ReportCurrentFileThrottled(ref long lastTimestamp, string filePath)
    {
        var now = Stopwatch.GetTimestamp();
        var prev = Interlocked.Read(ref lastTimestamp);
        if ((now - prev) * 1000 / Stopwatch.Frequency < 75)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref lastTimestamp, now, prev) == prev)
        {
            Dispatcher.UIThread.Post(() => CurrentFile = filePath);
        }
    }
}