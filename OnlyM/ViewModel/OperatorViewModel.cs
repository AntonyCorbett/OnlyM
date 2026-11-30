using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using MaterialDesignThemes.Wpf;
using OnlyM.Core.Models;
using OnlyM.Core.Services.CommandLine;
using OnlyM.Core.Services.Database;
using OnlyM.Core.Services.Media;
using OnlyM.Core.Services.Options;
using OnlyM.Core.Utils;
using OnlyM.CoreSys;
using OnlyM.CoreSys.Services.Snackbar;
using OnlyM.EventTracking;
using OnlyM.MediaElementAdaption;
using OnlyM.Models;
using OnlyM.PubSubMessages;
using OnlyM.Services.Dialogs;
using OnlyM.Services.DragAndDrop;
using OnlyM.Services.FrozenVideoItems;
using OnlyM.Services.HiddenMediaItems;
using OnlyM.Services.MediaChanging;
using OnlyM.Services.MetaDataQueue;
using OnlyM.Services.Pages;
using OnlyM.Services.PdfOptions;
using OnlyM.Services.WebBrowser;
using Serilog;

namespace OnlyM.ViewModel;

// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class OperatorViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Level that unmute restores when no earlier audible level is known (e.g. OnlyM was started while muted).
    /// </summary>
    public const int DefaultRestoreVolume = 100;

    // A volume level held at least this long counts as "settled" and is what unmute restores,
    // so dragging the slider (or pressing arrow keys) down to 0 restores the level before the
    // drag rather than the last intermediate value (e.g. 1%).
    private static readonly TimeSpan SettledVolumeTime = TimeSpan.FromSeconds(1);

    private readonly IMediaProviderService _mediaProviderService;
    private readonly IThumbnailService _thumbnailService;
    private readonly IMediaMetaDataService _metaDataService;
    private readonly IDatabaseService _databaseService;
    private readonly IOptionsService _optionsService;
    private readonly IPageService _pageService;
    private readonly IMediaStatusChangingService _mediaStatusChangingService;
    private readonly IHiddenMediaItemsService _hiddenMediaItemsService;
    private readonly IFrozenVideosService _frozenVideosService;
    private readonly IPdfOptionsService _pdfOptionsService;
    private readonly IActiveMediaItemsService _activeMediaItemsService;
    private readonly ISnackbarService _snackbarService;
    private readonly IDialogService _dialogService;
    private readonly IDragAndDropService _dragAndDropService;
    private readonly ICommandLineService _commandLineService;

    private readonly MetaDataQueueProducer _metaDataProducer = new();
    private readonly CancellationTokenSource _metaDataCancellationTokenSource = new();
    private readonly Lock _orderPersistLock = new();
    private readonly List<ExternalDropCompletedMessage> _pendingExternalDrops = [];

    // Paths of items played this session; keyed by path so the flag survives list refreshes and folder changes.
    private readonly HashSet<string> _playedItemPaths = new(StringComparer.OrdinalIgnoreCase);

    private MetaDataQueueConsumer? _metaDataConsumer;
    private string? _blankScreenImagePath;
    private bool _pendingLoadMediaItems;
    private bool _startupLoadDone;
    private bool _isLoadingMediaItems;
    private bool _reloadRequestedFromFileChanges;
    private int _thumbnailColWidth = 180;
    private Task _pendingOrderPersistTask = Task.CompletedTask;
    private string? _manualOrderResetScope;
    private DispatcherTimer? _sortModeTimer;
    private int _currentVolume;
    private int _restoreVolume = DefaultRestoreVolume;
    private DateTime _volumeChangedUtc = DateTime.MinValue;

    public OperatorViewModel(
        IMediaProviderService mediaProviderService,
        IThumbnailService thumbnailService,
        IMediaMetaDataService metaDataService,
        IDatabaseService databaseService,
        IOptionsService optionsService,
        IPageService pageService,
        IFolderWatcherService folderWatcherService,
        IMediaStatusChangingService mediaStatusChangingService,
        IHiddenMediaItemsService hiddenMediaItemsService,
        IActiveMediaItemsService activeMediaItemsService,
        IFrozenVideosService frozenVideosService,
        IPdfOptionsService pdfOptionsService,
        ISnackbarService snackbarService,
        IDialogService dialogService,
        IDragAndDropService dragAndDropService,
        ICommandLineService commandLineService)
    {
        _mediaProviderService = mediaProviderService;
        _mediaStatusChangingService = mediaStatusChangingService;

        _hiddenMediaItemsService = hiddenMediaItemsService;
        _hiddenMediaItemsService.UnhideAllEvent += HandleUnhideAllEvent;

        _snackbarService = snackbarService;
        _dialogService = dialogService;
        _dragAndDropService = dragAndDropService;
        _commandLineService = commandLineService;

        _activeMediaItemsService = activeMediaItemsService;
        _frozenVideosService = frozenVideosService;
        _pdfOptionsService = pdfOptionsService;

        _thumbnailService = thumbnailService;
        _thumbnailService.ThumbnailsPurgedEvent += HandleThumbnailsPurgedEvent;

        _metaDataService = metaDataService;
        _databaseService = databaseService;

        _optionsService = optionsService;
        _optionsService.MediaFolderChangedEvent += HandleMediaFolderChangedEvent;
        _optionsService.AutoRotateChangedEvent += HandleAutoRotateChangedEvent;
        _optionsService.AllowVideoPauseChangedEvent += HandleAllowVideoPauseChangedEvent;
        _optionsService.AllowVideoPositionSeekingChangedEvent += HandleAllowVideoPositionSeekingChangedEvent;
        _optionsService.UseInternalMediaTitlesChangedEvent += HandleUseInternalMediaTitlesChangedEvent;
        _optionsService.ShowMediaItemCommandPanelChangedEvent += HandleShowMediaItemCommandPanelChangedEvent;
        _optionsService.AllowMirrorChangedEvent += HandleAllowMirrorChangedEvent;
        _optionsService.ShowFreezeCommandChangedEvent += HandleShowFreezeCommandChangedEvent;
        _optionsService.ShowMediaItemCountBadgeChangedEvent += HandleShowMediaItemCountBadgeChangedEvent;
        _optionsService.OperatingDateChangedEvent += HandleOperatingDateChangedEvent;
        _optionsService.MaxItemCountChangedEvent += HandleMaxItemCountChangedEvent;
        _optionsService.RenderingMethodChangedEvent += HandleRenderingMethodChangedEvent;
        _optionsService.SortModeChangedEvent += HandleSortModeChangedEvent;
        _optionsService.ShowSortModeToggleButtonChangedEvent += HandleShowSortModeToggleButtonChangedEvent;
        _optionsService.ShowMediaListMenuChangedEvent += HandleShowMediaListMenuChangedEvent;
        _optionsService.ShowPlayedIndicatorsChangedEvent += HandleShowPlayedIndicatorsChangedEvent;
        _optionsService.VolumeChangedEvent += HandleVolumeChangedEvent;
        _optionsService.ShowVolumeControlChangedEvent += HandleShowVolumeControlChangedEvent;
        _currentVolume = _optionsService.Volume;
        if (_currentVolume > 0)
        {
            _restoreVolume = _currentVolume;
        }

        _optionsService.PermanentBackdropChangedEvent += async (_, _) => await HandlePermanentBackdropChangedEvent();
        _optionsService.IncludeBlankScreenItemChangedEvent += async (_, _) => await HandleIncludeBlankScreenItemChangedEvent();

        folderWatcherService.ChangesFoundEvent += HandleFileChangesFoundEvent;

        _pageService = pageService;
        _pageService.MediaChangeEvent += HandleMediaChangeEvent;
        _pageService.SlideTransitionEvent += HandleSlideTransitionEvent;
        _pageService.MediaMonitorChangedEvent += HandleMediaMonitorChangedEvent;
        _pageService.MediaPositionChangedEvent += HandleMediaPositionChangedEvent;
        _pageService.MediaNearEndEvent += async (_, e) => await HandleMediaNearEndEvent(e);
        _pageService.NavigationEvent += HandleNavigationEvent;
        _pageService.WebStatusEvent += HandleWebStatusEvent;

        InitCommands();

        LaunchThumbnailQueueConsumer();

        WeakReferenceMessenger.Default.Register<ShutDownMessage>(this, OnShutDown);
        WeakReferenceMessenger.Default.Register<SubtitleFileMessage>(this, OnSubtitleFileActivity);
        WeakReferenceMessenger.Default.Register<ThemeChangedMessage>(this, OnThemeChanged);
        WeakReferenceMessenger.Default.Register<ExternalDropCompletedMessage>(this, OnExternalDropCompleted);
        WeakReferenceMessenger.Default.Register<ResetManualOrderMessage>(this, (recipient, message) =>
            message.Reply(((OperatorViewModel)recipient).ResetManualOrderAsync()));

        MediaItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(MediaItemCountText));
            OnPropertyChanged(nameof(IsMediaItemCountAtMax));
            OnPropertyChanged(nameof(IsMediaItemCountVisible));
        };
    }

    public ObservableCollectionEx<MediaItem> MediaItems { get; } = [];

