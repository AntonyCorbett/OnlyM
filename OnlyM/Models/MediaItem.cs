using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using OnlyM.Core.Extensions;
using OnlyM.Core.Models;
using OnlyM.Services.DarkMode;

namespace OnlyM.Models;

public class MediaItem : ObservableObject
{
    private static readonly SolidColorBrush ImageIconBrush = new(Colors.DarkGreen);
    private static readonly SolidColorBrush AudioIconBrush = new(Colors.CornflowerBlue);
    private static readonly SolidColorBrush VideoIconBrush = new(Colors.Chocolate);
    private static readonly SolidColorBrush SlideshowIconBrush = new(Colors.BlueViolet);
    private static readonly SolidColorBrush WebIconBrush = new(Colors.Firebrick);
    private static readonly SolidColorBrush UnknownIconBrush = new(Colors.Crimson);

    private static readonly SolidColorBrush GreenBrush = new(Colors.DarkGreen);
    private static readonly SolidColorBrush BlackBrush = new(Colors.Black);
    private static readonly SolidColorBrush GrayBrush = new(Color.FromRgb(0x75, 0x75, 0x75)); // Gray 600: readable on white (DarkGray was ~2.3:1)

    // Dark-mode variants: DarkGreen and Black are near-invisible on a dark surface.
    private static readonly SolidColorBrush DarkModeGreenBrush = new(Color.FromRgb(0x4C, 0xAF, 0x50)); // Material Green 500
    private static readonly SolidColorBrush DarkModeWhiteBrush = new(Color.FromRgb(0xEE, 0xEE, 0xEE)); // near-white
    private static readonly SolidColorBrush DarkModeGrayBrush = new(Color.FromRgb(0xBD, 0xBD, 0xBD));  // Gray 400

    private bool _isMediaChanging;
    private bool _isStopPending;
    private bool _commandPanelVisible;
    private bool _pauseOnLastFrame;
    private bool _isCommandPanelOpen;
    private bool _allowFreezeCommand;
    private bool _useMirror;
    private bool _isVisible;
    private string? _title;
    private bool _isPaused;
    private ImageSource? _thumbnailImageSource;
    private bool _isMediaActive;
    private bool _isPlayButtonEnabled;
    private bool _allowPositionSeeking;
    private int _playbackPositionDeciseconds;
    private bool _allowPause;
    private string _playbackTimeString = GenerateTimeString(0);
    private int _durationDeciseconds;
    private int _currentSlideshowIndex;
    private int _slideshowCount;
    private bool _isRollingSlideshow;
    private bool _allowUseMirror;
    private string? _miscText;
    private string? _fileNameAsSubTitle;
    private PdfViewStyle _pdfViewStyle = PdfViewStyle.Default;
    private string _chosenPdfPage = "1";
    private bool _isBeingDragged;
    private bool _isRemovedFromList;
    private bool _isPlayed;
    private bool _showPlayedIndicator;

    public event EventHandler? PlaybackPositionChangedEvent;

    public Guid Id { get; init; }

    public bool IsVideo => MediaType?.Classification == MediaClassification.Video;

    public bool IsWeb => MediaType?.Classification == MediaClassification.Web;

    public bool IsWebAndAllowMirror => IsWeb && AllowUseMirror;

