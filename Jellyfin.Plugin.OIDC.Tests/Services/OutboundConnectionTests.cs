using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Duende.IdentityModel.Client;
using Jellyfin.Plugin.OIDC.Configuration;
using Jellyfin.Plugin.OIDC.Services;
using Jellyfin.Plugin.OIDC.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.OIDC.Tests.Services;

[Xunit.Collection("OidcPlugin")]
public class OutboundConnectionTests
{
    public OutboundConnectionTests(PluginTestFixture fixture) => fixture.SetConfiguration(new PluginConfiguration());

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task HttpThroughProxy_IsSentToTheProxy(string proxyHost)
    {
        using var listener = Listen(out var port);
        var served = ServeOnceAsync(listener, "200 OK");
        using var http = await ProxiedClientAsync("http://8.8.8.8/discovery", $"http://{proxyHost}:{port}");

        using var response = await http.GetAsync("http://8.8.8.8/discovery");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("GET http://8.8.8.8/discovery ", await served);
    }

    [Fact]
    public async Task HttpsThroughProxy_OpensATunnelAtTheProxy()
    {
        using var listener = Listen(out var port);
        var served = ServeOnceAsync(listener, "502 Bad Gateway");
        using var http = await ProxiedClientAsync("https://8.8.8.8/token", $"http://127.0.0.1:{port}");

        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("https://8.8.8.8/token"));

        Assert.StartsWith("CONNECT 8.8.8.8:443 ", await served);
    }

    [Fact]
    public async Task DirectClient_DoesNotFollowRedirects()
    {
        using var listener = Listen(out var port);
        var served = ServeOnceAsync(listener, "302 Found\r\nLocation: http://127.0.0.1:1/elsewhere");
        using var http = await ClientAsync($"http://127.0.0.1:{port}/discovery", new WebProxy(), allowLoopback: true);

        using var response = await http.GetAsync($"http://127.0.0.1:{port}/discovery");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        await served;
    }

    [Fact]
    public async Task DirectClient_DialsEachHostAtItsOwnAddress()
    {
        var listener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = ServeOnceAsync(listener, "200 OK");
        using var http = await ClientAsync("http://127.0.0.1/discovery", new WebProxy(), allowLoopback: true);

        using var response = await http.GetAsync($"http://127.0.0.2:{port}/jwks");

        Assert.StartsWith("GET /jwks ", await served);
        listener.Stop();
    }

    [Theory]
    [InlineData("127.0.0.2")] // nothing listening
    [InlineData("192.0.2.1")] // unroutable or silent
    public async Task ConnectAny_FallsBackToTheNextAddress(string deadAddress)
    {
        using var listener = Listen(out var port);
        var accepted = listener.AcceptTcpClientAsync();

        await using var stream = await GuardedHttpClientFactory.ConnectAnyAsync(
            [IPAddress.Parse(deadAddress), IPAddress.Loopback], port, TimeSpan.FromSeconds(1), default);

        using var client = await accepted;
        Assert.True(client.Connected);
    }

    [Fact]
    public async Task Discovery_FetchesJwksUriWithTheSameClient()
    {
        using var proxyListener = Listen(out var proxyPort);
        using var jwksListener = Listen(out var jwksPort);
        var jwks = ServeOnceAsync(jwksListener, "200 OK", "{\"keys\":[]}");

        var disco = await DiscoverThroughProxyAsync(proxyListener, proxyPort, $"http://127.0.0.1:{jwksPort}/jwks");

        Assert.False(disco.IsError, disco.Error);
        Assert.StartsWith("GET /jwks ", await jwks);
    }

    [Fact]
    public async Task Discovery_JwksUriOnABlockedBypassedHost_IsNotRequested()
    {
        using var proxyListener = Listen(out var proxyPort);

        var disco = await DiscoverThroughProxyAsync(proxyListener, proxyPort, "https://169.254.169.254/jwks");

        Assert.True(disco.IsError);
        Assert.Contains("link-local", disco.Error);
    }

    [Fact]
    public async Task ProxiedClient_BlocksABypassedLoopbackUrl()
    {
        using var listener = Listen(out var port);
        using var http = await ProxiedClientAsync("http://8.8.8.8/discovery", "http://192.0.2.2:3128");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://127.0.0.1:{port}/jwks"));

        Assert.Contains("loopback", ex.Message);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task ProxiedClient_SendsAnAllowedBypassedUrlDirectly()
    {
        using var listener = Listen(out var port);
        var served = ServeOnceAsync(listener, "200 OK");
        using var http = await ProxiedClientAsync("http://8.8.8.8/discovery", "http://192.0.2.2:3128", allowLoopback: true);

        using var response = await http.GetAsync($"http://127.0.0.1:{port}/jwks");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("GET /jwks ", await served);
    }

    [Fact]
    public async Task ProxiedClient_BlocksAnInternalUrlBeforeItReachesTheProxy()
    {
        using var listener = Listen(out var port);
        using var http = await ProxiedClientAsync("http://8.8.8.8/discovery", $"http://127.0.0.1:{port}");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://169.254.169.254/jwks"));

        Assert.Contains("link-local", ex.Message);
        Assert.False(listener.Pending());
    }

    // Proxies only the authority's port, so any other URL takes the no_proxy route.
    private static async Task<DiscoveryDocumentResponse> DiscoverThroughProxyAsync(
        TcpListener proxyListener, int proxyPort, string jwksUri)
    {
        const string Authority = "http://127.0.0.1:9";
        var served = ServeOnceAsync(proxyListener, "200 OK",
            $"{{\"issuer\":\"{Authority}\",\"jwks_uri\":\"{jwksUri}\"}}");
        var factory = new GuardedHttpClientFactory(
            new SinglePortProxy(new Uri($"http://127.0.0.1:{proxyPort}"), 9));
        var service = new OidcProtocolService(factory, NullLogger<OidcProtocolService>.Instance);

        var (disco, blockReason) = await service.FetchDiscoveryAsync(Authority, allowLoopback: true, allowLinkLocal: false);

        Assert.Null(blockReason);
        Assert.StartsWith($"GET {Authority}/.well-known/openid-configuration ", await served);
        return disco!;
    }

    private sealed class SinglePortProxy(Uri proxy, int port) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => proxy;

        public bool IsBypassed(Uri host) => host.Port != port;
    }

    private static async Task<HttpClient> ClientAsync(string url, IWebProxy proxy, bool allowLoopback)
    {
        var factory = new GuardedHttpClientFactory(proxy);
        return (await factory.CreateAsync(url, allowLoopback, allowLinkLocal: false)).Client!;
    }

    // BypassProxyOnLocal sends loopback direct, as the environment-variable proxy does.
    private static Task<HttpClient> ProxiedClientAsync(string url, string proxy, bool allowLoopback = false)
        => ClientAsync(url, new WebProxy(proxy) { BypassProxyOnLocal = true }, allowLoopback);

    private static TcpListener Listen(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    private static async Task<string> ServeOnceAsync(TcpListener listener, string status, string body = "")
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        var buffer = new byte[4096];
        var read = await stream.ReadAsync(buffer);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
        return Encoding.ASCII.GetString(buffer, 0, read);
    }
}
