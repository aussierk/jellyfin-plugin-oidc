using System;

namespace Jellyfin.Plugin.OIDC.Services;

/// A refused sign-in whose message is safe, and meant, to be shown to the person signing in.
public class SsoDeniedException : InvalidOperationException
{
    public SsoDeniedException(string message)
        : base(message)
    {
    }

    public SsoDeniedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
