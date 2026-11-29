using System;
using OnlyM.Core.Models;

namespace OnlyM.Core.Services.Media;

public interface IThumbnailService
{
    event EventHandler ThumbnailsPurgedEvent;

    byte[]? GetThumbnail(
        string originalPath,
        string ffmpegFolder,
        MediaClassification mediaClassification,
        long originalLastChanged,
        out bool foundInCache);

    /// <summary>
    /// Gets a large version of the item's thumbnail (the same picture, scaled to fit within
    /// <paramref name="maxPixelDimension"/> but never up) for images, video and slideshows. Not cached.
    /// </summary>
    /// <param name="originalPath">The media file.</param>
    /// <param name="ffmpegFolder">The ffmpeg installation folder.</param>
    /// <param name="mediaClassification">The media type.</param>
    /// <param name="maxPixelDimension">The maximum width or height in pixels.</param>
    /// <returns>The image, or null for other media types or if it couldn't be made.</returns>
    byte[]? GetPreview(
        string originalPath,
        string ffmpegFolder,
        MediaClassification mediaClassification,
        int maxPixelDimension);

    void ClearThumbCache();
}
