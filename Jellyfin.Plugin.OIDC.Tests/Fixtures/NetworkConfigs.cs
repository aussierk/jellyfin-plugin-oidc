using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using NSubstitute;

namespace Jellyfin.Plugin.OIDC.Tests.Fixtures;

internal static class NetworkConfigs
{
    /// A configuration manager whose network settings carry the given published server URLs.
    public static IServerConfigurationManager For(params string[] publishedUris)
    {
        var config = Substitute.For<IServerConfigurationManager>();
        config.GetConfiguration("network").Returns(new NetworkConfiguration { PublishedServerUriBySubnet = publishedUris });
        return config;
    }
}
