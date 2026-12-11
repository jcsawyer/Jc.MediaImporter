using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Reactive.Linq;
using System.Windows.Input;
using Avalonia.Threading;
using DynamicData;
using Jc.MediaImporter.Core;
using ReactiveUI;

namespace Jc.MediaImporter.ViewModels.Import;

public class ConfigureImportViewModel : ViewModelBase
{
    private readonly ImportViewModel _import;

    public ConfigureImportViewModel(ImportViewModel import, ObservableCollection<MediaFileViewModel> media, ObservableCollection<MediaFileErrorViewModel> errorMedia)
    {
        _import = import ?? throw new ArgumentNullException(nameof(import));
        Media = media;
        ErrorMedia = errorMedia;

        ImportCommand = ReactiveCommand.Create(Import);

        _selectedPhotos.CollectionChanged += OnSelectedPhotosCollectionChanged;
        _selectedVideos.CollectionChanged += OnSelectedVideosCollectionChanged;

        foreach (var file in Media)
        {
            _mediaCache.AddOrUpdate(file);
        }
        _mediaCache.Connect()
            .Filter(x => x.Type == MediaType.Photo)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Bind(out _photos)
            .Subscribe();

        _mediaCache.Connect()
            .Filter(x => x.Type == MediaType.Video)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Bind(out _videos)
            .Subscribe();
    }

    public ICommand ImportCommand { get; }

    private SourceCache<MediaFileViewModel, string> _mediaCache = new SourceCache<MediaFileViewModel, string>(x => x.Path);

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

    private readonly ReadOnlyObservableCollection<MediaFileViewModel> _photos;
    public ReadOnlyObservableCollection<MediaFileViewModel> Photos => _photos;

    private readonly ReadOnlyObservableCollection<MediaFileViewModel> _videos;
    public ReadOnlyObservableCollection<MediaFileViewModel> Videos => _videos;

    private ObservableCollection<MediaFileViewModel> _selectedPhotos = new();
    public ObservableCollection<MediaFileViewModel> SelectedPhotos
    {
        get => _selectedPhotos;
        set
        {
            if (ReferenceEquals(_selectedPhotos, value))
            {
                return;
            }

            _selectedPhotos.CollectionChanged -= OnSelectedPhotosCollectionChanged;
            this.RaiseAndSetIfChanged(ref _selectedPhotos, value ?? new ObservableCollection<MediaFileViewModel>());
            _selectedPhotos.CollectionChanged += OnSelectedPhotosCollectionChanged;
            this.RaisePropertyChanged(nameof(SelectedPhotosCount));
        }
    }

    public int SelectedPhotosCount => _selectedPhotos.Count;

    private ObservableCollection<MediaFileViewModel> _selectedVideos = new();
    public ObservableCollection<MediaFileViewModel> SelectedVideos
    {
        get => _selectedVideos;
        set
        {
            if (ReferenceEquals(_selectedVideos, value))
            {
                return;
            }

            _selectedVideos.CollectionChanged -= OnSelectedVideosCollectionChanged;
            this.RaiseAndSetIfChanged(ref _selectedVideos, value ?? new ObservableCollection<MediaFileViewModel>());
            _selectedVideos.CollectionChanged += OnSelectedVideosCollectionChanged;
            this.RaisePropertyChanged(nameof(SelectedVideosCount));
        }
    }

    public int SelectedVideosCount => _selectedVideos.Count;

    public void SelectAll()
    {
        SelectedPhotos = new ObservableCollection<MediaFileViewModel>(Photos);
        SelectedVideos = new ObservableCollection<MediaFileViewModel>(Videos);
    }

    public void DeselectAll()
    {
        SelectedPhotos = new ObservableCollection<MediaFileViewModel>();
        SelectedVideos = new ObservableCollection<MediaFileViewModel>();
    }

    private void OnSelectedPhotosCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        this.RaisePropertyChanged(nameof(SelectedPhotosCount));
    }

    private void OnSelectedVideosCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        this.RaisePropertyChanged(nameof(SelectedVideosCount));
    }

    private void Import()
    {
        if (SelectedPhotos.Count == 0 && SelectedVideos.Count == 0)
        {
            return;
        }
        var photos = SelectedPhotos.ToList();
        var videos = SelectedVideos.ToList();
        Dispatcher.UIThread.Post(() => _import.ImportCommand.Execute((photos, videos)));
    }
}