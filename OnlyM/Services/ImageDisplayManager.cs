using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OnlyM.Core.Extensions;
using OnlyM.Core.Models;
using OnlyM.Core.Services.Options;
using OnlyM.Core.Utils;
using OnlyM.CoreSys;
using OnlyM.Models;
using OnlyM.Services.ImagesCache;
using OnlyM.Slides;
using OnlyM.Slides.Models;
using Serilog;
using Serilog.Events;

namespace OnlyM.Services;

internal sealed class ImageDisplayManager
{
    // how soon auto-play tries again when the dwell time ends before the previous transition has finished
    private const int BusyRetryMilliseconds = 250;

    private static readonly ImageCache ImageCache = new();
    private readonly IOptionsService _optionsService;

    private readonly string _slideshowStagingFolder;
    private readonly DispatcherTimer _slideshowTimer = new();
    private readonly Lock _slideshowLock = new();

    private readonly Image _image1;
    private readonly Image _image2;

    private Guid _image1MediaItemId;
    private Guid _image2MediaItemId;

    private MediaClassification _mediaClassification1;
    private MediaClassification _mediaClassification2;

    private int _currentSlideshowImageIndex;
    private List<Slide>? _slides;
    private bool _shouldLoopSlideshow;
    private Guid _slideshowGuid;
    private bool _autoPlaySlideshow;
    private bool _autoCloseSlideshow;
    private int _autoPlaySlideshowDwellTime;
    private bool _slideshowTransitioning;
    private Guid? _pendingStopSlideshowId;

    public ImageDisplayManager(Image image1, Image image2, IOptionsService optionsService)
    {
        _optionsService = optionsService;

        _image1 = image1;
        _image2 = image2;

        _image1.Name = "Img1";
        _image2.Name = "Img2";

        _slideshowStagingFolder = FileUtils.GetUsersTempStagingFolder();

        _slideshowTimer.Tick += HandleSlideshowTimerTick;
    }

    public event EventHandler<MediaEventArgs>? MediaChangeEvent;

    public event EventHandler<SlideTransitionEventArgs>? SlideTransitionEvent;

    private bool Image1Populated => _image1.Source != null;

    private bool Image2Populated => _image2.Source != null;

    public void ShowSingleImage(
        string mediaFilePath,
        Guid mediaItemId,
        bool isBlankScreenImage)
    {
        var fadeType = _optionsService.ImageFadeType;

        PlaceImage(
            mediaItemId,
            MediaClassification.Image,
            mediaFilePath,
            isBlankScreenImage,
            fadeType,
            (newMediaId, newMediaClassification) =>
            {
                // starting...
                OnMediaChangeEvent(CreateMediaEventArgs(newMediaId, newMediaClassification, MediaChange.Starting));
            },
            (hiddenMediaId, hiddenMediaClassification) =>
            {
                // stopping...
                OnMediaChangeEvent(CreateMediaEventArgs(hiddenMediaId, hiddenMediaClassification, MediaChange.Stopping));
            },
            (hiddenMediaId, hiddenMediaClassification) =>
            {
                // stopped...
                OnMediaChangeEvent(CreateMediaEventArgs(hiddenMediaId, hiddenMediaClassification, MediaChange.Stopped));
            },
            (newMediaId, newMediaClassification) =>
            {
                // started...
                OnMediaChangeEvent(CreateMediaEventArgs(newMediaId, newMediaClassification, MediaChange.Started));
            });
    }

    public void HideSingleImage(Guid mediaItemId)
    {
        var fadeType = _optionsService.ImageFadeType;
        UnplaceImage(
            mediaItemId,
            MediaClassification.Image,
            fadeType,
            (mediaId, mediaClassification) =>
            {
                // stopping...
                OnMediaChangeEvent(CreateMediaEventArgs(mediaId, mediaClassification, MediaChange.Stopping));
            },
            (mediaId, mediaClassification) =>
            {
                // stopped...
                OnMediaChangeEvent(CreateMediaEventArgs(mediaId, mediaClassification, MediaChange.Stopped));
            });
    }

