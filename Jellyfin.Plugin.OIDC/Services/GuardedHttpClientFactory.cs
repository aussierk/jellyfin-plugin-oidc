using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OIDC.Configuration;

namespace Jellyfin.Plugin.OIDC.Services;

/// Single entry point for outbound calls to IdP-controlled URLs: every request is SSRF-checked and
/// pinned to the addresses that passed, and the guard fails closed.
public sealed class GuardedHttpClientFactory
{
    private const string Unresolved = "Authority did not resolve to a usable address.";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    // Short enough that a silent address leaves time for the next within RequestTimeout.
    private static readonly TimeSpan AddressTimeout = TimeSpan.FromSeconds(5);
    private static readonly HttpRequestOptionsKey<IPAddress[]> DirectAddresses = new("OidcDirectAddresses");

    private readonly IWebProxy _proxy;
    private readonly Func<HttpMessageHandler> _transport;

    public GuardedHttpClientFactory()
        : this(HttpClient.DefaultProxy)
    {
    }

    /// <paramref name="transport"/> replaces the network in tests.
    internal GuardedHttpClientFactory(IWebProxy proxy, Func<HttpMessageHandler>? transport = null)
    {
        _proxy = proxy;
        _transport = transport ?? CreateTransport;
    }

    /// Uses the provider's own loopback / link-local allowances (a null provider allows neither).
    public Task<GuardedHttpClientResult> CreateAsync(string? url, OidcProviderConfig? provider)
        => CreateAsync(
            url,
            provider?.AllowLoopbackAuthority ?? false,
            provider?.AllowLinkLocalAuthority ?? false);

    public async Task<GuardedHttpClientResult> CreateAsync(string? url, bool allowLoopback, bool allowLinkLocal)
    {
        var blockPrivateNetworks = OidcPlugin.CurrentConfig.BlockPrivateNetworkAuthorities;
        var (blockReason, pinnedAddress) = await AuthorityGuard.ValidateAndResolveAsync(
            url ?? string.Empty, allowLoopback, allowLinkLocal, blockPrivateNetworks).ConfigureAwait(false);

        // The pinnedAddress == null arm is belt-and-braces: it stays fail-closed if AuthorityGuard regresses.
        if (blockReason != null || pinnedAddress == null)
        {
            return new GuardedHttpClientResult(null, blockReason ?? Unresolved);
        }

        // One handler per client: providers differ in what they allow, so none share connections.
        var handler = new CheckedRequestHandler(this, allowLoopback, allowLinkLocal, blockPrivateNetworks);
        return new GuardedHttpClientResult(new HttpClient(handler) { Timeout = RequestTimeout }, null);
    }

    // A proxy resolves names itself, so there is no address to pin through one.
    private bool IsProxied(Uri uri) => !_proxy.IsBypassed(uri) && _proxy.GetProxy(uri) != null;

    private SocketsHttpHandler CreateTransport() => new()
    {
        AllowAutoRedirect = false,
        Proxy = _proxy,
        UseCookies = false,
        // Direct requests carry their checked addresses; proxied ones dial the proxy.
        ConnectCallback = (context, cancellationToken) =>
            context.InitialRequestMessage.Options.TryGetValue(DirectAddresses, out var addresses)
                ? ConnectAnyAsync(addresses, context.DnsEndPoint.Port, AddressTimeout, cancellationToken)
                : ConnectAsync(context.DnsEndPoint, cancellationToken)
    };

    /// Tries each address in turn; only the last may use all the time the request has left.
    internal static async ValueTask<Stream> ConnectAnyAsync(
        IPAddress[] addresses, int port, TimeSpan addressTimeout, CancellationToken cancellationToken)
    {
        for (var i = 0; i < addresses.Length - 1; i++)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(addressTimeout);
            try
            {
                return await ConnectAsync(new IPEndPoint(addresses[i], port), attempt.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
                // Try the next one.
            }
        }

        return await ConnectAsync(new IPEndPoint(addresses[^1], port), cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<Stream> ConnectAsync(EndPoint endPoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // One client can be sent to several URLs (discovery also fetches jwks_uri), so check each one.
    private sealed class CheckedRequestHandler : DelegatingHandler
    {
        private readonly GuardedHttpClientFactory _factory;
        private readonly bool _allowLoopback;
        private readonly bool _allowLinkLocal;
        private readonly bool _blockPrivateNetworks;

        public CheckedRequestHandler(
            GuardedHttpClientFactory factory, bool allowLoopback, bool allowLinkLocal, bool blockPrivateNetworks)
            : base(factory._transport())
        {
            _factory = factory;
            _allowLoopback = allowLoopback;
            _allowLinkLocal = allowLinkLocal;
            _blockPrivateNetworks = blockPrivateNetworks;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var (blockReason, addresses) = await AuthorityGuard.ResolveAndCheckAsync(
                uri.AbsoluteUri, _allowLoopback, _allowLinkLocal, _blockPrivateNetworks).ConfigureAwait(false);
            if (blockReason != null || addresses.Length == 0)
            {
                throw new HttpRequestException(blockReason ?? Unresolved);
            }

            if (!_factory.IsProxied(uri))
            {
                request.Options.Set(DirectAddresses, addresses);
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // The inherited synchronous path would skip the check.
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}

/// Result of <see cref="GuardedHttpClientFactory.CreateAsync(string?, bool, bool)"/>:
/// exactly one of <see cref="Client"/> / <see cref="BlockReason"/> is non-null.
public readonly struct GuardedHttpClientResult
{
    internal GuardedHttpClientResult(HttpClient? client, string? blockReason)
    {
        Client = client;
        BlockReason = blockReason;
    }

    public HttpClient? Client { get; }

    public string? BlockReason { get; }

    public bool Blocked => BlockReason != null;
}
