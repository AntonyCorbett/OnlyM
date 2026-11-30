// Ignore Spelling: Utils Bmp ffmpeg Srt

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PhotoSauce.MagicScaler;
using Serilog;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using Svg;
using TagLib.Image;
using Color = SixLabors.ImageSharp.Color;
using Image = SixLabors.ImageSharp.Image;
using SizeF = System.Drawing.SizeF;

namespace OnlyM.CoreSys;

public static class GraphicsUtils
{
    private const int WinCodecErrorComponentNotFound = unchecked((int)0x88982F50);
    private const int WinCodecErrorComponentInitFail = unchecked((int)0x88982F51);

    // One-time HEIC codec missing detection.
    public static event EventHandler? HeicCodecMissingDetected;

    private static readonly Lock TagLibLocker = new();
    private static bool _heicCodecMissingRaised;

    public static bool AutoRotateIfRequired(string? itemFilePath)
    {
        if (itemFilePath == null)
        {
            return false;
        }

        try
        {
            if (ImageRequiresRotation(itemFilePath))
            {
                var settings = new ProcessImageSettings { OrientationMode = OrientationMode.Normalize };

                using var outStream = new MemoryStream();
                MagicImageProcessor.ProcessImage(itemFilePath, outStream, settings);
                outStream.Seek(0L, SeekOrigin.Begin);
                System.IO.File.WriteAllBytes(itemFilePath, outStream.ToArray());
            }
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not auto-rotate image {Path}", itemFilePath);
        }

        return false;
    }

    public static BitmapSource? GetImageAutoRotatedAndResized(
        string itemFilePath, int width, int height)
    {
        var bytes = GetRawImageAutoRotatedAndResized(itemFilePath, width, height);
        return bytes == null ? null : ByteArrayToImage(bytes);
    }

    public static byte[]? GetRawImageAutoRotatedAndResized(
        string itemFilePath, int width, int height)
    {
        // The image is rotated as it is read, according to its EXIF orientation. The file itself is left alone.
        try
        {
            if (IsSvgFormat(itemFilePath))
            {
                using var ms = InternalGetSvgImageStream(itemFilePath, width, height);
                return ms?.ToArray();
            }

            if (IsWebPFormat(itemFilePath))
            {
                using var image = Image.Load(itemFilePath);

                image.Mutate(c => c.AutoOrient().Resize(new ResizeOptions()
                {
                    PadColor = Color.Black,
                    Size = new SixLabors.ImageSharp.Size(width, height),
                    Mode = ResizeMode.Pad
                }));

                using var memoryStream = new MemoryStream();

                image.SaveAsBmp(memoryStream);
                return memoryStream.ToArray();
            }

            // HEIC/HEIF: rely on WIC via MagicScaler (no special case needed). If codec absent this will throw and be logged.
            var settings = new ProcessImageSettings
            {
                Width = width,
                Height = height,
                ResizeMode = CropScaleMode.Pad,
                MatteColor = System.Drawing.Color.Black,
                OrientationMode = OrientationMode.Normalize,
            };

            using var outStream = new MemoryStream();
            MagicImageProcessor.ProcessImage(itemFilePath, outStream, settings);
            outStream.Seek(0L, SeekOrigin.Begin);
            return outStream.ToArray();
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not auto-rotate and resize image {Path}", itemFilePath);
        }

        return null;
    }

    /// <summary>
    /// Resizes an encoded image to exactly <paramref name="width"/> x <paramref name="height"/>, padding with black
    /// (as <see cref="GetRawImageAutoRotatedAndResized"/> does for a file).
    /// </summary>
    /// <param name="imageData">The encoded image, e.g. PNG or JPEG.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <returns>The resized image, or null if it couldn't be read.</returns>
    public static byte[]? GetRawImageResized(byte[] imageData, int width, int height)
    {
        try
        {
            var settings = new ProcessImageSettings
            {
                Width = width,
                Height = height,
                ResizeMode = CropScaleMode.Pad,
                MatteColor = System.Drawing.Color.Black
            };

            using var inStream = new MemoryStream(imageData);
            using var outStream = new MemoryStream();
            MagicImageProcessor.ProcessImage(inStream, outStream, settings);
            return outStream.ToArray();
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not resize image");
        }

        return null;
    }

