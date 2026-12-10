using System;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.OIDC.Services;

/// The base-path rules for the address browsers reach this server at, shared by every endpoint
/// that builds a URL from it. An override is used as typed; a detected address gets the path base
/// only when it lacks it.
internal static class PublicAddress
{
    /// The ServerBaseUrl override when it is an http(s) URL, else null.
    public static string? Override(string? serverBaseUrl)
        => AuthorityGuard.TryParseHttpUrl(serverBaseUrl, out _) ? serverBaseUrl : null;

    /// The path in front of the plugin's routes: the override's if set (a proxy may add Jellyfin's
    /// base path itself), else the request's. Empty is root-relative.
    public static string BasePath(string? serverBaseUrl, PathString requestPathBase)
        => AuthorityGuard.TryParseHttpUrl(serverBaseUrl, out var url)
            ? url.AbsolutePath.TrimEnd('/')
            : requestPathBase.Value ?? string.Empty;

    /// A detected address with the request's path base appended, unless it already ends with it.
    public static string WithPathBase(string detectedBaseUrl, PathString requestPathBase)
    {
        var baseUrl = detectedBaseUrl.TrimEnd('/');
        var pathBase = requestPathBase.ToUriComponent().TrimEnd('/');
        return new Uri(baseUrl).AbsolutePath.TrimEnd('/').EndsWith(pathBase, StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + pathBase;
    }
}