    public void StartSlideshow(string mediaItemFilePath, Guid mediaItemId)
    {
        lock (_slideshowLock)
        {
            _slideshowTimer.Stop();
            _pendingStopSlideshowId = null;
            _currentSlideshowImageIndex = 0;

            _slideshowGuid = mediaItemId;

            InitFromSlideshowFile(mediaItemFilePath);

            // showing the first slide is a transition too: the slideshow can't move on or be stopped until it's in place.
            _slideshowTransitioning = true;
            if (!DisplaySlide(GetCurrentSlide(), mediaItemId, null, 0, _currentSlideshowImageIndex, SlideDirection.Forward, EndSlideTransition))
            {
                _slideshowTransitioning = false;
                return;
            }

            ConfigureSlideshowAutoPlayTimer();
        }
    }

    public int GotoPreviousSlide() => MoveSlide(SlideDirection.Reverse);

    public int GotoNextSlide() => MoveSlide(SlideDirection.Forward);

    public void StopSlideshow(Guid mediaItemId)
    {
        _slideshowTimer.Stop();

        if (_slideshowTransitioning)
        {
            // the incoming slide isn't in place yet, so there's nothing we can hide. Stop when it is.
            _pendingStopSlideshowId = mediaItemId;
            return;
        }

        _pendingStopSlideshowId = null;

        UnplaceImage(
            mediaItemId,
            MediaClassification.Slideshow,
            ImageFadeType.FadeOut,
            (mediaId, mediaClassification) =>
            {
                // stopping...
                OnMediaChangeEvent(CreateMediaEventArgs(mediaId, mediaClassification, MediaChange.Stopping));
            },
            (mediaId, mediaClassification) =>
            {
                // stopped...
                OnMediaChangeEvent(CreateMediaEventArgs(mediaId, mediaClassification, MediaChange.Stopped));
            });

        _currentSlideshowImageIndex = 0;
        _slides?.Clear();
    }

    public void CacheImageItem(string mediaFilePath)
    {
        if (!_optionsService.CacheImages || string.IsNullOrEmpty(mediaFilePath))
        {
            return;
        }

        // Run caching off the UI thread so large image decoding does not block
        // the initial render of the currently displayed image.
        _ = Task.Run(() =>
        {
            try
            {
                ImageCache.GetImage(mediaFilePath);
            }
            catch (Exception ex)
            {
                // Swallow – caching is opportunistic.
                Log.Logger.Debug(ex, "Background image cache failed {Path}", mediaFilePath);
            }
        });
    }

    private void OnMediaChangeEvent(MediaEventArgs? e)
    {
        if (e != null)
        {
            if (Log.Logger.IsEnabled(LogEventLevel.Verbose))
            {
                Log.Logger.Verbose("Media change: {Type}, {Id}", e.Change, e.MediaItemId);
            }

            MediaChangeEvent?.Invoke(this, e);
        }
    }

    private void OnSlideTransitionEvent(SlideTransitionEventArgs e)
    {
        if (Log.Logger.IsEnabled(LogEventLevel.Verbose))
        {
            Log.Logger.Verbose("Slide change: {Type}, {Id}", e.Transition, e.MediaItemId);
        }

        SlideTransitionEvent?.Invoke(this, e);
    }