    public static BitmapSource? Downsize(string imageFilePath, int maxImageWidth, int maxImageHeight, bool ignoreInternalCache)
    {
        // Pass the target width as a decode hint so WIC decodes at display resolution
        // rather than full source resolution. Without this, a 20MP image decoded via
        // BitmapImage allocates ~80 MB of WIC unmanaged memory even when the caller
        // only needs a 1920-wide rendition.
        var image = GetBitmapImage(imageFilePath, ignoreInternalCache, decodePixelWidth: maxImageWidth);
        return Downsize(image, maxImageWidth, maxImageHeight);
    }

    public static BitmapSource? Downsize(
        BitmapSource? image,
        int maxImageWidth,
        int maxImageHeight)
    {
        if (image == null)
        {
            return null;
        }

        var factorWidth = (double)maxImageWidth / image.PixelWidth;
        var factorHeight = (double)maxImageHeight / image.PixelHeight;

        if (factorHeight >= 1 && factorWidth >= 1)
        {
            return image;
        }

        var factor = Math.Min(factorWidth, factorHeight);

        return new TransformedBitmap(image, new ScaleTransform(factor, factor));
    }

    public static byte[]? CreateThumbnailOfImage(string path, int maxPixelDimension)
    {
        if (!System.IO.File.Exists(path))
        {
            return null;
        }

        if (IsWebPFormat(path))
        {
            return CreateThumbnailOfWebPImage(path, maxPixelDimension);
        }

        if (IsSvgFormat(path))
        {
            return CreateThumbnailOfSvgImage(path, maxPixelDimension);
        }

        if (IsHeicFormat(path))
        {
            try
            {
                // Use MagicScaler/WIC path (covers scaling + orientation with extensions installed).
                var settings = new ProcessImageSettings
                {
                    Width = maxPixelDimension,
                    Height = maxPixelDimension,
                    ResizeMode = CropScaleMode.Max,
                    MatteColor = System.Drawing.Color.Black
                };

                using var ms = new MemoryStream();
                MagicImageProcessor.ProcessImage(path, ms, settings);
                ms.Position = 0;
                return ms.ToArray();
            }
            catch (Exception ex)
            {
                RaiseHeicCodecMissingIfNeeded(ex);
                Log.Logger.Warning(ex, "Could not decode HEIC/HEIF image {Path}", path);
                return null; // Do not fall through to GDI+ (unsupported).
            }
        }

        // MagicScaler streams JPEG/PNG/TIFF/BMP in tiles without loading the full
        // source into memory — critical for x86 where a single large Bitmap(path)
        // can exhaust the 2 GB virtual address space. GDI+ is the fallback only.
        try
        {
            var settings = new ProcessImageSettings
            {
                Width = maxPixelDimension,
                Height = maxPixelDimension,
                ResizeMode = CropScaleMode.Max,
                MatteColor = System.Drawing.Color.Black
            };

            using var ms = new MemoryStream();
            MagicImageProcessor.ProcessImage(path, ms, settings);
            ms.Position = 0;
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            Log.Logger.Warning(ex, "MagicScaler failed for {Path}, falling back to GDI+", path);
        }

        return CreateThumbnailOfNativeImage(path, maxPixelDimension);
    }

    public static byte[]? ImageSourceToJpegBytes(ImageSource? imageSource) => ImageSourceToBytes(new JpegBitmapEncoder(), imageSource);

    public static byte[]? ImageSourceToBytes(BitmapEncoder encoder, ImageSource? imageSource)
    {
        byte[]? bytes = null;

        if (imageSource is BitmapSource bitmapSource)
        {
            encoder.Frames.Add(BitmapFrame.Create(bitmapSource));

            using var stream = new MemoryStream();
            encoder.Save(stream);
            bytes = stream.ToArray();
        }

        return bytes;
    }

