using System;
using System.Linq;
using HtmlAgilityPack;
using OnlyM.Core.Extensions;
using Serilog;

namespace OnlyM.Core.Utils;

internal static class FaviconHelper
{
    public static byte[]? GetIconImage(string? websiteUrl) =>
        GetIconImage(websiteUrl, GetFaviconUrlFromHtml(websiteUrl)) ??
        GetIconImage(websiteUrl, GetFaviconUrlFromRoot(websiteUrl));

    private static byte[]? GetIconImage(string? websiteUrl, string? iconUrl)
    {
        if (websiteUrl == null || iconUrl == null)
        {
            return null;
        }

        try
        {
            var uri = new Uri(iconUrl, UriKind.RelativeOrAbsolute);
            if (!uri.IsAbsoluteUri)
            {
                var rootUrl = GetRootUrl(websiteUrl);
                if (rootUrl == null)
                {
                    return null;
                }

                iconUrl = uri.ToAbsolute(rootUrl);
            }

            return iconUrl == null ? null : WebUtils.DownloadData(new Uri(iconUrl));
        }
        catch (Exception ex)
        {
            Log.Logger.Warning(ex, "Could not load Fav Icon");
            return null;
        }
    }

    private static string? GetRootUrl(string? websiteUrl)
    {
        if (websiteUrl == null)
        {
            return null;
        }

        var uri = new Uri(websiteUrl);
        if (uri.HostNameType == UriHostNameType.Dns)
        {
            return $"{(uri.Scheme == "https" ? "https" : "http")}://{uri.Host}/";
        }

        return null;
    }

    private static string? GetFaviconUrlFromRoot(string? websiteUrl)
    {
        if (websiteUrl == null)
        {
            return null;
        }

        var uri = new Uri(websiteUrl);
        if (uri.HostNameType == UriHostNameType.Dns)
        {
            var icon = $"{(uri.Scheme == "https" ? "https" : "http")}://{uri.Host}/favicon.ico";
            if (WebUtils.UrlExists(new Uri(icon)))
            {
                return icon;
            }
        }

        return null;
    }

    private static string? GetFaviconUrlFromHtml(string? websiteUrl)
    {
        if (websiteUrl == null)
        {
            return null;
        }

        var pageHtml = WebUtils.DownloadString(new Uri(websiteUrl));
        var htmlDocument = new HtmlDocument();
        htmlDocument.LoadHtml(pageHtml);

        var appleIcon = htmlDocument.DocumentNode.SelectNodes("//link[contains(@rel, 'apple-touch-icon')]");
        if (appleIcon != null && appleIcon.Count > 0)
        {
            var favicon = appleIcon.First();
            var icon = favicon.GetAttributeValue("href", string.Empty);
            if (!string.IsNullOrWhiteSpace(icon))
            {
                return icon;
            }
        }

        var elements = htmlDocument.DocumentNode.SelectNodes("//link[contains(@rel, 'icon')]");
        if (elements != null && elements.Count > 0)
        {
            var favicon = elements.First();
            var icon = favicon.GetAttributeValue("href", string.Empty);
            if (!string.IsNullOrWhiteSpace(icon))
            {
                return icon;
            }
        }

        return null;
    }
}