    private static MediaEventArgs? CreateMediaEventArgs(Guid id, MediaClassification mediaClassification, MediaChange change)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        return new MediaEventArgs
        {
            MediaItemId = id,
            Classification = mediaClassification,
            Change = change,
        };
    }

    private static SlideTransitionEventArgs CreateSlideTransitionEventArgs(Guid id, SlideTransition change, int oldIndex, int newIndex) =>
        new()
        {
            MediaItemId = id,
            Transition = change,
            OldSlideIndex = oldIndex,
            NewSlideIndex = newIndex,
        };

    private void ShowImageInternal(
        bool isBlankScreenImage,
        ScreenPosition screenPosition,
        string imageFile,
        Image controlToUse,
        Image otherControl,
        ImageFadeType fadeType,
        double fadeTime,
        Action hideCompleted,
        Action showCompleted)
    {
        controlToUse.SetValue(Panel.ZIndexProperty, 1);
        otherControl.SetValue(Panel.ZIndexProperty, 0);

        controlToUse.Stretch = isBlankScreenImage
            ? Stretch.Fill
            : Stretch.Uniform;

        ScreenPositionHelper.SetScreenPosition(
            controlToUse,
            isBlankScreenImage ? new ScreenPosition() : screenPosition);

        if (fadeType == ImageFadeType.CrossFade ||
            fadeType == ImageFadeType.None)
        {
            ShowImageInControl(imageFile, controlToUse, fadeType, fadeTime, showCompleted);
            HideImageInControl(otherControl, fadeType, fadeTime, hideCompleted);
        }
        else
        {
            HideImageInControl(
                otherControl,
                fadeType,
                fadeTime,
                () =>
                {
                    hideCompleted.Invoke();
                    ShowImageInControl(imageFile, controlToUse, fadeType, fadeTime, showCompleted);
                });
        }
    }

    private static void RemoveAnimation(Image imageControl)
    {
        imageControl.BeginAnimation(UIElement.OpacityProperty, null);
        imageControl.Opacity = 1.0;
    }

    private static void HideImageInControl(Image imageCtrl, ImageFadeType fadeType, double fadeTime, Action completed)
    {
        var shouldFadeOut = imageCtrl.Source != null &&
                            (fadeType == ImageFadeType.FadeOut ||
                             fadeType == ImageFadeType.FadeInOut ||
                             fadeType == ImageFadeType.CrossFade);

        if (!shouldFadeOut)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                completed.Invoke();
                imageCtrl.Source = null;
                RemoveAnimation(imageCtrl);
            });
        }
        else
        {
            var fadeOut = new DoubleAnimation
            {
                Duration = TimeSpan.FromSeconds(fadeTime),
                From = 1.0,
                To = 0.0,
            };

            fadeOut.Completed += (_, _) =>
            {
                completed.Invoke();
                imageCtrl.Source = null;
            };

            imageCtrl.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        }
    }

    private void ShowImageInControl(
        string imageFile, Image imageCtrl, ImageFadeType fadeType, double fadeTime, Action completed)
    {
        var shouldFadeIn =
            fadeType == ImageFadeType.FadeIn ||
            fadeType == ImageFadeType.FadeInOut ||
            fadeType == ImageFadeType.CrossFade;

        var imageSrc = _optionsService.CacheImages
            ? ImageCache.GetImage(imageFile)
            : GraphicsUtils.GetBitmapImage(imageFile, ignoreInternalCache: false);

        if (!shouldFadeIn)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                RemoveAnimation(imageCtrl);
                imageCtrl.Source = imageSrc;
                completed.Invoke();
            });
        }
        else
        {
            imageCtrl.Opacity = 0.0;
            imageCtrl.Source = imageSrc;

            // This delay allows us to accommodate large images without the apparent loss of fade-in animation
            // the first time an image is loaded. There must be a better way!
            Task.Delay(10).ContinueWith(_ =>
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    var fadeIn = new DoubleAnimation
                    {
                        // note that the fade in time is longer than fade out - just seems to look better
                        Duration = TimeSpan.FromSeconds(fadeTime * 1.2),
                        From = 0.0,
                        To = 1.0,
                    };

                    fadeIn.Completed += (_, _) => completed();
                    imageCtrl.BeginAnimation(UIElement.OpacityProperty, fadeIn);
                });
            });
        }
    }

    private void InitFromSlideshowFile(string mediaItemFilePath)
    {
        var sf = new SlideFile(mediaItemFilePath);
        if (sf.SlideCount == 0)
        {
            return;
        }

        sf.ExtractImages(GetStagingFolderForSlideshow());

        _slides = sf.GetSlides(includeBitmapImage: false).ToList();
        _shouldLoopSlideshow = sf.IsLooping;
        _autoPlaySlideshow = sf.AutoPlay;
        _autoCloseSlideshow = sf.IsAutoClosing;
        _autoPlaySlideshowDwellTime = sf.DwellTimeMilliseconds;
    }

    private string GetStagingFolderForSlideshow()
    {
        var folder = Path.Combine(_slideshowStagingFolder, _slideshowGuid.ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private void ConfigureSlideshowAutoPlayTimer()
    {
        if (_autoPlaySlideshow)
        {
            var slide = GetCurrentSlide();

            var dwellTimeMillisecs = slide.DwellTimeMilliseconds == 0
                ? _autoPlaySlideshowDwellTime
                : slide.DwellTimeMilliseconds;

            // restart the timer, so the dwell time is counted from now
            _slideshowTimer.Stop();
            _slideshowTimer.Interval = TimeSpan.FromMilliseconds(dwellTimeMillisecs);
            _slideshowTimer.Start();
        }
    }

    private void HandleSlideshowTimerTick(object? sender, EventArgs e)
    {
        _slideshowTimer.Stop();

        if (_slideshowTransitioning || GetSlideshowMediaId() == Guid.Empty)
        {
            // a slow fade can outlast a short dwell time. Try again shortly.
            _slideshowTimer.Interval = TimeSpan.FromMilliseconds(BusyRetryMilliseconds);
            _slideshowTimer.Start();
            return;
        }

        var currentSlideIndex = _currentSlideshowImageIndex;
        var newSlideIndex = MoveSlide(SlideDirection.Forward);

        if (currentSlideIndex == newSlideIndex && _autoCloseSlideshow)
        {
            // reached the end and no looping...
            StopSlideshow(_slideshowGuid);
        }
    }

    /// <summary>
    /// Moves to the next or previous slide. A move is ignored while the previous one is still in progress:
    /// otherwise the two transitions compete for the image controls and the second one is lost, leaving
    /// the slideshow stuck in mid-transition. When the slideshow plays itself, the new slide gets its full dwell time.
    /// </summary>
    /// <param name="direction">The direction to move.</param>
    /// <returns>The index of the current slide.</returns>
    private int MoveSlide(SlideDirection direction)
    {
        lock (_slideshowLock)
        {
            if (_slideshowTransitioning || _slides == null || _slides.Count == 0)
            {
                return _currentSlideshowImageIndex;
            }

            var mediaId = GetSlideshowMediaId();
            if (mediaId == Guid.Empty)
            {
                return _currentSlideshowImageIndex;
            }

            var oldIndex = _currentSlideshowImageIndex;
            var newIndex = direction == SlideDirection.Forward ? oldIndex + 1 : oldIndex - 1;

            if (newIndex < 0)
            {
                newIndex = _shouldLoopSlideshow ? _slides.Count - 1 : 0;
            }
            else if (newIndex > _slides.Count - 1)
            {
                newIndex = _shouldLoopSlideshow ? 0 : _slides.Count - 1;
            }

            if (newIndex == oldIndex)
            {
                return oldIndex;
            }

            _currentSlideshowImageIndex = newIndex;
            _slideshowTransitioning = true;

            if (!DisplaySlide(_slides[newIndex], mediaId, _slides[oldIndex], oldIndex, newIndex, direction, EndSlideTransition))
            {
                _currentSlideshowImageIndex = oldIndex;
                _slideshowTransitioning = false;
                return oldIndex;
            }

            ConfigureSlideshowAutoPlayTimer();
            return newIndex;
        }
    }

    private void EndSlideTransition()
    {
        _slideshowTransitioning = false;

        if (_pendingStopSlideshowId is { } id)
        {
            _pendingStopSlideshowId = null;
            StopSlideshow(id);
        }
    }

    private bool DisplaySlide(
        Slide slide,
        Guid mediaItemId,
        Slide? previousSlide,
        int oldIndex,
        int newIndex,
        SlideDirection direction,
        Action? onTransitionFinished = null)
    {
        ArgumentNullException.ThrowIfNull(slide);
        ArgumentNullException.ThrowIfNull(slide.ArchiveEntryName);

        // The direction comes from the button (or auto-play), not from the slide numbers:
        // looping from the last slide to the first is still moving forward.
        var fadeType = GetSlideFadeType(slide, previousSlide, direction);

        var imageFilePath = Path.Combine(GetStagingFolderForSlideshow(), slide.ArchiveEntryName);

        return PlaceImage(
            mediaItemId,
            MediaClassification.Slideshow,
            imageFilePath,
            false,
            fadeType,
            (newMediaId, newMediaClassification) =>
            {
                // starting...
                if (previousSlide == null)
                {
                    OnMediaChangeEvent(CreateMediaEventArgs(newMediaId, newMediaClassification, MediaChange.Starting));
                }
                else
                {
                    OnSlideTransitionEvent(CreateSlideTransitionEventArgs(mediaItemId, SlideTransition.Started, oldIndex, newIndex));
                }
            },
            (hiddenMediaId, hiddenMediaClassification) =>
            {
                // stopping...
                if (previousSlide == null)
                {
                    OnMediaChangeEvent(CreateMediaEventArgs(hiddenMediaId, hiddenMediaClassification, MediaChange.Stopping));
                }
            },
            (hiddenMediaId, hiddenMediaClassification) =>
            {
                // stopped...
                if (previousSlide == null)
                {
                    OnMediaChangeEvent(CreateMediaEventArgs(hiddenMediaId, hiddenMediaClassification, MediaChange.Stopped));
                }
            },
            (newMediaId, newMediaClassification) =>
            {
                // started...
                if (previousSlide == null)
                {
                    OnMediaChangeEvent(CreateMediaEventArgs(newMediaId, newMediaClassification, MediaChange.Started));
                }
                else
                {
                    OnSlideTransitionEvent(CreateSlideTransitionEventArgs(mediaItemId, SlideTransition.Finished, oldIndex, newIndex));
                }

                onTransitionFinished?.Invoke();
            });
    }

    private ImageFadeType GetSlideFadeType(Slide slide, Slide? previousSlide, SlideDirection direction)
    {
        var thisSlideFadeInType = direction == SlideDirection.Forward
            ? slide.FadeInForward ? ImageFadeType.FadeIn : ImageFadeType.None
            : slide.FadeInReverse ? ImageFadeType.FadeIn : ImageFadeType.None;

        if (previousSlide == null)
        {
            // previous image (if any) is a regular image _not_ a slide
            var regularImageFadeType = _optionsService.ImageFadeType;
            switch (regularImageFadeType)
            {
                case ImageFadeType.CrossFade:
                case ImageFadeType.FadeInOut:
                case ImageFadeType.FadeOut:
                    if (thisSlideFadeInType == ImageFadeType.FadeIn)
                    {
                        return ImageFadeType.CrossFade;
                    }

                    return thisSlideFadeInType;

                default:
                    return thisSlideFadeInType;
            }
        }

        var previousSlideFadeOutType = direction == SlideDirection.Forward
            ? previousSlide.FadeOutForward ? ImageFadeType.FadeOut : ImageFadeType.None
            : previousSlide.FadeOutReverse ? ImageFadeType.FadeOut : ImageFadeType.None;

        if (thisSlideFadeInType == ImageFadeType.FadeIn && previousSlideFadeOutType == ImageFadeType.FadeOut)
        {
            return ImageFadeType.CrossFade;
        }

        if (previousSlideFadeOutType == ImageFadeType.FadeOut)
        {
            return ImageFadeType.FadeOut;
        }

        return thisSlideFadeInType;
    }

    private Slide GetCurrentSlide()
    {
        CheckSlides();
        return _slides![_currentSlideshowImageIndex];
    }

    /// <returns>False if the image can't be shown because both image controls are in use (mid-transition).</returns>
    private bool PlaceImage(
        Guid mediaItemId,
        MediaClassification mediaClassification,
        string imageFilePath,
        bool isBlankScreenImage,
        ImageFadeType fadeType,
        Action<Guid, MediaClassification> onStarting,
        Action<Guid, MediaClassification> onStopping,
        Action<Guid, MediaClassification> onStopped,
        Action<Guid, MediaClassification> onStarted)
    {
        var fadeTime = _optionsService.ImageFadeSpeed.GetFadeSpeedSeconds();

        if (Image1Populated && Image2Populated)
        {
            Log.Logger.Warning("Could not show image {Path}: both image controls are in use", imageFilePath);
            return false;
        }

        onStarting.Invoke(mediaItemId, mediaClassification);

        if (!Image1Populated)
        {
            onStopping.Invoke(_image2MediaItemId, _mediaClassification2);

            ShowImageInternal(
                isBlankScreenImage,
                _optionsService.ImageScreenPosition,
                imageFilePath,
                _image1,
                _image2,
                fadeType,
                fadeTime,
                () =>
                {
                    onStopped.Invoke(_image2MediaItemId, _mediaClassification2);
                    _image2MediaItemId = Guid.Empty;
                    _mediaClassification2 = MediaClassification.Unknown;
                },
                () =>
                {
                    _image1MediaItemId = mediaItemId;
                    _mediaClassification1 = mediaClassification;
                    onStarted.Invoke(_image1MediaItemId, _mediaClassification1);
                });
        }
        else if (!Image2Populated)
        {
            onStopping.Invoke(_image1MediaItemId, _mediaClassification1);

            ShowImageInternal(
                isBlankScreenImage,
                _optionsService.ImageScreenPosition,
                imageFilePath,
                _image2,
                _image1,
                fadeType,
                fadeTime,
                () =>
                {
                    onStopped.Invoke(_image1MediaItemId, _mediaClassification1);
                    _image1MediaItemId = Guid.Empty;
                    _mediaClassification1 = MediaClassification.Unknown;
                },
                () =>
                {
                    _image2MediaItemId = mediaItemId;
                    _mediaClassification2 = mediaClassification;
                    onStarted.Invoke(_image2MediaItemId, _mediaClassification2);
                });
        }

        return true;
    }

    private void UnplaceImage(
        Guid mediaItemId,
        MediaClassification mediaClassification,
        ImageFadeType fadeType,
        Action<Guid, MediaClassification> stopping,
        Action<Guid, MediaClassification> stopped)
    {
        var fadeTime = _optionsService.ImageFadeSpeed.GetFadeSpeedSeconds();

        stopping.Invoke(mediaItemId, mediaClassification);

        if (_image1MediaItemId == mediaItemId && (int)_image1.GetValue(Panel.ZIndexProperty) == 1)
        {
            HideImageInControl(
                _image1,
                fadeType,
                fadeTime,
                () =>
                {
                    stopped.Invoke(mediaItemId, mediaClassification);
                    _image1MediaItemId = Guid.Empty;
                    _mediaClassification1 = MediaClassification.Unknown;
                });
        }

        if (_image2MediaItemId == mediaItemId && (int)_image2.GetValue(Panel.ZIndexProperty) == 1)
        {
            HideImageInControl(
                _image2,
                fadeType,
                fadeTime,
                () =>
                {
                    stopped.Invoke(mediaItemId, mediaClassification);
                    _image2MediaItemId = Guid.Empty;
                    _mediaClassification2 = MediaClassification.Unknown;
                });
        }
    }

    private Guid GetSlideshowMediaId()
    {
        if (Image1Populated && _mediaClassification1 == MediaClassification.Slideshow)
        {
            return _image1MediaItemId;
        }

        if (Image2Populated && _mediaClassification2 == MediaClassification.Slideshow)
        {
            return _image2MediaItemId;
        }

        return Guid.Empty;
    }

    private void CheckSlides()
    {
        if (_slides == null)
        {
            throw new NotSupportedException("Slides not initialised!");
        }
    }
}