    /// <summary>
    /// Scales the image down to fit within <paramref name="maxPixelDimension"/> (never up) and encodes it.
    /// </summary>
    /// <param name="srcBmp">The source image.</param>
    /// <param name="maxPixelDimension">The maximum width or height in pixels.</param>
    /// <param name="encoder">The encoder to use (a new one per call). PNG if null.</param>
    /// <returns>The encoded image.</returns>
    public static byte[] CreateThumbnailOfImage(BitmapImage srcBmp, int maxPixelDimension, BitmapEncoder? encoder = null)
    {
        encoder ??= new PngBitmapEncoder();

        var factor = Math.Min(
            (double)maxPixelDimension / srcBmp.PixelWidth,
            (double)maxPixelDimension / srcBmp.PixelHeight);

        BitmapSource source = factor >= 1
            ? srcBmp
            : new TransformedBitmap(srcBmp, new ScaleTransform(factor, factor));

        using var memoryStream = new MemoryStream();
        encoder.Frames.Add(BitmapFrame.Create(source));
        encoder.Save(memoryStream);
        return memoryStream.ToArray();
    }

    public static BitmapImage BitmapToBitmapImage(Bitmap src)
    {
        using var ms = new MemoryStream();
        src.Save(ms, ImageFormat.Bmp);
        ms.Seek(0, SeekOrigin.Begin);

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();

        return image;
    }

    public static BitmapImage? ByteArrayToImage(byte[]? imageData)
    {
        if (imageData == null)
        {
            return null;
        }

        var img = new BitmapImage();
        using var ms = new MemoryStream(imageData);

        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad; // force full load now
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze(); // make it cross-thread safe

        return img;
    }

    public static BitmapImage? GetBitmapImage(string imageFile, bool ignoreInternalCache, int decodePixelWidth = 0)
    {
        BitmapImage? bmp;

        try
        {
            bmp = InternalGetBitmapImage(imageFile, ignoreColorProfile: false, ignoreInternalCache, decodePixelWidth);
        }
        catch (ArgumentException)
        {
            // probably colour profile corruption
            bmp = InternalGetBitmapImage(imageFile, ignoreColorProfile: true, ignoreInternalCache, decodePixelWidth);
        }

        return bmp;
    }

    /// <summary>
    /// Creates the thumbnail for the specified video.
    /// </summary>
    /// <param name="originalPath">The original video path.</param>
    /// <param name="ffmpegFolder">The ffmpeg installation folder.</param>
    /// <param name="tempFolder">Temp folder for thumbnail images.</param>
    /// <param name="useEmbeddedWhereAvailable">Use an embedded thumbnail if available.</param>
    /// <returns>The temporary thumbnail image file.</returns>
    public static string? CreateThumbnailForVideo(
        string originalPath,
        string ffmpegFolder,
        string tempFolder,
        bool useEmbeddedWhereAvailable)
    {
        if (useEmbeddedWhereAvailable)
        {
            try
            {
                var result = CreateEmbeddedThumbnailForVideo(originalPath, ffmpegFolder, tempFolder);
                if (result != null && System.IO.File.Exists(result))
                {
                    return result;
                }

                Log.Logger.Debug("Embedded thumbnail unavailable for video: {Path}", originalPath);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Embedded thumbnail unavailable for video: {Path}", originalPath);
            }
        }

        try
        {
            return CreateFFMpegThumbnailForVideo(originalPath, ffmpegFolder, tempFolder);
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not create thumbnail for video: {Path}", originalPath);
        }

        return null;
    }

    public static bool GenerateSubtitleFile(string ffmpegFolder, string videoFilePath, string destinationSrtFilePath)
    {
        try
        {
            var arguments = new StringBuilder();

            arguments.Append("-i ");
            arguments.Append('\"');
            arguments.Append(videoFilePath);
            arguments.Append("\" ");
            arguments.Append("-map 0:s:0 ");
            arguments.Append('\"');
            arguments.Append(destinationSrtFilePath);
            arguments.Append("\" -y");

            ExecuteFFMpeg(ffmpegFolder, arguments.ToString());

            return System.IO.File.Exists(destinationSrtFilePath);
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not create subtitle file for video: {Path}", videoFilePath);
        }

        return false;
    }

