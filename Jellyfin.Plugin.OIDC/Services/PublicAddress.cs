using System;
using System.Collections.Generic;
using System.Linq;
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

    /// The published server URL (Jellyfin's "name=url" entries) matching the address the browser used,
    /// else null. Scheme and port must match, except that an http request without a port also matches
    /// an https entry on 443: a TLS-terminating proxy makes the request itself look like plain http.
    /// Only an address the admin published can be returned, so a forged Host can't steer the callback.
    public static string? MatchPublished(IEnumerable<string?>? entries, string scheme, HostString host)
    {
        if (entries == null || !host.HasValue
            || !Uri.TryCreate($"{scheme}://{host}", UriKind.Absolute, out var requested))
        {
            return null;
        }

        var sameHost = entries
            .Select(UrlOf)
            .Where(u => u != null)
            .Select(u => (Url: u!, Uri: new Uri(u!)))
            .Where(p => string.Equals(p.Uri.Host, requested.Host, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var match = sameHost.FirstOrDefault(p => p.Uri.Scheme == requested.Scheme && p.Uri.Port == requested.Port);
        if (match.Url == null && requested.Scheme == Uri.UriSchemeHttp && host.Port == null)
        {
            match = sameHost.FirstOrDefault(p => p.Uri.Scheme == Uri.UriSchemeHttps && p.Uri.Port == 443);
        }

        return match.Url;
    }

    /// The address the browser used: the proxy's forwarded host and scheme when sent, else the request's.
    public static (string Scheme, HostString Host) RequestedAddress(HttpRequest request)
    {
        var scheme = First(request.Headers["X-Forwarded-Proto"]) ?? request.Scheme;
        var forwardedHost = First(request.Headers["X-Forwarded-Host"]);
        return (scheme, string.IsNullOrEmpty(forwardedHost) ? request.Host : new HostString(forwardedHost));

        static string? First(Microsoft.Extensions.Primitives.StringValues values)
            => values.FirstOrDefault()?.Split(',')[0].Trim();
    }

    /// Whether the request carries a reverse proxy's forwarding headers. Forgeable, which is fine: it
    /// only chooses between published URLs.
    public static bool IsProxied(IHeaderDictionary headers)
        => headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("X-Forwarded-Host")
            || headers.ContainsKey("X-Forwarded-Proto") || headers.ContainsKey("Forwarded");

    // An entry is "name=url" or a bare url; a bare url may itself contain '='.
    private static string? UrlOf(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return null;
        }

        var text = entry.Trim();
        if (!AuthorityGuard.TryParseHttpUrl(text, out _))
        {
            text = text[(text.IndexOf('=') + 1)..].Trim();
        }

        if (!AuthorityGuard.TryParseHttpUrl(text, out var url))
        {
            return null;
        }

        // Host, port and path only: userinfo, a query or a fragment can't belong in a base address.
        return $"{url.Scheme}://{url.Authority}{url.AbsolutePath.TrimEnd('/')}";
    }
}