#pragma warning disable CA1863
    public string MediaItemCountText => string.Format(
        CultureInfo.CurrentCulture,
        Properties.Resources.MEDIA_ITEM_COUNT,
        MediaItems.Count,
        _optionsService.MaxItemCount);
#pragma warning restore CA1863

    public bool IsMediaItemCountAtMax => MediaItems.Count >= _optionsService.MaxItemCount;

    public bool IsMediaItemCountVisible => _optionsService.ShowMediaItemCountBadge && MediaItems.Count > 0;

    public AsyncRelayCommand<Guid?> MediaControlCommand1 { get; private set; } = null!;

    public AsyncRelayCommand<Guid?> MediaControlPauseCommand { get; private set; } = null!;

    public RelayCommand<Guid?> HideMediaItemCommand { get; private set; } = null!;

    public RelayCommand<Guid?> DeleteMediaItemCommand { get; private set; } = null!;

    public RelayCommand<Guid?> OpenCommandPanelCommand { get; private set; } = null!;

    public RelayCommand<Guid?> CloseCommandPanelCommand { get; private set; } = null!;

    public RelayCommand<Guid?> FreezeVideoCommand { get; private set; } = null!;

    public RelayCommand<Guid?> PreviousSlideCommand { get; private set; } = null!;

    public RelayCommand<Guid?> NextSlideCommand { get; private set; } = null!;

    public RelayCommand<Guid?> EnterStartOffsetEditModeCommand { get; private set; } = null!;

    public RelayCommand ToggleMuteCommand { get; private set; } = null!;

    public RelayCommand AddFilesCommand { get; private set; } = null!;

    public RelayCommand RefreshCommand { get; private set; } = null!;

    public RelayCommand<string?> SelectRecentFolderCommand { get; private set; } = null!;

    public RelayCommand OpenMediaFolderCommand { get; private set; } = null!;

    public RelayCommand HideAllCommand { get; private set; } = null!;

    public RelayCommand UnhideAllCommand { get; private set; } = null!;

    public AsyncRelayCommand DeleteHiddenCommand { get; private set; } = null!;

    public AsyncRelayCommand DeleteAllCommand { get; private set; } = null!;

    public RelayCommand ResetPlayedCommand { get; private set; } = null!;

    public RelayCommand<Guid?> ClearPlayedCommand { get; private set; } = null!;

    public bool ShowPlayedIndicators => _optionsService.ShowPlayedIndicators;

    public bool HasPlayedItems => MediaItems.Any(x => x.IsPlayed);

    public bool IsResetPlayedButtonVisible => ShowPlayedIndicators && HasPlayedItems;

    /// <summary>
    /// Gets a value indicating whether the media list menu (top of the Operator page) is shown (option, default off).
    /// </summary>
    public bool ShowMediaListMenu => _optionsService.ShowMediaListMenu;

    /// <summary>
    /// Gets a value indicating whether the media list menu offers "Recent folders". Not when the media folder is
    /// fixed on the command line, or when Settings are disabled (changing folder is a settings change).
    /// </summary>
    public bool ShowRecentFolders => !_optionsService.IsCommandLineMediaFolderSpecified() && !_commandLineService.NoSettings;

    public IReadOnlyList<RecentFolderMenuItem> RecentMediaFolders =>
        _optionsService.RecentlyUsedMediaFolders
            .Select(x => new RecentFolderMenuItem(
                x,
                string.Equals(x, _optionsService.MediaFolder, StringComparison.OrdinalIgnoreCase),
                SelectRecentFolderCommand))
            .ToArray();

    public int Volume
    {
        get => _optionsService.Volume;
        set => _optionsService.Volume = value;
    }

    /// <summary>
    /// Gets a value indicating whether the volume is muted. Mute is simply Volume == 0, so it is
    /// persisted in the options and reported as 0 by the remote API.
    /// </summary>
    public bool IsMuted => Volume <= 0;

    /// <summary>
    /// Gets a value indicating whether the toolbar volume button is shown (option, default off).
    /// </summary>
    public bool ShowVolumeControl => _optionsService.ShowVolumeControl;

    /// <summary>
    /// Gets the level shown next to the slider in the volume popup: e.g. "65%", "0%" when muted (the tooltip says "Muted").
    /// </summary>
    public string VolumeLabel => GetVolumeLabel(Volume);

    public PackIconKind VolumeIconKind => GetVolumeIconKind(Volume);

    public string VolumeToolTip => GetVolumeToolTip(Volume);

    public string MuteButtonName => IsMuted ? Properties.Resources.VOLUME_UNMUTE : Properties.Resources.VOLUME_MUTE;

    public string MuteButtonToolTip =>
        VolumeToolTip + Environment.NewLine + (IsMuted
            ? FormatPercent(Properties.Resources.VOLUME_CLICK_TO_UNMUTE, RestoreVolume)
            : Properties.Resources.VOLUME_CLICK_TO_MUTE);

    public bool ShowSortModeToggleButton => _optionsService.ShowSortModeToggleButton;

    public bool IsManualSortMode
    {
        get => _optionsService.SortMode == MediaSortMode.Manual;
        set
        {
            if (value != IsManualSortMode)
            {
                _optionsService.SortMode = value ? MediaSortMode.Manual : MediaSortMode.Auto;
                _snackbarService.EnqueueReplacingCurrent(value
                    ? Properties.Resources.SORT_MODE_MANUAL_MESSAGE
                    : Properties.Resources.SORT_MODE_AUTO_MESSAGE);
            }
        }
    }

    public void MoveMediaItem(MediaItem sourceItem, MediaItem targetItem)
    {
        if (!IsManualSortMode || IsResettingCurrentManualOrder() || sourceItem.IsBlankScreen || targetItem.IsBlankScreen)
        {
            return;
        }

        var sourceIndex = MediaItems.IndexOf(sourceItem);
        var targetIndex = MediaItems.IndexOf(targetItem);

        if (sourceIndex < 0 || targetIndex < 0 || sourceIndex == targetIndex)
        {
            return;
        }

        var blankIndex = GetBlankScreenIndex();
        targetIndex = AdjustIndexForLeadingBlankScreen(targetIndex, blankIndex);

        if (sourceIndex == targetIndex)
        {
            return;
        }

        MediaItems.Move(sourceIndex, targetIndex);

        EnsureBlankScreenIsFirst();
        PersistManualOrderForCurrentFolder();
    }

    public int ThumbnailColWidth
    {
        get => _thumbnailColWidth;
        set => SetProperty(ref _thumbnailColWidth, value);
    }

    /// <summary>
    /// Gets the level that the mute button restores when unmuting (in memory only; not persisted).
    /// </summary>
    internal int RestoreVolume => _restoreVolume > 0 ? _restoreVolume : DefaultRestoreVolume;

    /// <summary>
    /// Gets or sets the clock used to decide when a volume level has settled (replaceable in tests).
    /// </summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public void Dispose()
    {
        _optionsService.SortModeChangedEvent -= HandleSortModeChangedEvent;
        _optionsService.ShowSortModeToggleButtonChangedEvent -= HandleShowSortModeToggleButtonChangedEvent;
        _optionsService.ShowMediaListMenuChangedEvent -= HandleShowMediaListMenuChangedEvent;
        _optionsService.ShowPlayedIndicatorsChangedEvent -= HandleShowPlayedIndicatorsChangedEvent;
        _optionsService.VolumeChangedEvent -= HandleVolumeChangedEvent;
        _optionsService.ShowVolumeControlChangedEvent -= HandleShowVolumeControlChangedEvent;
        if (_sortModeTimer != null)
        {
            _sortModeTimer.Stop();
            _sortModeTimer.Tick -= HandleSortModeTimerTick;
        }

        WeakReferenceMessenger.Default.Unregister<ResetManualOrderMessage>(this);
        _metaDataCancellationTokenSource.Dispose();
    }

    public void TriggerStartupLoad()
    {
        if (_startupLoadDone)
        {
            return;
        }

        _startupLoadDone = true;
        LoadMediaItems();
    }

    internal static PackIconKind GetVolumeIconKind(int volume) => volume switch
    {
        <= 0 => PackIconKind.VolumeOff,
        < 34 => PackIconKind.VolumeLow,
        < 67 => PackIconKind.VolumeMedium,
        _ => PackIconKind.VolumeHigh,
    };

    internal static string GetVolumeLabel(int volume) =>
        FormatPercent(Properties.Resources.VOLUME_PERCENT_SHORT, Math.Clamp(volume, 0, 100));

    internal static string GetVolumeToolTip(int volume)
    {
        if (volume <= 0)
        {
            return Properties.Resources.VOLUME_MUTED;
        }

        return FormatPercent(Properties.Resources.VOLUME_PERCENT, volume);
    }

    internal void SortMediaItems()
    {
        if (IsResettingCurrentManualOrder())
        {
            return;
        }

        if (_optionsService.SortMode == MediaSortMode.Manual)
        {
            SortMediaItemsManual();
            return;
        }

        SortMediaItemsAuto();
    }

    /// <summary>
    /// Called when the media list menu is about to open, so that item enabled states and the
    /// recent folders list reflect the current state of the media list.
    /// </summary>
    internal void RefreshMediaListMenu()
    {
        OnPropertyChanged(nameof(ShowRecentFolders));
        OnPropertyChanged(nameof(RecentMediaFolders));

        AddFilesCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
        SelectRecentFolderCommand.NotifyCanExecuteChanged();
        OpenMediaFolderCommand.NotifyCanExecuteChanged();
        HideAllCommand.NotifyCanExecuteChanged();
        UnhideAllCommand.NotifyCanExecuteChanged();
        DeleteHiddenCommand.NotifyCanExecuteChanged();
        DeleteAllCommand.NotifyCanExecuteChanged();
        ResetPlayedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Gets the items that "Hide all" hides: visible file-based items that are not currently being shown.
    /// </summary>
    internal List<MediaItem> GetHideableItems() =>
        MediaItems
            .Where(x => x.FilePath != null && !x.IsBlankScreen && x.IsVisible && !x.IsMediaActive && !x.IsMediaChanging)
            .ToList();

    /// <summary>
    /// Gets the items that "Delete all" (or "Delete hidden items") sends to the Recycle Bin. Items currently
    /// being shown are never included.
    /// </summary>
    internal List<MediaItem> GetDeletableItems(bool hiddenOnly) =>
        MediaItems
            .Where(x => x.FilePath != null && !x.IsBlankScreen && !x.IsMediaActive && !x.IsMediaChanging &&
                        (!hiddenOnly || !x.IsVisible))
            .ToList();

    internal void QueueExternalDrop(ExternalDropCompletedMessage message) =>
        _pendingExternalDrops.Add(message);

    internal ExternalDropCompletedMessage[] SnapshotExternalDrops() => _pendingExternalDrops.ToArray();

    internal void ApplyExternalDrops(IReadOnlyList<ExternalDropCompletedMessage> completedDrops)
    {
        var movedItems = false;
        foreach (var drop in completedDrops)
        {
            if (_pendingExternalDrops.Contains(drop) && IsManualSortMode && !IsResettingCurrentManualOrder() &&
                string.Equals(drop.MediaFolder, _optionsService.MediaFolder, StringComparison.OrdinalIgnoreCase))
            {
                movedItems |= InsertExternalDropItems(drop);
            }

            // Only consume operations known to be complete before this refresh
            // began. Any completion during enumeration needs the next refresh.
            _pendingExternalDrops.Remove(drop);
        }

        if (movedItems)
        {
            PersistManualOrderForCurrentFolder();
        }
    }

    private void ToggleMute()
    {
        var volume = Volume;
        if (volume > 0)
        {
            _restoreVolume = volume;
            Volume = 0;
        }
        else
        {
            Volume = RestoreVolume;
        }
    }

    private void HandleVolumeChangedEvent(object? sender, EventArgs e)
    {
        // Raised for every change (slider, mute button, remote API). The level before this change
        // becomes the unmute level if it had been held long enough to be a deliberate setting.
        var now = UtcNow();
        if (_currentVolume > 0 && now - _volumeChangedUtc >= SettledVolumeTime)
        {
            _restoreVolume = _currentVolume;
        }

        _currentVolume = _optionsService.Volume;
        _volumeChangedUtc = now;

        OnPropertyChanged(nameof(Volume));
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(VolumeLabel));
        OnPropertyChanged(nameof(VolumeIconKind));
        OnPropertyChanged(nameof(VolumeToolTip));
        OnPropertyChanged(nameof(MuteButtonName));
        OnPropertyChanged(nameof(MuteButtonToolTip));
    }

    private void HandleMaxItemCountChangedEvent(object? sender, EventArgs e)
    {
        _pendingLoadMediaItems = true;
        OnPropertyChanged(nameof(MediaItemCountText));
        OnPropertyChanged(nameof(IsMediaItemCountAtMax));
    }

    private void HandleShowMediaItemCountBadgeChangedEvent(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsMediaItemCountVisible));
    }

    private void HandleNavigationEvent(object? sender, NavigationEventArgs e)
    {
        if (e.PageName == null || !e.PageName.Equals(_pageService.OperatorPageName, StringComparison.Ordinal))
        {
            return;
        }

        if (!_pendingLoadMediaItems)
        {
            return;
        }

        _pendingLoadMediaItems = false;
        LoadMediaItems();
    }

    private void HandleOperatingDateChangedEvent(object? sender, EventArgs e) =>
        _pendingLoadMediaItems = true;

    private void HandleShowSortModeToggleButtonChangedEvent(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(ShowSortModeToggleButton));

    private void HandleShowMediaListMenuChangedEvent(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(ShowMediaListMenu));

    private void HandleShowPlayedIndicatorsChangedEvent(object? sender, EventArgs e)
    {
        var show = _optionsService.ShowPlayedIndicators;

        foreach (var item in MediaItems)
        {
            item.ShowPlayedIndicator = show;
        }

        OnPropertyChanged(nameof(ShowPlayedIndicators));
        OnPlayedItemsChanged();
    }

    private void HandleSortModeChangedEvent(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsManualSortMode));
        if (_sortModeTimer == null)
        {
            // The action toggle flips for 200 ms. Allow it to finish before
            // collection changes and layout work, and coalesce rapid toggles.
            _sortModeTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(250),
            };
            _sortModeTimer.Tick += HandleSortModeTimerTick;
        }

        _sortModeTimer.Stop();
        _sortModeTimer.Start();
    }

    private void HandleSortModeTimerTick(object? sender, EventArgs e)
    {
        _sortModeTimer?.Stop();
        try
        {
            // Changing sort mode only changes order; it does not require a
            // folder scan or reinitialization of the media items.
            using (new ObservableCollectionSuppression<MediaItem>(MediaItems))
            {
                SortMediaItems();
            }
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Sorting media items");
            Log.Logger.Error(ex, "Error sorting media items");
        }
    }

    private void HandleUnhideAllEvent(object? sender, EventArgs e)
    {
        using (new ObservableCollectionSuppression<MediaItem>(MediaItems))
        {
            foreach (var item in MediaItems)
            {
                item.IsVisible = true;
            }
        }
    }

    private void HandleShowMediaItemCommandPanelChangedEvent(object? sender, EventArgs e)
    {
        var visible = _optionsService.ShowMediaItemCommandPanel;
        using (new ObservableCollectionSuppression<MediaItem>(MediaItems))
        {
            foreach (var item in MediaItems)
            {
                item.CommandPanelVisible = visible;
            }
        }
    }

    private void HandleShowVolumeControlChangedEvent(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(ShowVolumeControl));

    private void HandleShowFreezeCommandChangedEvent(object? sender, EventArgs e)
    {
        var allow = _optionsService.ShowFreezeCommand;

        foreach (var item in MediaItems)
        {
            item.AllowFreezeCommand = allow;
        }
    }

    private async Task HandleIncludeBlankScreenItemChangedEvent()
    {
        if (!_optionsService.IncludeBlankScreenItem)
        {
            await RemoveBlankScreenItem();
        }

        _pendingLoadMediaItems = true;
    }

    private async Task HandlePermanentBackdropChangedEvent()
    {
        if (_optionsService.PermanentBackdrop)
        {
            await RemoveBlankScreenItem();
        }

        _pendingLoadMediaItems = true;
    }

    private async Task RemoveBlankScreenItem()
    {
        // before removing the blank screen item, hide it if showing.
        var blankScreenItem = GetActiveBlankScreenItem();
        if (blankScreenItem != null)
        {
            await _pageService.StopMediaAsync(blankScreenItem);
        }
    }

    private MediaItem? GetActiveBlankScreenItem()
    {
        var items = GetCurrentMediaItems();
        return items?.SingleOrDefault(x => x.IsBlankScreen && x.IsMediaActive);
    }

    private MediaItem? GetActiveWebItem()
    {
        var items = GetCurrentMediaItems();
        return items?.SingleOrDefault(x => x.IsWeb && x.IsMediaActive);
    }

    private void HandleUseInternalMediaTitlesChangedEvent(object? sender, EventArgs e)
    {
        foreach (var item in MediaItems)
        {
            item.Title = null;
        }

        FillThumbnailsAndMetaData();

        _pendingLoadMediaItems = true;
    }

    private void HandleAllowVideoPositionSeekingChangedEvent(object? sender, EventArgs e)
    {
        foreach (var item in MediaItems)
        {
            item.AllowPositionSeeking = _optionsService.AllowVideoPositionSeeking;
        }
    }

    private void HandleAllowVideoPauseChangedEvent(object? sender, EventArgs e)
    {
        foreach (var item in MediaItems)
        {
            item.AllowPause = _optionsService.AllowVideoPause;
        }
    }

    private async Task HandleMediaNearEndEvent(MediaNearEndEventArgs e)
    {
        var item = GetMediaItem(e.MediaItemId);
        if (item != null && item.PauseOnLastFrame)
        {
            await MediaPauseControl(item.Id);
        }
    }

    private void HandleMediaPositionChangedEvent(object? sender, OnlyMPositionChangedEventArgs e)
    {
        var item = GetMediaItem(e.MediaItemId);
        if (item != null && !item.IsPaused)
        {
            item.PlaybackPositionDeciseconds = (int)(e.Position.TotalMilliseconds / 100);
        }
    }

    private void OnShutDown(object? sender, ShutDownMessage message) =>
        // cancel the thumbnail consumer thread.
        _metaDataCancellationTokenSource.Cancel();

    private void OnThemeChanged(object? sender, ThemeChangedMessage message)
    {
        foreach (var item in MediaItems)
        {
            item.RefreshThemeDependentProperties();
        }
    }

    private void OnExternalDropCompleted(object? sender, ExternalDropCompletedMessage message)
    {
        // Copy completion is reported from a worker thread.
        _ = Application.Current.Dispatcher.BeginInvoke(new Action(() =>
        {
            QueueExternalDrop(message);
            LoadMediaItems();
        }));
    }

    private void LaunchThumbnailQueueConsumer()
    {
        _metaDataConsumer = new MetaDataQueueConsumer(
            _thumbnailService,
            _metaDataService,
            _optionsService,
            _metaDataProducer,
            App.FMpegFolderName,
            _optionsService.MetaDataParallelism,
            _metaDataCancellationTokenSource.Token);

        _metaDataConsumer.ItemCompletedEvent += HandleItemCompletedEvent;

        _metaDataConsumer.Execute();
    }

    private async void HandleItemCompletedEvent(object? sender, ItemMetaDataPopulatedEventArgs e)
    {
        try
        {
            var item = e.MediaItem;
            if (item == null)
            {
                return;
            }

            if (_optionsService.AutoRotateImages)
            {
                await AutoRotateImageIfRequiredAsync(item);
            }
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Rotating image");
            Log.Logger.Error(ex, "Auto rotation of images");
        }
    }

    private void HandleFileChangesFoundEvent(object? sender, EventArgs e)
    {
        _reloadRequestedFromFileChanges = true;
        _ = Application.Current.Dispatcher.BeginInvoke(new Action(LoadMediaItems));
    }

    private void HandleMediaMonitorChangedEvent(object? sender, MonitorChangedEventArgs e) =>
        ChangePlayButtonEnabledStatus();

    private void ChangePlayButtonEnabledStatus()
    {
        var monitorSpecified = _optionsService.IsMediaMonitorSpecified || _optionsService.MediaWindowed;
        var videoOrAudioIsActive = VideoOrAudioIsActive();
        var videoIsActive = VideoIsActive();
        var rollingSlideshowIsActive = RollingSlideshowIsActive();
        var webIsActive = WebIsActive();
        var anyChanging = _mediaStatusChangingService.IsMediaStatusChanging();

        foreach (var item in MediaItems)
        {
            switch (item.MediaType?.Classification)
            {
                case MediaClassification.Image:
                    // cannot show an image if video or rolling slideshow or web page is playing.
                    item.IsPlayButtonEnabled =
                        !anyChanging &&
                        monitorSpecified &&
                        !videoIsActive &&
                        !rollingSlideshowIsActive &&
                        !webIsActive;
                    break;

                case MediaClassification.Audio:
                    // cannot start audio if another video or audio is playing.
                    item.IsPlayButtonEnabled = !anyChanging && !videoOrAudioIsActive;
                    break;

                case MediaClassification.Video:
                    // cannot play a video if another video or audio or rolling slideshow or web page is playing.
                    item.IsPlayButtonEnabled =
                        !anyChanging &&
                        monitorSpecified &&
                        !videoOrAudioIsActive &&
                        !rollingSlideshowIsActive &&
                        !webIsActive;
                    break;

                case MediaClassification.Slideshow:
                    // cannot play a slideshow if video or rolling slideshow or web page is playing.
                    item.IsPlayButtonEnabled =
                        !anyChanging &&
                        monitorSpecified &&
                        !videoIsActive &&
                        !rollingSlideshowIsActive &&
                        !webIsActive;
                    break;

                case MediaClassification.Web:
                    // cannot launch a web page if video or rolling slideshow or web page is playing.
                    item.IsPlayButtonEnabled =
                        !anyChanging &&
                        monitorSpecified &&
                        !videoIsActive &&
                        !rollingSlideshowIsActive &&
                        !webIsActive;
                    break;

                default:
                    item.IsPlayButtonEnabled = false;
                    break;
            }
        }
    }

    private void HandleSlideTransitionEvent(object? sender, SlideTransitionEventArgs e)
    {
        Log.Debug("HandleSlideTransitionEvent (id = {MediaItemId}, change = {Transition})", e.MediaItemId, e.Transition);

        var mediaItem = GetMediaItem(e.MediaItemId);
        if (mediaItem == null)
        {
            return;
        }

        switch (e.Transition)
        {
            case SlideTransition.Started:
                mediaItem.IsMediaChanging = true;
                _mediaStatusChangingService.AddChangingItem(e.MediaItemId);
                break;

            case SlideTransition.Finished:
                mediaItem.IsMediaChanging = false;
                mediaItem.CurrentSlideshowIndex = e.NewSlideIndex;
                _mediaStatusChangingService.RemoveChangingItem(e.MediaItemId);
                break;
        }

        ChangePlayButtonEnabledStatus();
    }

    private void HandleMediaChangeEvent(object? sender, MediaEventArgs e)
    {
        Log.Debug("HandleMediaChangeEvent (id = {MediaItemId}, change = {Change})", e.MediaItemId, e.Change);

        var mediaItem = GetMediaItem(e.MediaItemId);
        if (mediaItem == null)
        {
            return;
        }

        Log.Debug("Title={Title}", mediaItem.Title ?? "untitled");

        switch (e.Change)
        {
            case MediaChange.Starting:
                mediaItem.IsStopPending = false;
                mediaItem.IsMediaActive = true;
                mediaItem.IsMediaChanging = true;
                _mediaStatusChangingService.AddChangingItem(mediaItem.Id);
                break;

            case MediaChange.Stopping:
                mediaItem.IsMediaActive = false;
                mediaItem.IsPaused = false;
                mediaItem.IsMediaChanging = true;
                _mediaStatusChangingService.AddChangingItem(mediaItem.Id);
                break;

            case MediaChange.Started:
                mediaItem.IsMediaActive = true;
                mediaItem.IsMediaChanging = false;
                mediaItem.IsPaused = false;
                _mediaStatusChangingService.RemoveChangingItem(mediaItem.Id);
                MarkAsPlayed(mediaItem);
                break;

            case MediaChange.Stopped:
                mediaItem.IsStopPending = false;
                mediaItem.IsMediaActive = false;
                mediaItem.IsMediaChanging = false;
                mediaItem.PlaybackPositionDeciseconds = 0;
                _mediaStatusChangingService.RemoveChangingItem(mediaItem.Id);
                break;

            case MediaChange.Paused:
                mediaItem.IsPaused = true;
                break;
        }

        ChangePlayButtonEnabledStatus();
    }

    private void InitCommands()
    {
        MediaControlCommand1 = new AsyncRelayCommand<Guid?>(MediaControl1);

        MediaControlPauseCommand = new AsyncRelayCommand<Guid?>(MediaPauseControl);

        HideMediaItemCommand = new RelayCommand<Guid?>(HideMediaItem);

        DeleteMediaItemCommand = new RelayCommand<Guid?>(DeleteMediaItem);

        OpenCommandPanelCommand = new RelayCommand<Guid?>(OpenCommandPanel);

        CloseCommandPanelCommand = new RelayCommand<Guid?>(CloseCommandPanel);

        FreezeVideoCommand = new RelayCommand<Guid?>(FreezeVideoOnLastFrame);

        PreviousSlideCommand = new RelayCommand<Guid?>(GotoPreviousSlide);

        NextSlideCommand = new RelayCommand<Guid?>(GotoNextSlide);

        EnterStartOffsetEditModeCommand = new RelayCommand<Guid?>(EnterStartOffsetEditMode);

        ToggleMuteCommand = new RelayCommand(ToggleMute);

        AddFilesCommand = new RelayCommand(AddFiles, IsMediaFolderAvailable);
        RefreshCommand = new RelayCommand(LoadMediaItems, IsMediaFolderAvailable);
        SelectRecentFolderCommand = new RelayCommand<string?>(SelectRecentFolder, CanSelectRecentFolder);
        OpenMediaFolderCommand = new RelayCommand(OpenMediaFolder, CanOpenMediaFolder);
        HideAllCommand = new RelayCommand(HideAll, () => GetHideableItems().Count > 0);
        UnhideAllCommand = new RelayCommand(_hiddenMediaItemsService.UnhideAllMediaItems, _hiddenMediaItemsService.SomeHiddenMediaItems);
        DeleteHiddenCommand = new AsyncRelayCommand(DeleteHiddenAsync, () => GetDeletableItems(hiddenOnly: true).Count > 0);
        DeleteAllCommand = new AsyncRelayCommand(DeleteAllAsync, () => GetDeletableItems(hiddenOnly: false).Count > 0);
        ResetPlayedCommand = new RelayCommand(ResetPlayed, () => HasPlayedItems);
        ClearPlayedCommand = new RelayCommand<Guid?>(ClearPlayed);
    }

    private void MarkAsPlayed(MediaItem mediaItem)
    {
        if (mediaItem.IsBlankScreen || mediaItem.FilePath == null || mediaItem.IsPlayed)
        {
            return;
        }

        _playedItemPaths.Add(mediaItem.FilePath);
        mediaItem.IsPlayed = true;
        OnPlayedItemsChanged();
    }

    private void ClearPlayed(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        if (mediaItem == null || !mediaItem.IsPlayed)
        {
            return;
        }

        if (mediaItem.FilePath != null)
        {
            _playedItemPaths.Remove(mediaItem.FilePath);
        }

        mediaItem.IsPlayed = false;
        OnPlayedItemsChanged();
    }

    private void ResetPlayed()
    {
        _playedItemPaths.Clear();

        foreach (var item in MediaItems)
        {
            item.IsPlayed = false;
        }

        OnPlayedItemsChanged();
    }

    private void ApplyPlayedFlags()
    {
        foreach (var item in MediaItems)
        {
            item.IsPlayed = !item.IsBlankScreen && item.FilePath != null && _playedItemPaths.Contains(item.FilePath);
        }

        OnPlayedItemsChanged();
    }

    private void OnPlayedItemsChanged()
    {
        OnPropertyChanged(nameof(HasPlayedItems));
        OnPropertyChanged(nameof(IsResetPlayedButtonVisible));
        ResetPlayedCommand.NotifyCanExecuteChanged();
    }

    private async Task ResetManualOrderAsync()
    {
        if (!IsManualSortMode || string.IsNullOrWhiteSpace(_optionsService.MediaFolder) || _manualOrderResetScope != null)
        {
            return;
        }

        var scopeKey = _optionsService.MediaFolder.Trim();
        _manualOrderResetScope = scopeKey;
        // Invalidate drop snapshots from refreshes already in progress too.
        _pendingExternalDrops.RemoveAll(drop => string.Equals(drop.MediaFolder.Trim(), scopeKey, StringComparison.OrdinalIgnoreCase));
        try
        {
            // Queue the deletion after earlier saves, and before any later saves.
            // An empty set clears this folder's entire order, including other dates.
            await QueueManualOrderChange(() => _databaseService.RemoveMissingMediaOrderItems(scopeKey, []));

            if (IsResettingCurrentManualOrder())
            {
                using (new ObservableCollectionSuppression<MediaItem>(MediaItems))
                {
                    SortMediaItemsAuto();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not reset manual media order");
            _snackbarService.EnqueueWithOk(Properties.Resources.RESET_MANUAL_ORDER_ERROR, Properties.Resources.OK);
        }
        finally
        {
            _manualOrderResetScope = null;
        }
    }

    private bool IsResettingCurrentManualOrder() => _manualOrderResetScope != null &&
        string.Equals(_manualOrderResetScope, _optionsService.MediaFolder.Trim(), StringComparison.OrdinalIgnoreCase);

    // Exceptions handled
    private async void EnterStartOffsetEditMode(Guid? mediaItemId)
    {
        try
        {
            await InternalEnterStartOffsetEditMode(mediaItemId);
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Editing start offset");
            Log.Logger.Error(ex, "Could not enter StartOffset mode");
        }
    }

    private async Task InternalEnterStartOffsetEditMode(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        if (mediaItem?.FilePath != null && (!mediaItem.IsMediaActive || mediaItem.IsPaused))
        {
            var maxStartTimeSeconds = (int)((double)mediaItem.DurationDeciseconds / 10);

            var start = await _dialogService.GetStartOffsetAsync(
                Path.GetFileName(mediaItem.FilePath),
                maxStartTimeSeconds);

            if (start != null)
            {
                var deciSecs = (int)(start.Value.TotalSeconds * 10);
                if (deciSecs < mediaItem.DurationDeciseconds)
                {
                    mediaItem.PlaybackPositionDeciseconds = deciSecs;
                }
            }
        }
    }

    private void FreezeVideoOnLastFrame(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        if (mediaItem?.FilePath == null)
        {
            return;
        }

        Debug.Assert(
            mediaItem.MediaType?.Classification == MediaClassification.Video,
            "mediaItem.MediaType.Classification == MediaClassification.Video");

        if (mediaItem.PauseOnLastFrame)
        {
            _frozenVideosService.Add(mediaItem.FilePath);
        }
        else
        {
            _frozenVideosService.Remove(mediaItem.FilePath);
        }
    }

    private void CloseCommandPanel(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        if (mediaItem != null)
        {
            SavePdfOptions(mediaItem);
            mediaItem.IsCommandPanelOpen = false;
        }
    }

    private void SavePdfOptions(MediaItem mediaItem)
    {
        if (mediaItem.FilePath == null)
        {
            return;
        }

        _pdfOptionsService.Add(
            mediaItem.FilePath,
            new PdfOptions
            {
                PageNumber = Convert.ToInt32(mediaItem.ChosenPdfPage, CultureInfo.InvariantCulture),
                Style = mediaItem.ChosenPdfViewStyle,
            });
    }

    private void OpenCommandPanel(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        mediaItem?.IsCommandPanelOpen = true;
    }

    private void GotoPreviousSlide(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        if (_mediaStatusChangingService.IsMediaStatusChanging())
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        if (mediaItem != null && !mediaItem.IsMediaChanging)
        {
            mediaItem.CurrentSlideshowIndex = _pageService.GotoPreviousSlide();
        }
    }

    private void GotoNextSlide(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        if (_mediaStatusChangingService.IsMediaStatusChanging())
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        if (mediaItem != null && !mediaItem.IsMediaChanging)
        {
            mediaItem.CurrentSlideshowIndex = _pageService.GotoNextSlide();
        }
    }

    private void HideMediaItem(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        if (mediaItem?.FilePath == null)
        {
            return;
        }

        mediaItem.IsCommandPanelOpen = false;

        Task.Delay(400).ContinueWith(_ =>
        {
            mediaItem.IsVisible = false;
            _hiddenMediaItemsService.Add(mediaItem.FilePath);
        });
    }

    private void DeleteMediaItem(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        var mediaItem = GetMediaItem(mediaItemId.Value);
        if (mediaItem?.FilePath == null)
        {
            return;
        }

        if (RecycleMediaFile(mediaItem.FilePath, mediaItem.IsVideo, GetVideoFileExtensions()))
        {
            mediaItem.IsCommandPanelOpen = false;
        }
        else
        {
            _snackbarService.EnqueueWithOk(Properties.Resources.CANNOT_DELETE_FILE, Properties.Resources.OK);
        }
    }

    /// <summary>
    /// Sends a media file to the Recycle Bin. For a video, its generated subtitle (.srt) file goes too, unless
    /// another video in the folder still uses it. A failure to remove the subtitle file is only logged.
    /// </summary>
    private static bool RecycleMediaFile(string path, bool isVideo, IReadOnlyCollection<string> videoExtensions)
    {
        if (!FileUtils.SafeRecycleFile(path))
        {
            return false;
        }

        if (isVideo)
        {
            var srtFile = FileUtils.GetOrphanedSubtitleFilePath(path, videoExtensions);
            if (srtFile != null)
            {
                FileUtils.SafeRecycleFile(srtFile);
            }
        }

        return true;
    }

    private string[] GetVideoFileExtensions() =>
        _mediaProviderService.GetSupportedMediaTypes()
            .Where(x => x.Classification == MediaClassification.Video && !string.IsNullOrEmpty(x.FileExtension))
            .Select(x => x.FileExtension!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private bool IsMediaFolderAvailable() => Directory.Exists(_optionsService.MediaFolder);

    private bool CanOpenMediaFolder() => !_commandLineService.NoFolder && IsMediaFolderAvailable();

    private void OpenMediaFolder()
    {
        if (!CanOpenMediaFolder())
        {
            return;
        }

        var psi = new ProcessStartInfo
        {
            FileName = _optionsService.MediaFolder,
            UseShellExecute = true,
        };

        Process.Start(psi);
    }

    private void AddFiles()
    {
        if (!IsMediaFolderAvailable())
        {
            return;
        }

        var extensions = _mediaProviderService.GetSupportedMediaTypes()
            .Select(x => x.FileExtension)
            .Where(x => !string.IsNullOrEmpty(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(x => $"*{x}");

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Properties.Resources.ADD_FILES_TITLE,
            Multiselect = true,
            CheckFileExists = true,
            Filter = $"{Properties.Resources.MEDIA_FILES_FILTER}|{string.Join(';', extensions)}|{Properties.Resources.ALL_FILES_FILTER}|*.*",
        };

        if (dialog.ShowDialog() == true)
        {
            // unsupported files are ignored (and reported) by the copy, as with drag-and-drop.
            _dragAndDropService.AddFiles(dialog.FileNames);
        }
    }

    // the current folder stays enabled (it is shown ticked) - selecting it does nothing.
    private bool CanSelectRecentFolder(string? folder) =>
        ShowRecentFolders &&
        !string.IsNullOrEmpty(folder) &&
        !_activeMediaItemsService.Any() &&
        !_mediaStatusChangingService.IsMediaStatusChanging();

    private void SelectRecentFolder(string? folder)
    {
        if (folder == null ||
            !CanSelectRecentFolder(folder) ||
            string.Equals(folder, _optionsService.MediaFolder, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!Directory.Exists(folder))
        {
            _snackbarService.EnqueueWithOk(Properties.Resources.FOLDER_NOT_FOUND, Properties.Resources.OK);
            return;
        }

        _optionsService.MediaFolder = folder;

        // the folder changed event only flags a pending reload (applied when returning from
        // the Settings page). We are already on the Operator page, so load now.
        _pendingLoadMediaItems = false;
        LoadMediaItems();
    }

    private void HideAll()
    {
        var items = GetHideableItems();

        using (new ObservableCollectionSuppression<MediaItem>(MediaItems))
        {
            foreach (var item in items)
            {
                item.IsCommandPanelOpen = false;
                item.IsVisible = false;
                _hiddenMediaItemsService.Add(item.FilePath!);
            }
        }
    }

    private Task DeleteHiddenAsync() =>
        DeleteItemsAsync(hiddenOnly: true, Properties.Resources.CONFIRM_DELETE_HIDDEN);

    private Task DeleteAllAsync() =>
        DeleteItemsAsync(hiddenOnly: false, Properties.Resources.CONFIRM_DELETE_ALL);

    private async Task DeleteItemsAsync(bool hiddenOnly, string confirmMessageFormat)
    {
        try
        {
            var items = GetDeletableItems(hiddenOnly);
            if (items.Count == 0 || _dialogService.IsDialogVisible())
            {
                return;
            }

            var someActiveSkipped = MediaItems.Any(x =>
                x.FilePath != null && !x.IsBlankScreen && (x.IsMediaActive || x.IsMediaChanging) && (!hiddenOnly || !x.IsVisible));

            var confirmed = await _dialogService.ConfirmAsync(
                FormatCount(confirmMessageFormat, items.Count),
                someActiveSkipped ? Properties.Resources.CONFIRM_DELETE_ACTIVE_SKIPPED : null,
                Properties.Resources.DELETE);

            if (!confirmed)
            {
                return;
            }

            // media may have started while the dialog was open - re-check.
            var files = items
                .Where(x => !x.IsMediaActive && !x.IsMediaChanging)
                .Select(x => (Path: x.FilePath!, x.IsVideo))
                .ToArray();

            var videoExtensions = GetVideoFileExtensions();

            var deleted = await Task.Run(() => files
                .Where(x => RecycleMediaFile(x.Path, x.IsVideo, videoExtensions))
                .Select(x => x.Path)
                .ToArray());

            foreach (var path in deleted)
            {
                _hiddenMediaItemsService.Remove(path);
            }

            var failedCount = files.Length - deleted.Length;
            if (failedCount > 0)
            {
                _snackbarService.EnqueueWithOk(
                    FormatCount(Properties.Resources.SOME_FILES_NOT_DELETED, failedCount), Properties.Resources.OK);
            }
            else
            {
                _snackbarService.EnqueueReplacingCurrent(FormatCount(Properties.Resources.FILES_DELETED, deleted.Length));
            }

            // the folder watcher will also notice, but don't rely on it (e.g. network folders).
            LoadMediaItems();
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Deleting media items");
            Log.Logger.Error(ex, "Error deleting media items");
        }
    }

#pragma warning disable CA1863
    private static string FormatCount(string format, int count) =>
        string.Format(CultureInfo.CurrentCulture, format, count);
#pragma warning restore CA1863

    private bool IsVideoOrAudio(MediaItem mediaItem) =>
        mediaItem.MediaType?.Classification == MediaClassification.Audio ||
        mediaItem.MediaType?.Classification == MediaClassification.Video;

    // ReSharper disable once MemberCanBeMadeStatic.Local
    private bool IsVideo(MediaItem mediaItem) => mediaItem.IsVideo;

    // ReSharper disable once MemberCanBeMadeStatic.Local
    private bool IsRollingSlideshow(MediaItem mediaItem) => mediaItem.IsRollingSlideshow;

    // ReSharper disable once MemberCanBeMadeStatic.Local
    private bool IsWeb(MediaItem mediaItem) => mediaItem.IsWeb;

    private async Task MediaPauseControl(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        try
        {
            await MediaPauseControlInternal(mediaItemId.Value);
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Pausing media");
            Log.Error(ex, "Pause control");
        }
    }

    private async Task MediaPauseControlInternal(Guid mediaItemId)
    {
        // only allow pause media when nothing is changing.
        if (!_mediaStatusChangingService.IsMediaStatusChanging())
        {
            var mediaItem = GetMediaItem(mediaItemId);
            if (mediaItem == null || !IsVideoOrAudio(mediaItem))
            {
                Log.Error("Media Item not found (id = {MediaItemId})", mediaItemId);
                return;
            }

            if (mediaItem.IsMediaActive)
            {
                if (mediaItem.IsPaused)
                {
                    var items = GetCurrentMediaItems();
                    if (items != null)
                    {
                        await _pageService.StartMedia(mediaItem, items, true);
                    }
                    else
                    {
                        Log.Warning("Anomaly - no media items!");
                    }
                }
                else
                {
                    await _pageService.PauseMediaAsync(mediaItem);
                }
            }
        }
    }

    private async Task MediaControl1(Guid? mediaItemId)
    {
        if (mediaItemId == null)
        {
            return;
        }

        try
        {
            await MediaControl1Internal(mediaItemId.Value);
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Media control 1");
            Log.Error(ex, "Media control1");
        }
    }

    private async Task MediaControl1Internal(Guid mediaItemId)
    {
        if (await TryQueueSlideshowStopAsync(mediaItemId))
        {
            return;
        }

        // only allow start/stop media when nothing is changing.
        if (!_mediaStatusChangingService.IsMediaStatusChanging())
        {
            Log.Debug("MediaControl1 (id = {MediaItemId})", mediaItemId);

            var mediaItem = GetMediaItem(mediaItemId);
            if (mediaItem == null)
            {
                Log.Error("Media Item not found (id = {MediaItemId})", mediaItemId);
                return;
            }

            if (mediaItem.IsMediaActive)
            {
                await _pageService.StopMediaAsync(mediaItem);
            }
            else
            {
                if (CanStartMedia(mediaItem))
                {
                    await _pageService.StartMedia(mediaItem, GetCurrentMediaItems(), false);

                    // Defer caching of next image so the just-started image can render first.
                    CacheNextImageItem(mediaItem);
                }
            }
        }
    }

    /// <summary>
    /// Stops a slideshow even while it is changing slide, rather than ignoring the click. The media window
    /// lets the slide transition finish, then fades the slideshow out. The Stop button is disabled meanwhile,
    /// so the operator can see that the click has been accepted.
    /// </summary>
    /// <param name="mediaItemId">The item whose Stop button was clicked.</param>
    /// <returns>True if this was a slideshow and the stop has been dealt with.</returns>
    private async Task<bool> TryQueueSlideshowStopAsync(Guid mediaItemId)
    {
        var mediaItem = GetMediaItem(mediaItemId);
        if (mediaItem is not { IsSlideshow: true, IsMediaActive: true } || !mediaItem.IsMediaChanging)
        {
            // not a changing slideshow: the usual rules apply
            return false;
        }

        if (!mediaItem.IsStopPending)
        {
            Log.Debug("Stopping slideshow when its slide transition finishes (id = {MediaItemId})", mediaItemId);
            mediaItem.IsStopPending = true;
            await _pageService.StopMediaAsync(mediaItem);
        }

        return true;
    }

    private void CacheNextImageItem(MediaItem current)
    {
        var nextItem = GetNextImageItem(current);
        if (nextItem == null)
        {
            return;
        }

        // Schedule after current UI work (image render) completes.
        Application.Current?.Dispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new Action(() =>
            {
                try
                {
                    _pageService.CacheImageItem(nextItem);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Error caching next image item (id={Id})", nextItem.Id);
                }
            }));
    }

    private bool CanStartMedia(MediaItem item)
    {
        switch (item.MediaType?.Classification)
        {
            case MediaClassification.Audio:
            case MediaClassification.Video:
                return !VideoOrAudioIsActive();

            case MediaClassification.Image:
            case MediaClassification.Slideshow:
            case MediaClassification.Web:
                return !VideoIsActive();

            default:
                return false;
        }
    }

    private List<MediaItem>? GetCurrentMediaItems()
    {
        if (!_activeMediaItemsService.Any())
        {
            return null;
        }

        return _activeMediaItemsService.GetMediaItemIds().Select(GetMediaItem).Where(x => x != null).ToList()!;
    }

    private bool VideoOrAudioIsActive()
    {
        var currentItems = GetCurrentMediaItems();
        return currentItems != null && currentItems.Any(IsVideoOrAudio);
    }

    private bool VideoIsActive()
    {
        var currentItems = GetCurrentMediaItems();
        return currentItems != null && currentItems.Any(IsVideo);
    }

    private bool RollingSlideshowIsActive()
    {
        var currentItems = GetCurrentMediaItems();
        return currentItems != null && currentItems.Any(IsRollingSlideshow);
    }

    private bool WebIsActive()
    {
        var currentItems = GetCurrentMediaItems();
        return currentItems != null && currentItems.Any(IsWeb);
    }

    private MediaItem? GetNextImageItem(MediaItem? currentMediaItem)
    {
        if (currentMediaItem == null)
        {
            return null;
        }

        var found = false;
        foreach (var item in MediaItems)
        {
            if (found && item.MediaType?.Classification == MediaClassification.Image)
            {
                return item;
            }

            if (item == currentMediaItem)
            {
                found = true;
            }
        }

        return null;
    }

    private MediaItem? GetMediaItem(Guid mediaItemId) =>
        MediaItems.SingleOrDefault(x => x.Id == mediaItemId);

    private void HandleMediaFolderChangedEvent(object? sender, EventArgs e)
    {
        _pendingLoadMediaItems = true;
    }

    private void HandleRenderingMethodChangedEvent(object? sender, EventArgs e) =>
        _pendingLoadMediaItems = true;

    private void HandleThumbnailsPurgedEvent(object? sender, EventArgs e)
    {
        using (new ObservableCollectionSuppression<MediaItem>(MediaItems))
        {
            foreach (var item in MediaItems)
            {
                item.ThumbnailImageSource = null;
            }

            FillThumbnailsAndMetaData();
        }
    }

    // ReSharper disable once AsyncVoidMethod
    private async void LoadMediaItems()
    {
        if (IsInDesignMode())
        {
            return;
        }

        if (_isLoadingMediaItems)
        {
            _reloadRequestedFromFileChanges = true;
            return;
        }

        _isLoadingMediaItems = true;
        _reloadRequestedFromFileChanges = false;

        try
        {
            Log.Logger.Debug("Loading media items");
            WeakReferenceMessenger.Default.Send(new MediaListUpdatingMessage());

            // Snapshot current items for diff computation — must happen on the UI thread.
            var existingSnapshot = MediaItems
                .Where(x => x.FilePath != null)
                .Select(x => (FilePath: x.FilePath!, x.LastChanged))
                .ToList();

            var completedDrops = SnapshotExternalDrops();

            // File I/O and diff computation on a background thread.
            var (pathsToRemove, itemsToAdd) = await Task.Run(() => ComputeMediaChanges(existingSnapshot));

            // Apply changes to the collection back on the UI thread.
            using (new ObservableCollectionSuppression<MediaItem>(MediaItems))
            {
                var itemsToRemove = MediaItems
                    .Where(x => x.FilePath != null && pathsToRemove.Contains(x.FilePath))
                    .ToList();

                var currentItems = GetCurrentMediaItems();
                var deletedCurrentItems = currentItems?.Intersect(itemsToRemove).ToArray();
                if (deletedCurrentItems?.Length > 0)
                {
                    Log.Logger.Warning("User deleted {Count} active items", deletedCurrentItems.Length);
                    ForciblyStopAllPlayback(currentItems);
                    _snackbarService.EnqueueWithOk(Properties.Resources.ACTIVE_ITEM_DELETED, Properties.Resources.OK);
                }

                foreach (var item in itemsToRemove)
                {
                    RemoveMediaItem(item);
                }

                foreach (var item in itemsToAdd)
                {
                    MediaItems.Add(item);
                    _metaDataProducer.Add(item);
                }

                TruncateMediaItemsToMaxCount();

                _hiddenMediaItemsService.Init(MediaItems);
                _frozenVideosService.Init(MediaItems);
                _pdfOptionsService.Init(MediaItems);

                SortMediaItems();
                InsertBlankMediaItem();

                ApplyExternalDrops(completedDrops);
            }

            ApplyPlayedFlags();
            ChangePlayButtonEnabledStatus();
            Log.Logger.Debug("Completed loading media items");
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Loading media items");
            Log.Logger.Error(ex, "Error loading media items");
        }
        finally
        {
            _isLoadingMediaItems = false;
            WeakReferenceMessenger.Default.Send(new MediaListUpdatedMessage { Count = MediaItems.Count });

            if (_reloadRequestedFromFileChanges)
            {
                _ = Application.Current.Dispatcher.BeginInvoke(new Action(LoadMediaItems));
            }
        }
    }

    private (HashSet<string> PathsToRemove, List<MediaItem> ItemsToAdd) ComputeMediaChanges(
        List<(string FilePath, long LastChanged)> existingSnapshot)
    {
        // Write BlankScreen.png on first call here on the background thread so that
        // InsertBlankMediaItem() on the UI thread gets a cached path with no disk I/O.
        GetBlankScreenPath();

        var files = _mediaProviderService.GetMediaFiles();
        var filesByPath = new Dictionary<string, MediaFile>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            if (file.FullPath != null)
            {
                filesByPath.TryAdd(file.FullPath, file);
            }
        }

        var pathsToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keptFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (filePath, lastChanged) in existingSnapshot)
        {
            if (!filesByPath.TryGetValue(filePath, out var file))
            {
                pathsToRemove.Add(filePath);
                continue;
            }

            if (file.LastChanged != lastChanged)
            {
                pathsToRemove.Add(filePath);
            }
            else
            {
                keptFilePaths.Add(filePath);
            }
        }

        var itemsToAdd = filesByPath
            .Where(kvp => !keptFilePaths.Contains(kvp.Key))
            .Select(kvp => CreateNewMediaItem(kvp.Value))
            .ToList();

        return (pathsToRemove, itemsToAdd);
    }

    private void ForciblyStopAllPlayback(List<MediaItem>? activeItems)
    {
        if (activeItems == null)
        {
            return;
        }

        _pageService.ForciblyStopAllPlayback(activeItems);

        foreach (var item in activeItems)
        {
            _mediaStatusChangingService.RemoveChangingItem(item.Id);
            _activeMediaItemsService.Remove(item.Id);
        }
    }

    private void TruncateMediaItemsToMaxCount()
    {
        while (MediaItems.Count > _optionsService.MaxItemCount)
        {
            RemoveMediaItem(MediaItems[^1]);
        }
    }

    private void RemoveMediaItem(MediaItem item)
    {
        // stops the metadata queue spending time on items that are no longer shown
        // (e.g. the rest of the old folder after the media folder is changed mid-load).
        item.IsRemovedFromList = true;
        MediaItems.Remove(item);

        if (item.IsPlayed)
        {
            OnPlayedItemsChanged();
        }
    }

    private bool InsertExternalDropItems(ExternalDropCompletedMessage drop)
    {
        var itemsByPath = MediaItems
            .Where(x => !x.IsBlankScreen && x.FilePath != null)
            .ToDictionary(x => x.FilePath!, StringComparer.OrdinalIgnoreCase);
        var copiedItems = drop.CopiedFilePaths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(itemsByPath.ContainsKey)
            .Select(path => itemsByPath[path])
            .ToList();
        if (copiedItems.Count == 0)
        {
            return false;
        }

        var sorted = MediaItems.Except(copiedItems).ToList();
        var targetIndex = drop.TargetFilePath == null
            ? sorted.Count
            : sorted.FindIndex(x => string.Equals(x.FilePath, drop.TargetFilePath, StringComparison.OrdinalIgnoreCase));
        if (targetIndex < 0)
        {
            targetIndex = drop.TargetIndex;
        }

        targetIndex = AdjustIndexForLeadingBlankScreen(targetIndex, sorted.FindIndex(x => x.IsBlankScreen));
        targetIndex = Math.Clamp(targetIndex, 0, sorted.Count);
        sorted.InsertRange(targetIndex, copiedItems);

        for (var n = 0; n < sorted.Count; ++n)
        {
            var currentIndex = MediaItems.IndexOf(sorted[n]);
            if (currentIndex != n)
            {
                MediaItems.Move(currentIndex, n);
            }
        }

        EnsureBlankScreenIsFirst();
        return true;
    }

    private MediaItem CreateNewMediaItem(MediaFile file)
    {
        var result = new MediaItem
        {
            MediaType = file.MediaType,
            Id = Guid.NewGuid(),
            AllowFreezeCommand = _optionsService.ShowFreezeCommand,
            CommandPanelVisible = _optionsService.ShowMediaItemCommandPanel,
            ShowPlayedIndicator = _optionsService.ShowPlayedIndicators,
            FilePath = file.FullPath,
            IsVisible = true,
            LastChanged = file.LastChanged,
            AllowPause = _optionsService.AllowVideoPause,
            AllowPositionSeeking = _optionsService.AllowVideoPositionSeeking,
            AllowUseMirror = _optionsService.AllowMirror,
            UseMirror = _optionsService.UseMirrorByDefault,
        };

        return result;
    }

    private void InsertBlankMediaItem()
    {
        // only add a "blank screen" item if we don't already display
        // a permanent black backdrop.
        if (_optionsService.PermanentBackdrop || !_optionsService.IncludeBlankScreenItem)
        {
            return;
        }

        var blankScreenPath = GetBlankScreenPath();

        var item = new MediaItem
        {
            MediaType = _mediaProviderService.GetSupportedMediaType(blankScreenPath),
            Id = Guid.NewGuid(),
            IsBlankScreen = true,
            IsVisible = true,
            AllowFreezeCommand = _optionsService.ShowFreezeCommand,
            CommandPanelVisible = _optionsService.ShowMediaItemCommandPanel,
            Title = Properties.Resources.BLANK_SCREEN,
            FilePath = blankScreenPath,
            FileNameAsSubTitle = null,
            LastChanged = 0,
        };

        MediaItems.Insert(0, item);

        _metaDataProducer.Add(item);
    }

    private string? GetBlankScreenPath()
    {
        if (_blankScreenImagePath != null)
        {
            return _blankScreenImagePath;
        }

        try
        {
            var tempFolder = Path.Combine(FileUtils.GetUsersTempFolder(), "OnlyM", "TempImages");
            FileUtils.CreateDirectory(tempFolder);

            var path = Path.Combine(tempFolder, "BlankScreen.png");

            var image = Properties.Resources.blank;

            // overwrites it each time OnlyM is launched
            image.Save(path);

            _blankScreenImagePath = path;
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Saving blank screen image");
            Log.Logger.Error(ex, "Could not save blank screen image");
        }

        return _blankScreenImagePath;
    }

    private void SortMediaItemsAuto()
    {
        var sorted = MediaItems.OrderBy(x => x.SortKey).ToList();
        var blank = sorted.SingleOrDefault(x => x.IsBlankScreen);
        if (blank != null && blank != sorted.First())
        {
            sorted.Remove(blank);
            sorted.Insert(0, blank);
        }

        for (var n = 0; n < sorted.Count; ++n)
        {
            MediaItems.Move(MediaItems.IndexOf(sorted[n]), n);
        }
    }

    private void SortMediaItemsManual()
    {
        var mediaFolder = _optionsService.MediaFolder;
        if (string.IsNullOrWhiteSpace(mediaFolder) || !Directory.Exists(mediaFolder))
        {
            SortMediaItemsAuto();
            return;
        }

        var scopeKey = mediaFolder.Trim();

        var keyedItems = MediaItems
            .Where(x => !x.IsBlankScreen && !string.IsNullOrWhiteSpace(x.FilePath))
            .Select(x => new
            {
                Item = x,
                Key = CreateMediaOrderItemKey(mediaFolder, x.FilePath!),
            })
            .ToList();

        // The current list can exclude dated-folder items or exceed the display
        // limit. Keep their saved positions so they are restored on returning.
        var storedOrderKeys = _databaseService.GetMediaOrderItemKeys(scopeKey);

        var itemByKey = keyedItems
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Item, StringComparer.OrdinalIgnoreCase);

        var sorted = new List<MediaItem>();
        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in storedOrderKeys)
        {
            if (itemByKey.TryGetValue(key, out var item) && usedKeys.Add(key))
            {
                sorted.Add(item);
            }
        }

        var newItems = keyedItems
            .Where(x => !usedKeys.Contains(x.Key))
            .Select(x => x.Item)
            .OrderBy(x => x.SortKey);

        sorted.AddRange(newItems);

        var blank = MediaItems.SingleOrDefault(x => x.IsBlankScreen);
        if (blank != null)
        {
            sorted.Insert(0, blank);
        }

        for (var n = 0; n < sorted.Count; ++n)
        {
            MediaItems.Move(MediaItems.IndexOf(sorted[n]), n);
        }
    }

    private void FillThumbnailsAndMetaData()
    {
        foreach (var item in MediaItems)
        {
            _metaDataProducer.Add(item);
        }
    }

    private static string FormatPercent(string format, int percent) => string.Format(CultureInfo.CurrentCulture, format, percent);

    private static string CreateMediaOrderItemKey(string mediaFolder, string fullPath)
    {
        var relativePath = Path.GetRelativePath(mediaFolder, fullPath);
        return relativePath.Replace('\\', '/').Trim();
    }

    private int GetBlankScreenIndex()
    {
        for (var i = 0; i < MediaItems.Count; ++i)
        {
            if (MediaItems[i].IsBlankScreen)
            {
                return i;
            }
        }

        return -1;
    }

    private static int AdjustIndexForLeadingBlankScreen(int index, int blankIndex) =>
        blankIndex == 0 && index <= 0 ? 1 : index;

    private void EnsureBlankScreenIsFirst()
    {
        var blankIndex = GetBlankScreenIndex();
        if (blankIndex > 0)
        {
            MediaItems.Move(blankIndex, 0);
        }
    }

    private void PersistManualOrderForCurrentFolder()
    {
        var mediaFolder = _optionsService.MediaFolder;
        if (IsResettingCurrentManualOrder() || string.IsNullOrWhiteSpace(mediaFolder) || !Directory.Exists(mediaFolder))
        {
            return;
        }

        var scopeKey = mediaFolder.Trim();

        var orderedItemKeys = MediaItems
            .Where(x => !x.IsBlankScreen && !string.IsNullOrWhiteSpace(x.FilePath))
            .Select(x => CreateMediaOrderItemKey(mediaFolder, x.FilePath!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _ = QueueManualOrderChange(() =>
        {
            try
            {
                // Read inside the queued operation so each merge includes
                // changes saved by earlier reorders, including other dates.
                var storedOrderKeys = _databaseService.GetMediaOrderItemKeys(scopeKey);
                var mergedOrder = MergeManualOrder(storedOrderKeys, orderedItemKeys);
                _databaseService.UpsertMediaOrder(scopeKey, mergedOrder);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Could not persist manual media order");
            }
        });
    }

    private Task QueueManualOrderChange(Action change)
    {
        // Saves and resets share one queue so an older save cannot undo a reset.
        lock (_orderPersistLock)
        {
            _pendingOrderPersistTask = _pendingOrderPersistTask.ContinueWith(_ => change(), TaskScheduler.Default);
            return _pendingOrderPersistTask;
        }
    }

    private static List<string> MergeManualOrder(IReadOnlyList<string> storedOrder, List<string> currentOrder)
    {
        var currentKeys = new HashSet<string>(currentOrder, StringComparer.OrdinalIgnoreCase);
        var remainingKeys = new Queue<string>(currentOrder);
        var mergedOrder = new List<string>();

        // Replace only the slots occupied by current items. Excluded items keep
        // their slots, and any extra (new) items use slots at the end.
        foreach (var key in storedOrder)
        {
            mergedOrder.Add(currentKeys.Contains(key) ? remainingKeys.Dequeue() : key);
        }

        mergedOrder.AddRange(remainingKeys);
        return mergedOrder;
    }

    private async Task AutoRotateImageIfRequiredAsync(MediaItem item)
    {
        if (item.MediaType?.Classification != MediaClassification.Image || item.IsRemovedFromList)
        {
            return;
        }

        var rotated = await Task.Run(() => GraphicsUtils.AutoRotateIfRequired(item.FilePath));

        if (!rotated || item.IsRemovedFromList)
        {
            return;
        }

        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            item.ThumbnailImageSource = null;
            item.LastChanged = DateTime.UtcNow.Ticks;
            _metaDataProducer.Add(item);
        });
    }

    private async void HandleAutoRotateChangedEvent(object? sender, EventArgs e)
    {
        try
        {
            if (_optionsService.AutoRotateImages)
            {
                var items = MediaItems.ToList();
#pragma warning disable U2U1203
                foreach (var item in items)
#pragma warning restore U2U1203
                {
                    await AutoRotateImageIfRequiredAsync(item);
                }
            }

            _pendingLoadMediaItems = true;
        }
        catch (Exception ex)
        {
            EventTracker.Error(ex, "Rotating image");
            Log.Logger.Error(ex, "Auto rotation of images");
        }
    }

    private void OnSubtitleFileActivity(object? sender, SubtitleFileMessage message)
    {
        if (message.Starting)
        {
            _snackbarService.EnqueueWithOk(Properties.Resources.GENERATING_SUBTITLES, Properties.Resources.OK);
        }
    }

    private void HandleWebStatusEvent(object? sender, WebBrowserProgressEventArgs e) =>
        Application.Current.Dispatcher.Invoke(() =>
        {
            var item = GetActiveWebItem();
            item?.MiscText = e.Description;
        });

    private void HandleAllowMirrorChangedEvent(object? sender, EventArgs e)
    {
        var allow = _optionsService.AllowMirror;

        foreach (var item in MediaItems)
        {
            item.AllowUseMirror = allow;
        }
    }

    private static bool IsInDesignMode()
    {
#if DEBUG
        var dep = new DependencyObject();
        return DesignerProperties.GetIsInDesignMode(dep);
#else
            return false;
#endif
    }
}