    public bool IsPdf => FilePath != null && Path.GetExtension(FilePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    public bool IsBlankScreen { get; init; }

    public int MetaDataRetryCount { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the item has been removed from the media list (e.g. because the
    /// media folder changed). The metadata queue skips such items. Read from background threads.
    /// </summary>
    public bool IsRemovedFromList
    {
        get => Volatile.Read(ref _isRemovedFromList);
        set => Volatile.Write(ref _isRemovedFromList, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the item has been played (displayed) during this session.
    /// Shown as a small indicator on the card to help the operator choose the next item.
    /// </summary>
    public bool IsPlayed
    {
        get => _isPlayed;
        set
        {
            if (SetProperty(ref _isPlayed, value))
            {
                OnPropertyChanged(nameof(IsPlayedIndicatorVisible));
            }
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the 'played' indicator feature is enabled (see Settings).
    /// <see cref="IsPlayed"/> is recorded regardless.
    /// </summary>
    public bool ShowPlayedIndicator
    {
        get => _showPlayedIndicator;
        set
        {
            if (SetProperty(ref _showPlayedIndicator, value))
            {
                OnPropertyChanged(nameof(IsPlayedIndicatorVisible));
            }
        }
    }

    public bool IsPlayedIndicatorVisible => IsPlayed && ShowPlayedIndicator;

    public bool UseMirror
    {
        get => _useMirror;
        set => SetProperty(ref _useMirror, value);
    }

    public bool AllowUseMirror
    {
        get => _allowUseMirror;
        set
        {
            if (SetProperty(ref _allowUseMirror, value))
            {
                OnPropertyChanged(nameof(IsWebAndAllowMirror));
            }
        }
    }

    public bool CommandPanelVisible
    {
        get => _commandPanelVisible;
        set
        {
            if (SetProperty(ref _commandPanelVisible, value))
            {
                OnPropertyChanged(nameof(CommandPanelBtnColWidth));

                if (!_commandPanelVisible && IsCommandPanelOpen)
                {
                    IsCommandPanelOpen = false;
                }
            }
        }
    }

    public bool PauseOnLastFrame
    {
        get => _pauseOnLastFrame;
        set => SetProperty(ref _pauseOnLastFrame, value);
    }

    public bool IsBeingDragged
    {
        get => _isBeingDragged;
        set => SetProperty(ref _isBeingDragged, value);
    }

    public bool AllowFreezeCommand
    {
        get => _allowFreezeCommand;
        set
        {
            if (SetProperty(ref _allowFreezeCommand, value))
            {
                OnPropertyChanged(nameof(ShouldDisplayFreezeCommand));
            }
        }
    }

    public bool ShouldDisplayFreezeCommand => IsVideo && AllowFreezeCommand;

    public bool ShouldDisplayPdfViewCombo => IsPdf;

    public bool ShouldDisplayPdfPageTextBox => IsPdf;

    public static IEnumerable<PdfViewStyleAndDescription> PdfViewStyles =>
    [
        new() { Style = PdfViewStyle.Default, Description = Properties.Resources.PDF_VIEW_STYLE_DEFAULT },
        new() { Style = PdfViewStyle.VerticalFit, Description = Properties.Resources.PDF_VIEW_STYLE_VERT },
        new() { Style = PdfViewStyle.HorizontalFit, Description = Properties.Resources.PDF_VIEW_STYLE_HORZ }
    ];

    public string ChosenPdfPage
    {
        get => _chosenPdfPage;
        set
        {
            if (_chosenPdfPage != value &&
                int.TryParse(value, out var pageNumber) &&
                pageNumber > 0)
            {
                _chosenPdfPage = value;
                OnPropertyChanged();
            }
        }
    }

    public PdfViewStyle ChosenPdfViewStyle
    {
        get => _pdfViewStyle;
        set => SetProperty(ref _pdfViewStyle, value);
    }

    public bool IsCommandPanelOpen
    {
        get => _isCommandPanelOpen;
        set => SetProperty(ref _isCommandPanelOpen, value);
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public bool CommandPanelEnabled => !IsBlankScreen && !IsMediaActive;

    public string? Title
    {
        get => _title;
        set
        {
            if (_title == null || !_title.Equals(value, StringComparison.Ordinal))
            {
                _title = value;
                OnPropertyChanged();
            }
        }
    }

    public int VideoRotation { get; set; }

    public string SortKey
    {
        get
        {
            if (string.IsNullOrEmpty(FilePath))
            {
                return string.Empty;
            }

            var name = Path.GetFileNameWithoutExtension(FilePath);

            var prefix = name.GetNumericPrefix();
            if (string.IsNullOrEmpty(prefix) || !int.TryParse(prefix, out var prefixNum))
            {
                return name;
            }

            var remainder = name[prefix.Length..].Trim();
            return $"{prefixNum:D6} {remainder}";
        }
    }

    public string? FilePath { get; init; }

    public string? FileNameAsSubTitle
    {
        get => _fileNameAsSubTitle;
        set => SetProperty(ref _fileNameAsSubTitle, value);
    }

    public long LastChanged { get; set; }

    public bool IsPaused
    {
        get => _isPaused;

        set
        {
            if (SetProperty(ref _isPaused, value))
            {
                OnPropertyChanged(nameof(PauseIconKind));
                OnPropertyChanged(nameof(HasDurationAndIsPlaying));
                OnPropertyChanged(nameof(IsSliderVisible));
                OnPropertyChanged(nameof(IsStartOffsetButtonEnabled));
            }
        }
    }

    public string PauseIconKind =>
        IsPaused
            ? "Play"
            : "Pause";

    public SupportedMediaType? MediaType { get; init; }

    public ImageSource? ThumbnailImageSource
    {
        get => _thumbnailImageSource;
        set
        {
            if (_thumbnailImageSource == null || !_thumbnailImageSource.Equals(value))
            {
                _thumbnailImageSource = value;

                OnPropertyChanged();
                OnPropertyChanged(nameof(IsPlayButtonVisible));
                OnPropertyChanged(nameof(IsStopButtonVisible));
                OnPropertyChanged(nameof(IsPreparingMedia));
            }
        }
    }

    public bool IsPreparingMedia =>
        _thumbnailImageSource == null ||
        (HasDuration && DurationDeciseconds == 0);

    public bool IsPlayButtonVisible => !IsMediaActive && !IsPreparingMedia;

    public bool IsStopButtonVisible => IsMediaActive && !IsPreparingMedia;

    /// <summary>
    /// Gets or sets a value indicating whether Stop has been clicked but the item hasn't started to stop yet
    /// (a slideshow finishes its slide transition first).
    /// </summary>
    public bool IsStopPending
    {
        get => _isStopPending;
        set
        {
            if (SetProperty(ref _isStopPending, value))
            {
                OnPropertyChanged(nameof(IsStopButtonEnabled));
                OnPropertyChanged(nameof(IsPreviousSlideButtonEnabled));
                OnPropertyChanged(nameof(IsNextSlideButtonEnabled));
            }
        }
    }

    public bool IsStopButtonEnabled => !IsStopPending;

    public bool IsMediaActive
    {
        get => _isMediaActive;
        set
        {
            if (SetProperty(ref _isMediaActive, value))
            {
                OnPropertyChanged(nameof(HasDurationAndIsPlaying));
                OnPropertyChanged(nameof(IsPauseButtonVisible));
                OnPropertyChanged(nameof(IsPlayButtonVisible));
                OnPropertyChanged(nameof(IsStopButtonVisible));
                OnPropertyChanged(nameof(IsSliderVisible));
                OnPropertyChanged(nameof(PlaybackTimeColorBrush));
                OnPropertyChanged(nameof(DurationColorBrush));
                OnPropertyChanged(nameof(CommandPanelEnabled));
                OnPropertyChanged(nameof(CanGoToPreviousSlide));
                OnPropertyChanged(nameof(CanGoToNextSlide));
                OnPropertyChanged(nameof(IsPreviousSlideButtonEnabled));
                OnPropertyChanged(nameof(IsNextSlideButtonEnabled));
                OnPropertyChanged(nameof(SlideshowProgressString));
                OnPropertyChanged(nameof(IsStartOffsetButtonEnabled));
            }
        }
    }

    public bool IsMediaChanging
    {
        get => _isMediaChanging;
        set
        {
            if (SetProperty(ref _isMediaChanging, value))
            {
                OnPropertyChanged(nameof(IsPreviousSlideButtonEnabled));
                OnPropertyChanged(nameof(IsNextSlideButtonEnabled));
            }
        }
    }

    public bool IsPlayButtonEnabled
    {
        get => _isPlayButtonEnabled;
        set => SetProperty(ref _isPlayButtonEnabled, value);
    }

    public int SlideshowCount
    {
        get => _slideshowCount;
        set
        {
            if (SetProperty(ref _slideshowCount, value))
            {
                OnPropertyChanged(nameof(SlideshowProgressString));
            }
        }
    }

    public bool IsRollingSlideshow
    {
        get => _isRollingSlideshow;
        set
        {
            if (SetProperty(ref _isRollingSlideshow, value))
            {
                OnPropertyChanged(nameof(SlideshowProgressString));
            }
        }
    }

    public bool SlideshowLoop { get; set; }

    public int CurrentSlideshowIndex
    {
        get => _currentSlideshowIndex;
        set
        {
            if (SetProperty(ref _currentSlideshowIndex, value))
            {
                OnPropertyChanged(nameof(CanGoToPreviousSlide));
                OnPropertyChanged(nameof(CanGoToNextSlide));
                OnPropertyChanged(nameof(IsPreviousSlideButtonEnabled));
                OnPropertyChanged(nameof(IsNextSlideButtonEnabled));
                OnPropertyChanged(nameof(SlideshowProgressString));
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether this is a showing slideshow with a slide before the current one
    /// (or that loops). Unlike <see cref="IsPreviousSlideButtonEnabled"/>, this ignores a slide transition in progress.
    /// </summary>
    public bool CanGoToPreviousSlide =>
        MediaType?.Classification == MediaClassification.Slideshow &&
        IsMediaActive &&
        (SlideshowLoop || CurrentSlideshowIndex > 0);

    /// <summary>
    /// Gets a value indicating whether this is a showing slideshow with a slide after the current one
    /// (or that loops). Unlike <see cref="IsNextSlideButtonEnabled"/>, this ignores a slide transition in progress.
    /// </summary>
    public bool CanGoToNextSlide =>
        MediaType?.Classification == MediaClassification.Slideshow &&
        IsMediaActive &&
        (SlideshowLoop || CurrentSlideshowIndex < SlideshowCount - 1);

    // the slide buttons are disabled while the slide changes, and once Stop has been clicked.
    public bool IsPreviousSlideButtonEnabled => CanGoToPreviousSlide && !IsMediaChanging && !IsStopPending;

    public bool IsNextSlideButtonEnabled => CanGoToNextSlide && !IsMediaChanging && !IsStopPending;

    public bool HasDuration =>
        MediaType?.Classification == MediaClassification.Audio ||
        MediaType?.Classification == MediaClassification.Video;

    public bool IsStartOffsetButtonVisible => HasDuration && AllowPositionSeeking;

    public bool HasDurationAndIsPlaying => HasDuration && IsMediaActive && !IsPaused;

    public bool IsStartOffsetButtonEnabled => !IsMediaActive || IsPaused;

    public bool AllowPositionSeeking
    {
        get => _allowPositionSeeking;
        set
        {
            if (SetProperty(ref _allowPositionSeeking, value))
            {
                OnPropertyChanged(nameof(IsSliderVisible));
                OnPropertyChanged(nameof(IsStartOffsetButtonVisible));
            }
        }
    }

    public bool AllowPause
    {
        get => _allowPause;
        set
        {
            if (SetProperty(ref _allowPause, value))
            {
                OnPropertyChanged(nameof(IsPauseButtonVisible));
            }
        }
    }

    public bool IsPauseButtonVisible => HasDuration && IsMediaActive && AllowPause;

    public bool IsSlideshow => MediaType?.Classification == MediaClassification.Slideshow;

    public string? MiscText
    {
        get => _miscText;
        set => SetProperty(ref _miscText, value);
    }

    public bool IsSliderVisible =>
        HasDuration &&
        AllowPositionSeeking &&
        (!IsMediaActive || IsPaused);

    public string? SlideshowProgressString
    {
        get
        {
            if (!IsSlideshow)
            {
                return null;
            }

            if (!IsMediaActive)
            {
                return GetSlideCountText(SlideshowCount, IsRollingSlideshow);
            }

            return string.Format(
                CultureInfo.CurrentCulture,
                IsRollingSlideshow ? Properties.Resources.ROLLING_SLIDE_X_OF_Y : Properties.Resources.SLIDE_X_OF_Y,
                CurrentSlideshowIndex + 1,
                SlideshowCount);
        }
    }

    public int PlaybackPositionDeciseconds
    {
        get => _playbackPositionDeciseconds;
        set
        {
            if (SetProperty(ref _playbackPositionDeciseconds, value))
            {
                PlaybackTimeString = GenerateTimeString(_playbackPositionDeciseconds * 100);
                OnPlaybackPositionChangedEvent();
            }
        }
    }

    public string PlaybackTimeString
    {
        get => _playbackTimeString;
        private set
        {
            if (!_playbackTimeString.Equals(value, StringComparison.Ordinal))
            {
                _playbackTimeString = value;
                OnPropertyChanged();
            }
        }
    }

    public string DurationString => GenerateTimeString(_durationDeciseconds * 100);

    public int DurationDeciseconds
    {
        get => _durationDeciseconds;
        set
        {
            if (SetProperty(ref _durationDeciseconds, value))
            {
                OnPropertyChanged(nameof(DurationString));
                OnPropertyChanged(nameof(IsPreparingMedia));
                OnPropertyChanged(nameof(IsPlayButtonVisible));
            }
        }
    }

    public Brush PlaybackTimeColorBrush =>
        IsMediaActive
            ? (ThemeState.IsDark ? DarkModeGreenBrush : GreenBrush)
            : (ThemeState.IsDark ? DarkModeGrayBrush : GrayBrush);

    public Brush DurationColorBrush =>
        IsMediaActive
            ? (ThemeState.IsDark ? DarkModeWhiteBrush : BlackBrush)
            : (ThemeState.IsDark ? DarkModeGrayBrush : GrayBrush);

    /// <summary>
    /// Gets the localised slide count shown on a slideshow's card while it isn't playing, e.g. "(contains 6 slides)".
    /// </summary>
    /// <param name="slideCount">Number of slides.</param>
    /// <param name="isRolling">Whether the slideshow advances automatically.</param>
    /// <returns>The text, in the current UI culture.</returns>
    public static string GetSlideCountText(int slideCount, bool isRolling)
    {
        if (slideCount == 1)
        {
            return isRolling
                ? Properties.Resources.CONTAINS_1_ROLLING_SLIDE
                : Properties.Resources.CONTAINS_1_SLIDE;
        }

        return string.Format(
            CultureInfo.CurrentCulture,
            isRolling ? Properties.Resources.CONTAINS_X_ROLLING_SLIDES : Properties.Resources.CONTAINS_X_SLIDES,
            slideCount);
    }

    internal void RefreshThemeDependentProperties()
    {
        OnPropertyChanged(nameof(PlaybackTimeColorBrush));
        OnPropertyChanged(nameof(DurationColorBrush));
    }

    public Brush IconBrush
    {
        get
        {
            switch (MediaType?.Classification)
            {
                case MediaClassification.Image:
                    return ImageIconBrush;

                case MediaClassification.Video:
                    return VideoIconBrush;

                case MediaClassification.Audio:
                    return AudioIconBrush;

                case MediaClassification.Slideshow:
                    return SlideshowIconBrush;

                case MediaClassification.Web:
                    return WebIconBrush;

                default:
                    return UnknownIconBrush;
            }
        }
    }

    public string IconName
    {
        get
        {
            switch (MediaType?.Classification)
            {
                case MediaClassification.Image:
                    return "ImageFilterHdr";

                case MediaClassification.Video:
                    return "Video";

                case MediaClassification.Audio:
                    return "VolumeHigh";

                case MediaClassification.Slideshow:
                    return "CameraBurst";

                case MediaClassification.Web:
                    if (MediaType.FileExtension != null && MediaType.FileExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        return "FilePdfBox";
                    }

                    return "Web";

                default:
                    return "Question";
            }
        }
    }

    public int CommandPanelBtnColWidth => CommandPanelVisible ? 12 : 0;

    public bool IsImagePopupEnabled
    {
        get
        {
            switch (MediaType?.Classification)
            {
                case MediaClassification.Image:
                case MediaClassification.Video:
                case MediaClassification.Slideshow:
                    return true;

                default:
                    return false;
            }
        }
    }

    private static string GenerateTimeString(int milliseconds) =>
        TimeSpan.FromMilliseconds(milliseconds).AsMediaDurationString();

    private void OnPlaybackPositionChangedEvent() =>
        PlaybackPositionChangedEvent?.Invoke(this, EventArgs.Empty);
}