    /// <summary>
    /// Creates a large version of the video's thumbnail: the same picture (the embedded thumbnail if
    /// <paramref name="useEmbeddedWhereAvailable"/> and the video has one, else the frame ffmpeg's "thumbnail"
    /// filter picks), scaled down to fit within <paramref name="maxPixelDimension"/> but never up.
    /// </summary>
    /// <param name="originalPath">The original video path.</param>
    /// <param name="ffmpegFolder">The ffmpeg installation folder.</param>
    /// <param name="tempFolder">Temp folder for intermediate images.</param>
    /// <param name="useEmbeddedWhereAvailable">Use an embedded thumbnail if available.</param>
    /// <param name="maxPixelDimension">The maximum width or height in pixels.</param>
    /// <returns>The image (JPEG), or null if none could be made.</returns>
    public static byte[]? CreatePreviewForVideo(
        string originalPath,
        string ffmpegFolder,
        string tempFolder,
        bool useEmbeddedWhereAvailable,
        int maxPixelDimension)
    {
        // A unique name, so it can't collide with a thumbnail being made for the same video
        var tempPath = Path.Combine(tempFolder, Guid.NewGuid().ToString("N") + ".jpg");

        try
        {
            if (useEmbeddedWhereAvailable)
            {
                try
                {
                    if (ExecuteFFMpeg(ffmpegFolder, BuildEmbeddedThumbnailArguments(originalPath, tempPath)) &&
                        System.IO.File.Exists(tempPath))
                    {
                        var bytes = CreateThumbnailOfImage(tempPath, maxPixelDimension);
                        if (bytes is { Length: > 0 })
                        {
                            return bytes;
                        }
                    }

                    Log.Logger.Debug("Embedded thumbnail unavailable for video preview: {Path}", originalPath);
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "Embedded thumbnail unavailable for video preview: {Path}", originalPath);
                }

                TryDeleteFile(tempPath);
            }

            // The filter picks the frame before scaling, so this is the same frame as the ordinary thumbnail
            var max = maxPixelDimension.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var scale = $"scale='min({max},iw)':'min({max},ih)':force_original_aspect_ratio=decrease";
            ExecuteFFMpeg(ffmpegFolder, BuildFrameThumbnailArguments(originalPath, tempPath, scale, "-q:v 3 "));

            return System.IO.File.Exists(tempPath)
                ? System.IO.File.ReadAllBytes(tempPath)
                : null;
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not create preview for video: {Path}", originalPath);
            return null;
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            System.IO.File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Logger.Debug(ex, "Could not delete temp file {File}", path);
        }
    }

    // ReSharper disable once InconsistentNaming
    private static string? CreateFFMpegThumbnailForVideo(
        string originalPath, string ffmpegFolder, string tempFolder)
    {
        var tempThumbnailPath = GetTempVideoThumbnailFileName(originalPath, tempFolder);
        if (tempThumbnailPath == null)
        {
            return null;
        }

        ExecuteFFMpeg(ffmpegFolder, BuildFrameThumbnailArguments(originalPath, tempThumbnailPath, "scale=320:-1"));

        return System.IO.File.Exists(tempThumbnailPath)
            ? tempThumbnailPath
            : null;
    }

    private static string? CreateEmbeddedThumbnailForVideo(
        string originalPath, string ffmpegFolder, string tempFolder)
    {
        var tempThumbnailPath = GetTempVideoThumbnailFileName(originalPath, tempFolder);
        if (tempThumbnailPath == null)
        {
            return null;
        }

        return ExecuteFFMpeg(ffmpegFolder, BuildEmbeddedThumbnailArguments(originalPath, tempThumbnailPath))
            ? tempThumbnailPath
            : null;
    }

    // Uses the ffmpeg "thumbnail" filter to pick a representative frame, then scales it.
    private static string BuildFrameThumbnailArguments(
        string originalPath, string outputPath, string scaleFilter, string extraOutputOptions = "")
    {
        var arguments = new StringBuilder();

        arguments.Append("-i ");
        arguments.Append('\"');
        arguments.Append(originalPath);
        arguments.Append("\" ");
        arguments.Append("-vf \"thumbnail,");
        arguments.Append(scaleFilter);
        arguments.Append("\" -y -frames:v 1 ");
        arguments.Append(extraOutputOptions);
        arguments.Append('\"');
        arguments.Append(outputPath);
        arguments.Append("\" ");

        return arguments.ToString();
    }

    // Gets the internal thumbnail provided in the video itself.
    private static string BuildEmbeddedThumbnailArguments(string originalPath, string outputPath)
    {
        var arguments = new StringBuilder();
        arguments.Append("-i ");
        arguments.Append('\"');
        arguments.Append(originalPath);
        arguments.Append("\" ");
        arguments.Append("-map 0 -map -V -map -d -map -s -map -t -map -a -y ");
        arguments.Append('\"');
        arguments.Append(outputPath);
        arguments.Append("\" ");

        return arguments.ToString();
    }

    // ReSharper disable once InconsistentNaming
    private static bool ExecuteFFMpeg(string ffmpegFolder, string arguments)
    {
        Log.Logger.Debug("Executing ffmpeg with args = {Args}", arguments);

        var ffmpegPath = Path.Combine(ffmpegFolder, "ffmpeg.exe");

        var p = new Process
        {
            StartInfo =
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                FileName = ffmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };

        using (p)
        {
            p.Start();

            p.BeginOutputReadLine();
            p.StandardError.ReadToEnd();

            var rv = p.WaitForExit(5000);
            if (!p.HasExited)
            {
                p.Kill();
            }

            Log.Logger.Debug("Ffmpeg return code = {rv}", rv);

            return rv;
        }
    }

    private static string? GetTempVideoThumbnailFileName(string originalFilePath, string tempThumbnailFolder)
    {
        var origFileName = Path.GetFileName(originalFilePath);

        return string.IsNullOrEmpty(origFileName)
            ? null
            : Path.Combine(tempThumbnailFolder, Path.ChangeExtension(origFileName, ".png"));
    }

    private static bool ImageRequiresRotation(string imageFilePath)
    {
        if (IsWebPFormat(imageFilePath) || IsSvgFormat(imageFilePath) || IsHeicFormat(imageFilePath))
        {
            // can't retrieve this metadata
            return false;
        }

        try
        {
            // The TagLib call below is not thread-safe
            lock (TagLibLocker)
            {
                using var tf = TagLib.File.Create(imageFilePath);
                tf.Mode = TagLib.File.AccessMode.Read;

                using var imageFile = tf as TagLib.Image.File;
                if (imageFile != null)
                {
                    // see here for Exif discussion:
                    // http://sylvana.net/jpegcrop/exif_orientation.html
                    // https://www.daveperrett.com/articles/2012/07/28/exif-orientation-handling-is-a-ghetto/
                    var orientation = imageFile.ImageTag.Orientation;

                    return orientation != ImageOrientation.None &&
                           orientation != ImageOrientation.TopLeft;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not determine image orientation");
        }

        return false;
    }

    private static BitmapImage? InternalGetBitmapImage(
        string imageFile, bool ignoreColorProfile, bool ignoreInternalCache = false, int decodePixelWidth = 0)
    {
        if (IsSvgFormat(imageFile))
        {
            // choose a reasonable default size.

            const int width = 1280;
            const int height = 720;

            return InternalGetSvgImage(imageFile, width, height);
        }

        var bmp = new BitmapImage();

        bmp.BeginInit();

        if (ignoreColorProfile)
        {
            bmp.CreateOptions |= BitmapCreateOptions.IgnoreColorProfile;
        }

        if (ignoreInternalCache)
        {
            bmp.CreateOptions |= BitmapCreateOptions.IgnoreImageCache;
        }

        if (decodePixelWidth > 0)
        {
            // Tell WIC to decode at this width (aspect ratio is preserved).
            // Avoids decoding a full-resolution source image — e.g. a 20 MP photo
            // that would otherwise occupy ~80 MB of WIC unmanaged memory.
            bmp.DecodePixelWidth = decodePixelWidth;
        }

        // BitmapCacheOption.OnLoad prevents the source image file remaining
        // in use when the bitmap is used as an ImageSource.

        bmp.CacheOption = BitmapCacheOption.OnLoad;

        bmp.UriSource = new Uri(imageFile);
        bmp.EndInit();

        return bmp;
    }

    private static bool IsWebPFormat(string path) =>
        !string.IsNullOrWhiteSpace(path) && path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);

    private static bool IsSvgFormat(string path) =>
        !string.IsNullOrWhiteSpace(path) && path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);

    private static bool IsHeicFormat(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (path.EndsWith(".heic", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".heif", StringComparison.OrdinalIgnoreCase));

    private static byte[] CreateThumbnailOfWebPImage(string path, int maxPixelDimension)
    {
        byte[] result;

        using (var image = Image.Load(path))
        {
            var newSize = image.Width > image.Height
                ? new SizeF(maxPixelDimension, maxPixelDimension * (float)image.Height / image.Width)
                : new SizeF(maxPixelDimension * (float)image.Width / image.Height, maxPixelDimension);

            image.Mutate(c => c.Resize((int)newSize.Width, (int)newSize.Height));

            using var memoryStream = new MemoryStream();
            image.SaveAsBmp(memoryStream);
            result = memoryStream.ToArray();
        }

        return result;
    }

    private static byte[]? CreateThumbnailOfSvgImage(string path, int maxPixelDimension)
    {
        using var ms = InternalGetSvgImageStream(path, maxPixelDimension, maxPixelDimension);
        return ms?.ToArray();
    }

    private static byte[] CreateThumbnailOfNativeImage(string path, int maxPixelDimension)
    {
        byte[] result;

        using (var srcBmp = new Bitmap(path))
        {
            var newSize = srcBmp.Width > srcBmp.Height
                ? new SizeF(maxPixelDimension, maxPixelDimension * (float)srcBmp.Height / srcBmp.Width)
                : new SizeF(maxPixelDimension * (float)srcBmp.Width / srcBmp.Height, maxPixelDimension);

            using var target = new Bitmap((int)newSize.Width, (int)newSize.Height);
            using var graphics = Graphics.FromImage(target);

            graphics.CompositingQuality = CompositingQuality.HighSpeed;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.DrawImage(srcBmp, 0, 0, newSize.Width, newSize.Height);

            using var memoryStream = new MemoryStream();
            target.Save(memoryStream, ImageFormat.Jpeg);
            result = memoryStream.ToArray();
        }

        return result;
    }

    private static BitmapImage? InternalGetSvgImage(string imageFile, int maxWidth, int maxHeight)
    {
        using var ms = InternalGetSvgImageStream(imageFile, maxWidth, maxHeight);
        return ByteArrayToImage(ms?.ToArray());
    }

    private static Bitmap ScaleImage(Bitmap image, int maxWidth, int maxHeight)
    {
        var ratioX = (double)maxWidth / image.Width;
        var ratioY = (double)maxHeight / image.Height;
        var ratio = Math.Min(ratioX, ratioY);

        var newWidth = (int)(image.Width * ratio);
        var newHeight = (int)(image.Height * ratio);

        var newImage = new Bitmap(maxWidth, maxHeight);
        using (var graphics = Graphics.FromImage(newImage))
        {
            var y = (maxHeight / 2) - (newHeight / 2);
            var x = (maxWidth / 2) - (newWidth / 2);

            graphics.DrawImage(image, x, y, newWidth, newHeight);
        }

        return newImage;
    }

    private static MemoryStream? InternalGetSvgImageStream(string imageFile, int maxWidth, int maxHeight)
    {
        try
        {
            var svgDoc = SvgDocument.Open(imageFile);

            const int reasonablePixelHeight = 720;

            svgDoc.ShapeRendering = SvgShapeRendering.Auto;
            using var svgAsBmp = ScaleImage(svgDoc.Draw(0, reasonablePixelHeight), maxWidth, maxHeight);

            using var sizedBmp = new Bitmap(maxWidth, maxHeight);

            using var g = Graphics.FromImage(sizedBmp);
            g.FillRectangle(new SolidBrush(System.Drawing.Color.White), 0, 0, maxWidth, maxHeight);
            g.DrawImage(svgAsBmp, new System.Drawing.Point(0, 0));

            var memoryStream = new MemoryStream();
            sizedBmp.Save(memoryStream, ImageFormat.Jpeg);

            return memoryStream;
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Could not load SVG image {FileName}", imageFile);
            return null;
        }
    }

    private static void RaiseHeicCodecMissingIfNeeded(Exception ex)
    {
        if (_heicCodecMissingRaised)
        {
            return;
        }

        if (ex is COMException ce &&
            (ce.HResult == WinCodecErrorComponentNotFound || ce.HResult == WinCodecErrorComponentInitFail))
        {
            _heicCodecMissingRaised = true;
            Log.Logger.Warning("HEIC/HEIF Windows codec not installed. Prompting user once this session.");
            HeicCodecMissingDetected?.Invoke(null, EventArgs.Empty);
        }
    }
}
