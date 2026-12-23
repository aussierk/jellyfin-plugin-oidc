using Jellyfin.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Duende.IdentityModel;
using Duende.IdentityModel.Client;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.OIDC.Api;
using Jellyfin.Plugin.OIDC.Configuration;
using Jellyfin.Plugin.OIDC.Services;
using Jellyfin.Plugin.OIDC.Tests.Fixtures;
using System.Net;
using System.Net.Http;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.QuickConnect;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.OIDC.Tests.Api;

[Xunit.Collection("OidcPlugin")]
public class OidcControllerTests
{
    private readonly PluginTestFixture _fixture;

    public OidcControllerTests(PluginTestFixture fixture) => _fixture = fixture;

    private OidcController MakeController(
        IServerApplicationHost? appHost = null,
        StateManager? stateManager = null,
        IUserManager? userManager = null,
        IQuickConnect? quickConnect = null,
        HttpMessageHandler? httpHandler = null,
        Microsoft.Extensions.Logging.ILogger<OidcController>? logger = null,
        ISessionManager? sessionManager = null,
        string[]? publishedUris = null)
    {
        stateManager ??= new StateManager(NullLogger<StateManager>.Instance);
        userManager ??= Substitute.For<IUserManager>();
        var libraryManager = Substitute.For<ILibraryManager>();
        var rbacService = new RbacService(
            userManager, libraryManager, Substitute.For<ILocalizationManager>(), NullLogger<RbacService>.Instance);

        // One factory for both the controller and the (unused here - sessions carry a null
        // PictureUrl) profile-image path; routes every client through the passed handler.
        var guardedHttp = TestHttp.GuardedFactory(httpHandler);

        var profileImageService = new ProfileImageService(
            guardedHttp,
            userManager,
            Substitute.For<IServerConfigurationManager>(),
            Substitute.For<IProviderManager>(),
            NullLogger<ProfileImageService>.Instance);
        var userSyncService = new UserSyncService(userManager, rbacService, profileImageService, _fixture.MapStore, NullLogger<UserSyncService>.Instance);
        var protocol = new OidcProtocolService(guardedHttp, NullLogger<OidcProtocolService>.Instance);
        var loginFlow = new LoginFlowService(
            protocol, new ClaimsResolver(protocol, NullLogger<ClaimsResolver>.Instance),
            stateManager, NullLogger<LoginFlowService>.Instance);
        sessionManager ??= Substitute.For<ISessionManager>();
        if (quickConnect == null)
        {
            quickConnect = Substitute.For<IQuickConnect>();
            quickConnect.IsEnabled.Returns(true);
        }

        if (appHost == null)
        {
            appHost = Substitute.For<IServerApplicationHost>();
            appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://jellyfin.test");
        }

        var deviceManager = Substitute.For<IDeviceManager>();

        var controller = new OidcController(
            stateManager, userSyncService, _fixture.MapStore, sessionManager, deviceManager, quickConnect,
            protocol, loginFlow, appHost, NetworkConfigs.For(publishedUris ?? []), logger ?? NullLogger<OidcController>.Instance);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        return controller;
    }

    // ── GetProviders ───────────────────────────────────────────────────────────

    [Fact]
    public void GetProviders_NoEnabledProviders_ReturnsEmptyList()
    {
        _fixture.SetConfiguration(new PluginConfiguration { Providers = [] });

        var result = MakeController().GetProviders();

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal("[]", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Theory]
    [InlineData("jf.example.com", "https://jf.example.com/sso/OIDC/Start/kc")]
    [InlineData("192.168.1.5:8096", "http://192.168.1.5:8096/sso/OIDC/Start/kc")]
    [InlineData("evil.example", "https://jellyfin.local/sso/OIDC/Start/kc")]
    public void GetProviders_PublishedUrlMatchingRequestHost_Wins(string host, string expected)
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "kc", DisplayName = "KC", Enabled = true }]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://jellyfin.local");
        var controller = MakeController(
            appHost, publishedUris: ["internal=http://192.168.1.5:8096", "external=https://jf.example.com"]);
        controller.Request.Scheme = host.StartsWith("192") ? "http" : "https";
        controller.Request.Host = new HostString(host);
        controller.Request.Headers["X-Forwarded-For"] = "203.0.113.9";

        var ok = Assert.IsType<OkObjectResult>(controller.GetProviders());

        Assert.Contains(expected, System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public void GetProviders_DirectRequest_KeepsJellyfinsChoice()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "kc", DisplayName = "KC", Enabled = true }]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://jellyfin.local");
        var controller = MakeController(
            appHost, publishedUris: ["internal=http://192.168.1.5:8096", "external=https://jf.example.com"]);
        controller.Request.Scheme = "http";
        controller.Request.Host = new HostString("192.168.1.5:8096");

        var ok = Assert.IsType<OkObjectResult>(controller.GetProviders());

        Assert.Contains("https://jellyfin.local/sso/OIDC/Start/kc", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Theory]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-Forwarded-Host")]
    [InlineData("X-Forwarded-Proto")]
    [InlineData("Forwarded")]
    public void IsProxied_ForwardingHeader_True(string header)
    {
        var headers = new HeaderDictionary { [header] = "x" };

        Assert.True(PublicAddress.IsProxied(headers));
        Assert.False(PublicAddress.IsProxied(new HeaderDictionary()));
    }

    [Fact]
    public void GetProviders_ServerBaseUrlBeatsMatchingPublishedUrl()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            ServerBaseUrl = "https://override.example",
            Providers = [new OidcProviderConfig { ProviderId = "kc", DisplayName = "KC", Enabled = true }]
        });
        var controller = MakeController(publishedUris: ["external=https://jf.example.com"]);
        controller.Request.Scheme = "https";
        controller.Request.Host = new HostString("jf.example.com");
        controller.Request.Headers["X-Forwarded-For"] = "203.0.113.9";

        var ok = Assert.IsType<OkObjectResult>(controller.GetProviders());

        Assert.Contains("https://override.example/sso/OIDC/Start/kc", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Theory]
    [InlineData("https", "jf.example.com", "https://jf.example.com")]
    [InlineData("http", "jf.example.com", "https://jf.example.com")]         // TLS-terminating proxy
    [InlineData("http", "jf.example.com:8080", null)]                        // explicit port must match
    [InlineData("https", "JF.Example.com", "https://jf.example.com")]
    [InlineData("https", "jf.example.com:443", "https://jf.example.com")]
    [InlineData("https", "other.example", null)]
    public void MatchPublished_Cases(string scheme, string host, string? expected)
    {
        string?[] entries = [null, "", "garbage", "all=ftp://jf.example.com", "external=https://jf.example.com"];

        Assert.Equal(expected, PublicAddress.MatchPublished(entries, scheme, new HostString(host)));
    }

    [Theory]
    [InlineData("10.0.0.0/8=http://10.0.0.5:8096", "http", "10.0.0.5:8096", "http://10.0.0.5:8096")]
    [InlineData("all=https://jf.example.com/jellyfin", "https", "jf.example.com", "https://jf.example.com/jellyfin")]
    [InlineData("https://jf.example.com/?x=1", "https", "jf.example.com", "https://jf.example.com")]
    public void MatchPublished_EntryShapes(string entry, string scheme, string host, string expected)
        => Assert.Equal(expected, PublicAddress.MatchPublished([entry], scheme, new HostString(host)));

    [Fact]
    public void MatchPublished_TlsTerminated_PrefersHttps443OverOtherSameHostEntry()
    {
        string[] entries = ["internal=http://jf.lan:8096", "external=https://jf.lan"];

        Assert.Equal("https://jf.lan", PublicAddress.MatchPublished(entries, "http", new HostString("jf.lan")));
        Assert.Null(PublicAddress.MatchPublished(["internal=http://jf.lan:8096"], "http", new HostString("jf.lan")));
    }

    [Fact]
    public void MatchPublished_DropsUserInfo()
        => Assert.Equal(
            "https://jf.example.com",
            PublicAddress.MatchPublished(["https://user:pw@jf.example.com"], "https", new HostString("jf.example.com")));

    [Fact]
    public void MatchPublished_DropsQueryAndTrailingSlash()
        => Assert.Equal(
            "https://jf.example.com/jf",
            PublicAddress.MatchPublished(["https://jf.example.com/jf/?x=1"], "https", new HostString("jf.example.com")));

    [Fact]
    public void GetProviders_ForwardedHost_IsMatchedInsteadOfUpstreamHost()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "kc", DisplayName = "KC", Enabled = true }]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("http://192.168.1.5:8096");
        var controller = MakeController(
            appHost, publishedUris: ["internal=http://192.168.1.5:8096", "external=https://jf.example.com"]);
        controller.Request.Scheme = "http";
        controller.Request.Host = new HostString("192.168.1.5:8096");
        controller.Request.Headers["X-Forwarded-Host"] = "jf.example.com";
        controller.Request.Headers["X-Forwarded-Proto"] = "https";

        var ok = Assert.IsType<OkObjectResult>(controller.GetProviders());

        Assert.Contains("https://jf.example.com/sso/OIDC/Start/kc", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public void MatchPublished_NullEntries_NoMatch()
        => Assert.Null(PublicAddress.MatchPublished(null, "https", new HostString("jf.example.com")));

    [Fact]
    public void GetProviders_OneEnabledProvider_StartUrlContainsSmartApiUrl()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers =
            [
                new OidcProviderConfig { ProviderId = "keycloak", DisplayName = "Keycloak", Enabled = true }
            ]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://jellyfin.local");

        var result = MakeController(appHost).GetProviders();

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Contains(
            "https://jellyfin.local/sso/OIDC/Start/keycloak",
            System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public void GetProviders_ServerBaseUrlSet_StartUrlUsesIt()
    {
        // Start and callback must share a host, or the CSRF cookie set at Start is lost.
        _fixture.SetConfiguration(new PluginConfiguration
        {
            ServerBaseUrl = "https://custom.server",
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = true }]
        });

        var ok = Assert.IsType<OkObjectResult>(MakeController().GetProviders());

        Assert.Contains(
            "https://custom.server/sso/OIDC/Start/keycloak",
            System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public void GetProviders_PathBaseSet_StartUrlIncludesPathBase()
    {
        // Jellyfin running under a reverse-proxy base path (Networking > Base URL).
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers =
            [
                new OidcProviderConfig { ProviderId = "keycloak", DisplayName = "Keycloak", Enabled = true }
            ]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://jellyfin.local");
        var controller = MakeController(appHost);
        controller.HttpContext.Request.PathBase = new PathString("/jellyfin");

        var result = controller.GetProviders();

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Contains(
            "https://jellyfin.local/jellyfin/sso/OIDC/Start/keycloak",
            System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public void GetProviders_SmartApiUrlHasTrailingSlash_StartUrlHasNoDoubleSlash()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers =
            [
                new OidcProviderConfig { ProviderId = "keycloak", DisplayName = "Keycloak", Enabled = true }
            ]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://jellyfin.local/");

        var result = MakeController(appHost).GetProviders();

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("https://jellyfin.local/sso/OIDC/Start/keycloak", json);
        Assert.DoesNotContain("jellyfin.local//sso", json);
    }

    [Fact]
    public void GetProviders_DisabledProvider_NotIncluded()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers =
            [
                new OidcProviderConfig { ProviderId = "active", DisplayName = "Active", Enabled = true },
                new OidcProviderConfig { ProviderId = "inactive", DisplayName = "Inactive", Enabled = false }
            ]
        });

        var result = MakeController().GetProviders();

        var json = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Contains("active", json);
        Assert.DoesNotContain("inactive", json);
    }

    [Fact]
    public void GetProviders_ButtonIconWithScript_IsSanitized()
    {
        // A malicious ButtonIcon must not reach this anonymous endpoint raw.
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers =
            [
                new OidcProviderConfig
                {
                    ProviderId = "p1",
                    DisplayName = "P1",
                    Enabled = true,
                    ButtonIcon = "<svg onload=\"alert(1)\"><script>alert(2)</script></svg>"
                }
            ]
        });

        // Parsed rather than substring-matched: the JSON encoder escapes forward slashes.
        var doc = System.Text.Json.JsonSerializer.SerializeToDocument(
            Assert.IsType<OkObjectResult>(MakeController().GetProviders()).Value);
        var icon = doc.RootElement[0].GetProperty("ButtonIcon").GetString();

        Assert.NotNull(icon);
        Assert.DoesNotContain("onload", icon);
        Assert.DoesNotContain("<script", icon, System.StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("data:image/svg+xml;base64,", icon);
    }

    [Fact]
    public void GetProviders_ButtonColorInvalid_IsNulledOut()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers =
            [
                new OidcProviderConfig
                {
                    ProviderId = "p1",
                    DisplayName = "P1",
                    Enabled = true,
                    ButtonColor = "javascript:alert(1)"
                }
            ]
        });

        var json = System.Text.Json.JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(MakeController().GetProviders()).Value);

        Assert.DoesNotContain("javascript:", json);
    }

    // Private helpers below are tested directly - the PKCE/routing logic they hold is only
    // reachable through Start/Callback, which need a live IdP round-trip.

    // ── CreateCodeChallenge ────────────────────────────────────────────────────

    [Fact]
    public void CreateCodeChallenge_OutputIsBase64UrlSha256OfVerifier()
    {
        var method = typeof(OidcController).GetMethod(
            "CreateCodeChallenge",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        const string verifier = "my-test-code-verifier";

        var result = (string)method.Invoke(null, [verifier])!;

        using var sha256 = SHA256.Create();
        var expected = Base64UrlEncoder.Encode(sha256.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
        Assert.Equal(expected, result);
    }

    // Admission-gate coverage moved to Services/AdmissionServiceTests.cs (F0 extracted
    // CheckAdmission to the public AdmissionService.Evaluate).

    // ── LogDiscoveryPreflightWarnings (non-blocking sanity check before the authorize redirect) ──

    private static async Task<DiscoveryDocumentResponse> PreflightDiscoAsync(string? extraFields)
    {
        const string authority = "https://203.0.113.10";
        var extra = string.IsNullOrEmpty(extraFields) ? string.Empty : ",\n    " + extraFields;
        var doc = $$"""
            {
                "issuer": "{{authority}}",
                "authorization_endpoint": "{{authority}}/authorize",
                "token_endpoint": "{{authority}}/token",
                "jwks_uri": "{{authority}}/jwks"{{extra}}
            }
            """;
        using var http = new HttpClient(new MockHttpMessageHandler(HttpStatusCode.OK, doc));
        return await http.GetDiscoveryDocumentAsync(new DiscoveryDocumentRequest
        {
            Address = authority,
            Policy = new DiscoveryPolicy { ValidateIssuerName = true, ValidateEndpoints = false }
        });
    }

    private static void InvokePreflight(OidcController controller, DiscoveryDocumentResponse disco, string scopes)
        => typeof(OidcController)
            .GetMethod("LogDiscoveryPreflightWarnings", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(controller, [disco, new OidcProviderConfig { Scopes = scopes }, "keycloak"]);

    [Fact]
    public async Task Preflight_MethodsAdvertisedWithoutS256_LogsWarning()
    {
        var logger = new CollectingLogger<OidcController>();
        InvokePreflight(
            MakeController(logger: logger),
            await PreflightDiscoAsync("\"code_challenge_methods_supported\": [\"plain\"]"),
            "openid");
        Assert.True(logger.Any(LogLevel.Warning, "S256"));
    }

    [Fact]
    public async Task Preflight_S256Advertised_NoWarning()
    {
        var logger = new CollectingLogger<OidcController>();
        InvokePreflight(
            MakeController(logger: logger),
            await PreflightDiscoAsync("\"code_challenge_methods_supported\": [\"S256\",\"plain\"], \"scopes_supported\": [\"openid\"]"),
            "openid");
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Preflight_NoMethodSetAdvertised_NoWarning()
    {
        var logger = new CollectingLogger<OidcController>();
        InvokePreflight(MakeController(logger: logger), await PreflightDiscoAsync(null), "openid profile");
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Preflight_RequestedScopeNotAdvertised_LogsWarning()
    {
        var logger = new CollectingLogger<OidcController>();
        InvokePreflight(
            MakeController(logger: logger),
            await PreflightDiscoAsync("\"code_challenge_methods_supported\": [\"S256\"], \"scopes_supported\": [\"openid\",\"profile\"]"),
            "openid profile email");
        Assert.True(logger.Any(LogLevel.Warning, "email"));
    }

    [Fact]
    public async Task Start_DiscoLacksS256_StillRedirects()
    {
        const string authority = "https://203.0.113.10";
        var discoveryJson = $$"""
            {
                "issuer": "{{authority}}",
                "authorization_endpoint": "{{authority}}/authorize",
                "token_endpoint": "{{authority}}/token",
                "jwks_uri": "{{authority}}/jwks",
                "code_challenge_methods_supported": ["plain"]
            }
            """;
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers =
            [
                new OidcProviderConfig { ProviderId = "keycloak", Authority = authority, ClientId = "client", Enabled = true }
            ]
        });
        var controller = MakeController(httpHandler: new MockHttpMessageHandler(HttpStatusCode.OK, discoveryJson));

        var result = await controller.Start("keycloak");

        Assert.IsType<RedirectResult>(result);
    }

    // ── ValidateOrPinEndpoints (TOFU pinning of discovery endpoints) ───────────
    // Uses a real DiscoveryDocumentResponse from a mocked HTTP handler, not a hand-built stand-in.

    private static async Task<DiscoveryDocumentResponse> MakeDiscoAsync(
        string authority, string? userInfoEndpoint = null, string? authorizeEndpoint = null)
    {
        var userInfoLine = userInfoEndpoint != null
            ? $"""
                   ,"userinfo_endpoint": "{userInfoEndpoint}"
               """
            : string.Empty;
        var doc = $$"""
            {
                "issuer": "{{authority}}",
                "authorization_endpoint": "{{authorizeEndpoint ?? $"{authority}/authorize"}}",
                "token_endpoint": "{{authority}}/token",
                "jwks_uri": "{{authority}}/jwks"{{userInfoLine}}
            }
            """;
        using var httpClient = new HttpClient(new MockHttpMessageHandler(HttpStatusCode.OK, doc));
        return await httpClient.GetDiscoveryDocumentAsync(new DiscoveryDocumentRequest
        {
            Address = authority,
            Policy = new DiscoveryPolicy { ValidateIssuerName = true, ValidateEndpoints = false }
        });
    }

    // ── BackchannelLogout: pre-network request validation ─────────────────────

    private static string Body(ActionResult result)
        => System.Text.Json.JsonSerializer.Serialize(
            Assert.IsType<BadRequestObjectResult>(result).Value);

    [Fact]
    public async Task BackchannelLogout_MissingToken_Returns400()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = true }]
        });

        var result = await MakeController().BackchannelLogout("keycloak", logoutToken: null);

        Assert.Contains("logout_token missing", Body(result));
    }

    [Fact]
    public async Task BackchannelLogout_UnknownProvider_Returns400()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = true }]
        });

        var result = await MakeController().BackchannelLogout("does-not-exist", "eyJ.header.sig");

        Assert.Contains("unknown provider", Body(result));
    }

    [Fact]
    public async Task BackchannelLogout_DiscoveryJwksUriDriftedFromPin_RejectsBeforeValidatingToken()
    {
        // Regression: BackchannelLogout used to skip the TOFU pin check Start/Callback enforce.
        const string authority = "https://203.0.113.10";
        var trustedDisco = await MakeDiscoAsync(authority);
        var provider = new OidcProviderConfig
        {
            ProviderId = "keycloak",
            Authority = authority,
            Enabled = true,
            PinnedAuthority = authority,
            PinnedIssuer = trustedDisco.Issuer!,
            PinnedTokenEndpoint = trustedDisco.TokenEndpoint!,
            PinnedJwksUri = trustedDisco.JwksUri!,
            PinnedUserInfoEndpoint = string.Empty,
            PinnedAuthorizeEndpoint = trustedDisco.AuthorizeEndpoint!
        };
        _fixture.SetConfiguration(new PluginConfiguration { Providers = [provider] });

        // The live response the endpoint actually fetches this call - jwks_uri redirected.
        var tamperedDiscoveryJson = $$"""
            {
                "issuer": "{{authority}}",
                "authorization_endpoint": "{{authority}}/authorize",
                "token_endpoint": "{{authority}}/token",
                "jwks_uri": "https://attacker.example/jwks"
            }
            """;
        var controller = MakeController(httpHandler: new MockHttpMessageHandler(HttpStatusCode.OK, tamperedDiscoveryJson));

        // logout_token is a deliberately invalid placeholder - a 502 (not the 400 a format
        // check would produce) proves rejection happened at the pin check, before inspection.
        var result = await controller.BackchannelLogout("keycloak", "not-even-a-real-jwt");

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(502, obj.StatusCode);
    }

    [Fact]
    public async Task BackchannelLogout_JwksUriResolvesToLoopback_Blocked()
    {
        // The endpoints from discovery get the same SSRF guard as the Authority: a jwks_uri on
        // a loopback host is rejected (AllowLoopbackAuthority off) even though it matches the pin.
        const string authority = "https://203.0.113.10";
        const string loopbackJwks = "http://127.0.0.1:9000/jwks";
        var discoveryJson = $$"""
            {
                "issuer": "{{authority}}",
                "authorization_endpoint": "{{authority}}/authorize",
                "token_endpoint": "{{authority}}/token",
                "jwks_uri": "{{loopbackJwks}}"
            }
            """;
        var provider = new OidcProviderConfig
        {
            ProviderId = "keycloak",
            Authority = authority,
            Enabled = true,
            AllowLoopbackAuthority = false,
            PinnedAuthority = authority,
            PinnedIssuer = authority,
            PinnedTokenEndpoint = $"{authority}/token",
            PinnedJwksUri = loopbackJwks,
            PinnedUserInfoEndpoint = string.Empty,
            PinnedAuthorizeEndpoint = $"{authority}/authorize"
        };
        _fixture.SetConfiguration(new PluginConfiguration { Providers = [provider] });

        var controller = MakeController(httpHandler: new MockHttpMessageHandler(HttpStatusCode.OK, discoveryJson));

        var result = await controller.BackchannelLogout("keycloak", "not-even-a-real-jwt");

        Assert.Equal(502, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    // ── BackchannelLogout: mapped-user fallback over-revoke warning ────────────

    private static Claim EventsClaim =>
        new("events", "{\"http://schemas.openid.net/event/backchannel-logout\":{}}");

    private async Task<(ActionResult Result, CollectingLogger<OidcController> Logger)> RunFallbackRevokeAsync(
        string? sub, string? sid, UserProviderEntry mapEntry)
    {
        const string authority = "https://203.0.113.10";
        var key = OidcTestTokens.CreateSigningKey();
        var provider = new OidcProviderConfig
        {
            ProviderId = "keycloak",
            Authority = authority,
            ClientId = "test-client",
            Enabled = true,
            PinnedAuthority = authority,
            PinnedIssuer = authority,
            PinnedTokenEndpoint = $"{authority}/token",
            PinnedJwksUri = $"{authority}/jwks",
            PinnedUserInfoEndpoint = string.Empty,
            PinnedAuthorizeEndpoint = $"{authority}/authorize"
        };
        _fixture.SetConfiguration(new PluginConfiguration { Providers = [provider], UserProviderMap = [mapEntry] });

        var handler = RoutingHttpMessageHandler.ForFlow(
            discovery: () => OidcTestTokens.DiscoveryJson(authority),
            token: () => "{}",
            jwks: () => OidcTestTokens.JwksJson(key));
        var logger = new CollectingLogger<OidcController>();
        var controller = MakeController(httpHandler: handler, logger: logger);

        var claims = new List<Claim> { EventsClaim };
        if (sub != null)
        {
            claims.Add(new Claim("sub", sub));
        }

        if (sid != null)
        {
            claims.Add(new Claim("sid", sid));
        }

        var logoutToken = OidcTestTokens.SignRs256(key, authority, provider.ClientId, claims);

        var result = await controller.BackchannelLogout("keycloak", logoutToken);
        return (result, logger);
    }

    [Fact]
    public async Task BackchannelLogout_SidScopedFallbackToMappedUser_LogsOverRevokeWarning()
    {
        // No in-memory TrackedSession (restart, or pre-dates this plugin version): the fallback
        // must still warn that it's revoking every session for the user, wider than this sid.
        var (result, logger) = await RunFallbackRevokeAsync(
            sub: null, sid: "sid-1",
            mapEntry: new UserProviderEntry
            {
                ProviderId = "keycloak", Subject = "sub-1", Username = "alice",
                UserId = Guid.NewGuid().ToString(), LogoutSid = "sid-1"
            });

        Assert.IsType<OkResult>(result);
        Assert.True(logger.Any(LogLevel.Warning, "wider than the sid-scoped request"));
    }

    [Fact]
    public async Task BackchannelLogout_SubOnlyFallbackToMappedUser_DoesNotLogOverRevokeWarning()
    {
        // A sub-only logout_token was never scoped to a single session in the first place, so
        // revoking every session for the user is exactly the requested scope - no warning.
        var (result, logger) = await RunFallbackRevokeAsync(
            sub: "sub-1", sid: null,
            mapEntry: new UserProviderEntry
            {
                ProviderId = "keycloak", Subject = "sub-1", Username = "alice",
                UserId = Guid.NewGuid().ToString()
            });

        Assert.IsType<OkResult>(result);
        Assert.False(logger.Any(LogLevel.Warning, "wider than the sid-scoped request"));
    }

    // ── BackchannelLogout: logout_token claim rules (spec §2.4) ───────────────

    private static string? ValidateLogoutTokenClaims(params Claim[] claims)
        => (string?)typeof(OidcController)
            .GetMethod("ValidateLogoutTokenClaims", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [new JwtSecurityToken(claims: claims)]);

    private static Claim Events =>
        new("events", "{\"http://schemas.openid.net/event/backchannel-logout\":{}}");

    [Fact]
    public void ValidateLogoutTokenClaims_NoncePresent_Rejected()
        => Assert.Equal("nonce prohibited in logout_token",
            ValidateLogoutTokenClaims(Events, new Claim("sub", "u1"), new Claim("nonce", "n")));

    [Fact]
    public void ValidateLogoutTokenClaims_MissingEventsClaim_Rejected()
        => Assert.Equal("missing back-channel logout event",
            ValidateLogoutTokenClaims(new Claim("sub", "u1")));

    [Fact]
    public void ValidateLogoutTokenClaims_WrongEventUri_Rejected()
        => Assert.Equal("missing back-channel logout event",
            ValidateLogoutTokenClaims(new Claim("events", "{\"http://example.com/other\":{}}"), new Claim("sub", "u1")));

    [Fact]
    public void ValidateLogoutTokenClaims_NoSubOrSid_Rejected()
        => Assert.Equal("sub or sid required", ValidateLogoutTokenClaims(Events));

    [Fact]
    public void ValidateLogoutTokenClaims_SubOnly_Accepted()
        => Assert.Null(ValidateLogoutTokenClaims(Events, new Claim("sub", "u1")));

    [Fact]
    public void ValidateLogoutTokenClaims_SidOnly_Accepted()
        => Assert.Null(ValidateLogoutTokenClaims(Events, new Claim("sid", "s1")));

    // ── BackchannelLogout: ResolveLogoutEntry (post-restart / legacy-row fallback) ──

    private UserProviderEntry? ResolveLogoutEntry(
        PluginConfiguration config, string providerId, string sub, string? sid, string? username)
    {
        _fixture.SetConfiguration(config); // rebuilds _fixture.MapStore over config.UserProviderMap
        return _fixture.MapStore.ResolveForLogout(providerId, sub, sid, username);
    }

    [Fact]
    public void ResolveLogoutEntry_SubjectKeyedRow_MatchedBySub()
    {
        var config = new PluginConfiguration
        {
            UserProviderMap =
            [
                new UserProviderEntry { ProviderId = "kc", Subject = "sub-1", Username = "alice", UserId = "u1" }
            ]
        };

        var entry = ResolveLogoutEntry(config, "kc", "sub-1", null, "alice");

        Assert.Equal("u1", entry!.UserId);
    }

    [Fact]
    public void ResolveLogoutEntry_LegacyRowEmptySubject_MatchedByUsernameClaim()
    {
        // A pre-subject-keying row has Subject="" and can never equal a non-empty sub.
        var config = new PluginConfiguration
        {
            UserProviderMap =
            [
                new UserProviderEntry { ProviderId = "kc", Subject = "", Username = "alice", UserId = "u1" }
            ]
        };

        var entry = ResolveLogoutEntry(config, "kc", "sub-1", null, "alice");

        Assert.Equal("u1", entry!.UserId);
    }

    [Fact]
    public void ResolveLogoutEntry_UsernameFallback_DoesNotHijackSubjectKeyedRow()
    {
        // A properly keyed row sharing a username must not be diverted by the legacy fallback.
        var config = new PluginConfiguration
        {
            UserProviderMap =
            [
                new UserProviderEntry { ProviderId = "kc", Subject = "sub-other", Username = "alice", UserId = "u1" }
            ]
        };

        var entry = ResolveLogoutEntry(config, "kc", "sub-1", null, "alice");

        Assert.Null(entry);
    }

    [Fact]
    public void ResolveLogoutEntry_NoUsernameClaim_LegacyRowUnreachable()
        => Assert.Null(ResolveLogoutEntry(
            new PluginConfiguration
            {
                UserProviderMap = [new UserProviderEntry { ProviderId = "kc", Subject = "", Username = "alice" }]
            },
            "kc", "sub-1", null, null));

    [Fact]
    public void ResolveLogoutEntry_SidOnlyToken_MatchedByPersistedLogoutSid()
    {
        // sid-only token after a restart: in-memory tracking is gone, only the persisted sid remains.
        var config = new PluginConfiguration
        {
            UserProviderMap =
            [
                new UserProviderEntry { ProviderId = "kc", Subject = "sub-1", Username = "alice", UserId = "u1", LogoutSid = "sess-42" }
            ]
        };

        var entry = ResolveLogoutEntry(config, "kc", sub: "", sid: "sess-42", username: null);

        Assert.Equal("u1", entry!.UserId);
    }

    [Fact]
    public void ResolveLogoutEntry_SidFallback_RequiresNonEmptyStoredSid()
    {
        // A row with no persisted LogoutSid must not match an (also-empty) incoming sid.
        var config = new PluginConfiguration
        {
            UserProviderMap =
            [
                new UserProviderEntry { ProviderId = "kc", Subject = "sub-1", Username = "alice", UserId = "u1" }
            ]
        };

        Assert.Null(ResolveLogoutEntry(config, "kc", sub: "", sid: "", username: null));
    }

    [Fact]
    public void ResolveLogoutEntry_BothSubAndSidPresent_SidTakesPriority()
    {
        // Mirrors StateManager.FindTracked's sid-must-not-widen priority: when the logout_token
        // carries both sub and sid, the sid match must be tried first so a sid-scoped logout
        // resolves to its own session's entry rather than defaulting to "every entry for this sub."
        var config = new PluginConfiguration
        {
            UserProviderMap =
            [
                new UserProviderEntry { ProviderId = "kc", Subject = "sub-1", Username = "alice", UserId = "u-sub-match" },
                new UserProviderEntry { ProviderId = "kc", Subject = "sub-2", Username = "bob", UserId = "u-sid-match", LogoutSid = "sess-42" }
            ]
        };

        var entry = ResolveLogoutEntry(config, "kc", sub: "sub-1", sid: "sess-42", username: "alice");

        Assert.Equal("u-sid-match", entry!.UserId);
    }

    // ── ParseAdditionalParameters ──────────────────────────────────────────────

    private static readonly MethodInfo _parseAdditional =
        typeof(OidcController).GetMethod(
            "ParseAdditionalParameters",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

    private object? ParseAdditional(string? raw)
        => _parseAdditional.Invoke(MakeController(), [raw, "keycloak"]);

    [Fact]
    public void ParseAdditionalParameters_Null_ReturnsNull()
    {
        Assert.Null(ParseAdditional(null));
    }

    [Fact]
    public void ParseAdditionalParameters_EmptyString_ReturnsNull()
    {
        Assert.Null(ParseAdditional(""));
    }

    [Fact]
    public void ParseAdditionalParameters_WhitespaceOnly_ReturnsNull()
    {
        Assert.Null(ParseAdditional("   "));
    }

    [Fact]
    public void ParseAdditionalParameters_ValidPairs_ReturnsCorrectKeyValues()
    {
        var result = ParseAdditional("prompt=consent&ui_locales=en");

        Assert.NotNull(result);
        var dict = ((IEnumerable<KeyValuePair<string, string>>)result!).ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("consent", dict["prompt"]);
        Assert.Equal("en", dict["ui_locales"]);
    }

    [Fact]
    public void ParseAdditionalParameters_UrlEncodedValues_AreDecoded()
    {
        var result = ParseAdditional("acr_values=urn%3Amace%3Aincommon");

        Assert.NotNull(result);
        Assert.Equal("urn:mace:incommon",
            ((IEnumerable<KeyValuePair<string, string>>)result!).First().Value);
    }

    [Fact]
    public void ParseAdditionalParameters_MalformedEntry_IsSkippedButValidOnesKept()
    {
        var result = ParseAdditional("prompt=consent&badentry&=novalue");

        Assert.NotNull(result);
        var pairs = ((IEnumerable<KeyValuePair<string, string>>)result!).ToList();
        Assert.Single(pairs);
        Assert.Equal("prompt", pairs[0].Key);
        Assert.Equal("consent", pairs[0].Value);
    }

    [Fact]
    public void ParseAdditionalParameters_AllEntriesMalformed_ReturnsNull()
    {
        Assert.Null(ParseAdditional("badentry&another&=x"));
    }

    [Fact]
    public void ParseAdditionalParameters_ExplicitEmptyValue_IsKept()
    {
        var result = ParseAdditional("prompt=");

        Assert.NotNull(result);
        var pairs = ((IEnumerable<KeyValuePair<string, string>>)result!).ToList();
        Assert.Single(pairs);
        Assert.Equal("prompt", pairs[0].Key);
        Assert.Equal(string.Empty, pairs[0].Value);
    }

    [Fact]
    public void ParseAdditionalParameters_PlusInValue_DecodesToSpace()
    {
        // Query-string convention: '+' is a space. (Bare Uri.UnescapeDataString left it literal.)
        var result = ParseAdditional("login_hint=a+b");

        Assert.NotNull(result);
        Assert.Equal("a b", ((IEnumerable<KeyValuePair<string, string>>)result!).First().Value);
    }

    [Fact]
    public void ParseAdditionalParameters_WhitespaceAroundTokens_IsTrimmed()
    {
        var result = ParseAdditional("prompt = consent");

        Assert.NotNull(result);
        var pair = ((IEnumerable<KeyValuePair<string, string>>)result!).Single();
        Assert.Equal("prompt", pair.Key);
        Assert.Equal("consent", pair.Value);
    }

    [Fact]
    public void ParseAdditionalParameters_RepeatedKey_KeepsEveryValue()
    {
        var result = ParseAdditional("resource=a&resource=b");

        var values = ((IEnumerable<KeyValuePair<string, string>>)result!)
            .Where(p => p.Key == "resource").Select(p => p.Value).ToList();
        Assert.Equal(["a", "b"], values);
    }

    [Fact]
    public void GetProviders_HostNamedLikeThePathBase_StillAppendsIt()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", DisplayName = "Keycloak", Enabled = true }]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("http://jellyfin");
        var controller = MakeController(appHost);
        controller.HttpContext.Request.PathBase = new PathString("/jellyfin");

        var ok = Assert.IsType<OkObjectResult>(controller.GetProviders());

        Assert.Contains("http://jellyfin/jellyfin/sso/OIDC/Start/keycloak", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    // ── LocalLogin ─────────────────────────────────────────────────────────────

    [Fact]
    public void LocalLogin_ServesThePasswordFormWithLockedDownHeaders()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        var controller = MakeController();

        var page = Assert.IsType<ContentResult>(controller.LocalLogin());

        Assert.Equal("text/html", page.ContentType);
        Assert.Contains("Users/AuthenticateByName", page.Content);
        Assert.Contains("function saveCredentials(", page.Content);
        var headers = controller.HttpContext.Response.Headers;
        Assert.Equal("no-store", headers["Cache-Control"].ToString());
        Assert.Equal("DENY", headers["X-Frame-Options"].ToString());
        var csp = headers["Content-Security-Policy"].ToString();
        Assert.Contains("form-action 'none'", csp);
        var nonce = csp.Split("script-src 'nonce-")[1].Split('\'')[0];
        Assert.Contains($"<script nonce=\"{nonce}\">", page.Content);
    }

    // ── CSRF cookie path ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://jellyfin.test/sso/OIDC/Callback/kc", "", "/sso/OIDC")]
    [InlineData("https://jellyfin.test/jellyfin/sso/OIDC/Callback/kc", "/jellyfin", "/jellyfin/sso/OIDC")]
    // Prefix-stripping proxy: the server sees no base path, the browser does.
    [InlineData("https://jellyfin.test/media/sso/OIDC/Callback/kc", "", "/media/sso/OIDC")]
    // Redirect URI lacks the base path Jellyfin will redirect onto.
    [InlineData("https://jellyfin.test/sso/OIDC/Callback/kc", "/jellyfin", "/")]
    [InlineData("not a url", "", "/")]
    public void BuildCsrfCookiePath_FollowsTheCallbackPath(string redirectUri, string pathBase, string expected)
    {
        var controller = MakeController();
        controller.HttpContext.Request.PathBase = new PathString(pathBase);

        var method = typeof(OidcController).GetMethod("BuildCsrfCookiePath", BindingFlags.NonPublic | BindingFlags.Instance)!;

        Assert.Equal(expected, (string)method.Invoke(controller, [redirectUri])!);
    }

    [Fact]
    public void GetProviders_SmartApiUrlAlreadyHasPathBase_DoesNotDoubleIt()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", DisplayName = "Keycloak", Enabled = true }]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://jellyfin.local/jellyfin");
        var controller = MakeController(appHost);
        controller.HttpContext.Request.PathBase = new PathString("/jellyfin");

        var ok = Assert.IsType<OkObjectResult>(controller.GetProviders());
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);

        Assert.Contains("https://jellyfin.local/jellyfin/sso/OIDC/Start/keycloak", json);
    }

    [Theory]
    [InlineData("media.example.com")]
    [InlineData("media.example.com:8096")]
    public void GetProviders_PublishedUrlWithoutAScheme_UsesTheRequestAddress(string published)
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", DisplayName = "Keycloak", Enabled = true }]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns(published);
        var controller = MakeController(appHost);
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("jellyfin.test");

        var ok = Assert.IsType<OkObjectResult>(controller.GetProviders());

        Assert.Contains("https://jellyfin.test/sso/OIDC/Start/keycloak", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Theory]
    [InlineData("media.example.com", "", "", "https://jellyfin.test")]
    [InlineData("media.example.com:8096", "", "", "https://jellyfin.test")]
    [InlineData("192.168.1.5:8096", "", "", "https://jellyfin.test")]
    [InlineData("media.example.com", "", "/jellyfin", "https://jellyfin.test/jellyfin")]
    // A scheme-less override gives way to Jellyfin's own address.
    [InlineData("https://published.test", "media.example.com:8096", "", "https://published.test")]
    public async Task Start_AddressWithoutAScheme_StillSendsAnHttpRedirectUri(
        string published, string serverBaseUrl, string pathBase, string expectedBase)
    {
        const string authority = "https://203.0.113.10";
        _fixture.SetConfiguration(new PluginConfiguration
        {
            ServerBaseUrl = serverBaseUrl,
            Providers =
            [
                new OidcProviderConfig { ProviderId = "keycloak", Authority = authority, ClientId = "client", Enabled = true }
            ]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns(published);
        var controller = MakeController(
            appHost, httpHandler: new MockHttpMessageHandler(HttpStatusCode.OK, OidcTestTokens.DiscoveryJson(authority)));
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("jellyfin.test");
        controller.HttpContext.Request.PathBase = new PathString(pathBase);

        var redirect = Assert.IsType<RedirectResult>(await controller.Start("keycloak"));

        Assert.Contains(
            "redirect_uri=" + Uri.EscapeDataString(expectedBase + "/sso/OIDC/Callback/keycloak"), redirect.Url);
    }

    // ── BuildCsrfCookieName ────────────────────────────────────────────────────

    private static readonly MethodInfo _buildCsrfCookieName =
        typeof(OidcController).GetMethod(
            "BuildCsrfCookieName",
            BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void BuildCsrfCookieName_ReturnsPrefixedStateKey()
    {
        var result = (string)_buildCsrfCookieName.Invoke(null, ["abc123"])!;

        Assert.Equal("oidc_csrf.abc123", result);
    }

    // ── VerifyCsrfToken ────────────────────────────────────────────────────────

    private static readonly MethodInfo _verifyCsrfToken =
        typeof(OidcController).GetMethod(
            "VerifyCsrfToken",
            BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void VerifyCsrfToken_ExactMatch_ReturnsTrue()
    {
        var result = (bool)_verifyCsrfToken.Invoke(null, ["same-token", "same-token"])!;

        Assert.True(result);
    }

    [Fact]
    public void VerifyCsrfToken_Mismatch_ReturnsFalse()
    {
        var result = (bool)_verifyCsrfToken.Invoke(null, ["cookie-token", "expected-token"])!;

        Assert.False(result);
    }

    [Fact]
    public void VerifyCsrfToken_NullCookie_ReturnsFalse()
    {
        var result = (bool)_verifyCsrfToken.Invoke(null, [null, "expected-token"])!;

        Assert.False(result);
    }

    [Fact]
    public void VerifyCsrfToken_EmptyCookie_ReturnsFalse()
    {
        var result = (bool)_verifyCsrfToken.Invoke(null, ["", "expected-token"])!;

        Assert.False(result);
    }

    [Fact]
    public void VerifyCsrfToken_DifferentLength_ReturnsFalse()
    {
        var result = (bool)_verifyCsrfToken.Invoke(null, ["short", "much-longer-expected-token"])!;

        Assert.False(result);
    }

    // ── BuildRedirectUri ───────────────────────────────────────────────────────

    private static readonly MethodInfo _buildRedirectUri =
        typeof(OidcController).GetMethod(
            "BuildRedirectUri",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

    [Fact]
    public void BuildRedirectUri_ServerBaseUrlSet_UsesServerBaseUrl()
    {
        _fixture.SetConfiguration(new PluginConfiguration { ServerBaseUrl = "https://custom.server" });
        var controller = MakeController();
        var provider = new OidcProviderConfig { ProviderId = "kc" };

        var result = (string)_buildRedirectUri.Invoke(controller, [provider])!;

        Assert.Equal("https://custom.server/sso/OIDC/Callback/kc", result);
    }

    [Fact]
    public void BuildRedirectUri_ServerBaseUrlNotSet_UsesSmartApiUrl()
    {
        _fixture.SetConfiguration(new PluginConfiguration { ServerBaseUrl = "" });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://auto.detected/");
        var controller = MakeController(appHost);
        var provider = new OidcProviderConfig { ProviderId = "kc" };

        var result = (string)_buildRedirectUri.Invoke(controller, [provider])!;

        Assert.Equal("https://auto.detected/sso/OIDC/Callback/kc", result);
    }

    [Theory]
    [InlineData("https://custom.server", "https://custom.server/sso/OIDC/Callback/kc")]
    [InlineData("https://custom.server/", "https://custom.server/sso/OIDC/Callback/kc")]
    [InlineData("https://custom.server///", "https://custom.server/sso/OIDC/Callback/kc")]
    [InlineData("https://custom.server/jellyfin", "https://custom.server/jellyfin/sso/OIDC/Callback/kc")]
    [InlineData("https://custom.server/jellyfin/", "https://custom.server/jellyfin/sso/OIDC/Callback/kc")]
    [InlineData("https://custom.server:8443", "https://custom.server:8443/sso/OIDC/Callback/kc")]
    [InlineData("https://custom.server:443", "https://custom.server/sso/OIDC/Callback/kc")]
    public void BuildRedirectUri_ServerBaseUrl_ComposedWithoutSlashHazards(string serverBaseUrl, string expected)
    {
        _fixture.SetConfiguration(new PluginConfiguration { ServerBaseUrl = serverBaseUrl });
        var controller = MakeController();
        var provider = new OidcProviderConfig { ProviderId = "kc" };

        var result = (string)_buildRedirectUri.Invoke(controller, [provider])!;

        Assert.Equal(expected, result);
    }

    [Fact]
    public void BuildRedirectUri_MalformedServerBaseUrl_FallsBackToSmartApiUrl()
    {
        _fixture.SetConfiguration(new PluginConfiguration { ServerBaseUrl = "not a url" });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns("https://auto.detected");
        var controller = MakeController(appHost);
        var provider = new OidcProviderConfig { ProviderId = "kc" };

        var result = (string)_buildRedirectUri.Invoke(controller, [provider])!;

        Assert.Equal("https://auto.detected/sso/OIDC/Callback/kc", result);
    }

    // The three outputs derived from the public address, side by side: redirect URI, provider start
    // URL, and login-button href. A published address without the base path gets it on the start URL
    // but not on the redirect URI (row 2); the table pins that as it is.
    [Theory]
    [InlineData("", "https://jellyfin.test", "", "https://jellyfin.test/sso/OIDC/Callback/kc", "https://jellyfin.test/sso/OIDC/Start/kc", "/sso/OIDC/Start/kc")]
    [InlineData("", "https://jellyfin.test", "/jellyfin", "https://jellyfin.test/sso/OIDC/Callback/kc", "https://jellyfin.test/jellyfin/sso/OIDC/Start/kc", "/jellyfin/sso/OIDC/Start/kc")]
    [InlineData("", "https://jellyfin.test/jellyfin", "/jellyfin", "https://jellyfin.test/jellyfin/sso/OIDC/Callback/kc", "https://jellyfin.test/jellyfin/sso/OIDC/Start/kc", "/jellyfin/sso/OIDC/Start/kc")]
    [InlineData("", "https://jellyfin.test/", "", "https://jellyfin.test/sso/OIDC/Callback/kc", "https://jellyfin.test/sso/OIDC/Start/kc", "/sso/OIDC/Start/kc")]
    [InlineData("", "http://jellyfin", "/jellyfin", "http://jellyfin/sso/OIDC/Callback/kc", "http://jellyfin/jellyfin/sso/OIDC/Start/kc", "/jellyfin/sso/OIDC/Start/kc")]
    [InlineData("", "media.example.com", "/jellyfin", "https://jellyfin.test/jellyfin/sso/OIDC/Callback/kc", "https://jellyfin.test/jellyfin/sso/OIDC/Start/kc", "/jellyfin/sso/OIDC/Start/kc")]
    [InlineData("https://custom.server", "https://jellyfin.test", "/jellyfin", "https://custom.server/sso/OIDC/Callback/kc", "https://custom.server/sso/OIDC/Start/kc", "/sso/OIDC/Start/kc")]
    [InlineData("https://custom.server/media/", "https://jellyfin.test", "/jellyfin", "https://custom.server/media/sso/OIDC/Callback/kc", "https://custom.server/media/sso/OIDC/Start/kc", "/media/sso/OIDC/Start/kc")]
    [InlineData("not a url", "https://jellyfin.test/jellyfin", "/jellyfin", "https://jellyfin.test/jellyfin/sso/OIDC/Callback/kc", "https://jellyfin.test/jellyfin/sso/OIDC/Start/kc", "/jellyfin/sso/OIDC/Start/kc")]
    [InlineData("media.example.com:8096", "https://published.test", "", "https://published.test/sso/OIDC/Callback/kc", "https://published.test/sso/OIDC/Start/kc", "/sso/OIDC/Start/kc")]
    public void PublicAddress_RedirectUriStartUrlAndButtonHref_AreDerivedAsPinned(
        string serverBaseUrl, string published, string pathBase, string redirectUri, string startUrl, string buttonHref)
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            ServerBaseUrl = serverBaseUrl,
            Providers = [new OidcProviderConfig { ProviderId = "kc", DisplayName = "KC", Enabled = true }]
        });
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.GetSmartApiUrl(Arg.Any<HttpRequest>()).Returns(published);
        var controller = MakeController(appHost);
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("jellyfin.test");
        controller.HttpContext.Request.PathBase = new PathString(pathBase);
        var button = new LoginButtonController(Substitute.For<IQuickConnect>())
        {
            ControllerContext = new ControllerContext { HttpContext = controller.HttpContext }
        };

        var redirect = (string)_buildRedirectUri.Invoke(controller, [new OidcProviderConfig { ProviderId = "kc" }])!;
        var start = System.Text.Json.JsonSerializer.Serialize(((OkObjectResult)controller.GetProviders()).Value);
        var html = ((dynamic)((OkObjectResult)button.GetLoginButtonSnippet()).Value!).Html as string;

        Assert.Equal(redirectUri, redirect);
        Assert.Contains($"\"StartUrl\":\"{startUrl}\"", start);
        Assert.Contains($"href=\"{buttonHref}\"", html);
    }

    // ── BuildCallbackHtml ──────────────────────────────────────────────────────

    private static readonly MethodInfo _buildCallbackHtml =
        typeof(OidcController).GetMethod(
            "BuildCallbackHtml",
            BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void BuildCallbackHtml_ResolvesEndpointsRelativeToCallbackUrl_NoRegexNoHardcodedRoot()
    {
        var html = (string)_buildCallbackHtml.Invoke(null, ["token123", "keycloak", "nonce123"])!;

        // Endpoints resolve with the URL class against window.location - no base-path regex,
        // no hardcoded root-relative path.
        Assert.DoesNotContain("window.location.pathname.replace", html);
        Assert.Contains("new URL('../Auth/' + encodeURIComponent(data.providerId), window.location.href)", html);
        Assert.Contains("new URL('../../../', window.location.href)", html);
        Assert.Contains("saveCredentials(data, auth, appRoot.href)", html);
        Assert.Contains("window.location.href = appRoot.href", html);
    }

    [Fact]
    public void BuildCallbackHtml_ProviderIdIsConfinedToTheJsonDataIsland()
    {
        // A provider ID that spells a </script> must not break out of <script type="application/json">.
        const string hostileProviderId = "kc</script><script>alert(1)</script>";

        var html = (string)_buildCallbackHtml.Invoke(null, ["token123", hostileProviderId, "nonce123"])!;

        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(hostileProviderId), html);
    }

    [Fact]
    public void BuildCallbackHtml_IncludesNonceOnScriptAndStyleTags()
    {
        var html = (string)_buildCallbackHtml.Invoke(null, ["token123", "keycloak", "abc123=="])!;

        Assert.Contains("<script nonce=\"abc123==\">", html);
        Assert.Contains("<style nonce=\"abc123==\">", html);
    }

    [Fact]
    public void BuildCallbackHtml_StatusElementIdIsPreserved()
    {
        // The inline script depends on the 'status' id surviving markup redesigns.
        var html = (string)_buildCallbackHtml.Invoke(null, ["token123", "keycloak", "abc123=="])!;

        Assert.Contains("id=\"status\"", html);
    }

    [Fact]
    public void BuildCallbackHtml_UsesJellyfinWebLocalStorageKeysAndAppVersion()
    {
        // These mirror jellyfin-web internals (see the constants' doc comment in OidcController) -
        // pinned here so a Jellyfin bump that changes them fails a test instead of silently breaking login.
        var html = (string)_buildCallbackHtml.Invoke(null, ["token123", "keycloak", "abc123=="])!;

        Assert.Contains("\"_deviceId2\"", html);
        Assert.Contains("\"jellyfin_credentials\"", html);
        Assert.Contains("\"Jellyfin Web\"", html);
        Assert.Contains("\"12.4.0\"", html);
    }

    // ── BuildQuickConnectHtml ──────────────────────────────────────────────────

    private static readonly MethodInfo _buildQuickConnectHtml =
        typeof(OidcController).GetMethod(
            "BuildQuickConnectHtml",
            BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void BuildQuickConnectHtml_ResolvesAuthorizeEndpointRelativeToCallbackUrl()
    {
        var html = (string)_buildQuickConnectHtml.Invoke(null, ["token123", "keycloak", "nonce123"])!;

        Assert.Contains("id=\"code\"", html);
        Assert.DoesNotContain("window.location.pathname.replace", html);
        Assert.Contains(
            "new URL('../QuickConnect/Authorize/' + encodeURIComponent(data.providerId), window.location.href)",
            html);
    }

    [Fact]
    public void BuildQuickConnectHtml_ProviderIdIsConfinedToTheJsonDataIsland()
    {
        const string hostileProviderId = "kc</script><script>alert(1)</script>";

        var html = (string)_buildQuickConnectHtml.Invoke(null, ["token123", hostileProviderId, "nonce123"])!;

        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(hostileProviderId), html);
    }

    [Fact]
    public void BuildQuickConnectHtml_IncludesNonceOnScriptAndStyleTags()
    {
        var html = (string)_buildQuickConnectHtml.Invoke(null, ["token123", "keycloak", "abc123=="])!;

        Assert.Contains("<script nonce=\"abc123==\">", html);
        Assert.Contains("<style nonce=\"abc123==\">", html);
    }

    // ── Authenticate ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Authenticate_ProviderDisabled_ReturnsNotFound()
    {
        // Provider existed when authorized but was disabled afterward.
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = false }]
        });
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var controller = MakeController(stateManager: stateManager);

        var result = await controller.Authenticate("keycloak", new AuthenticateRequest { Token = token! });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task Authenticate_ProviderRemoved_ReturnsNotFound()
    {
        // No provider configured at all (e.g. removed from the admin UI mid-flow).
        _fixture.SetConfiguration(new PluginConfiguration());
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var controller = MakeController(stateManager: stateManager);

        var result = await controller.Authenticate("keycloak", new AuthenticateRequest { Token = token! });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task Authenticate_HappyPath_PassesClientIpAsRemoteEndPoint()
    {
        const string username = "alice";
        const string providerId = "keycloak";
        ConfigureForSyncableUser(username, providerId);
        var (userManager, _) = MakeSyncableUser(username, providerId);

        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: username, providerId: providerId));

        AuthenticationRequest? captured = null;
        var sessionManager = Substitute.For<ISessionManager>();
        sessionManager.AuthenticateDirect(Arg.Do<AuthenticationRequest>(r => captured = r))
            .Returns(Task.FromResult(new AuthenticationResult()));

        var controller = MakeController(stateManager: stateManager, userManager: userManager, sessionManager: sessionManager);
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.50");

        var result = await controller.Authenticate(providerId, new AuthenticateRequest { Token = token! });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("203.0.113.50", captured!.RemoteEndPoint);
    }

    // ── QuickConnectAuthorize ──────────────────────────────────────────────────

    private static AuthorizedSession MakeQcSession(
        string username = "alice", string providerId = "keycloak", string? pictureUrl = null) => new()
    {
        ProviderId = providerId,
        Username = username,
        DisplayName = username,
        PictureUrl = pictureUrl,
        Subject = "sub-" + username,
        Roles = []
    };

    private const string OidcAuthProviderId = "Jellyfin.Plugin.OIDC.Auth.OidcAuthProvider";

    // Existing OIDC user, already registered to `providerId` - the "happy path" identity that
    // lets SyncUserAsync succeed without needing to stub user creation.
    private static (IUserManager UserManager, User User) MakeSyncableUser(string username, string providerId)
    {
        var user = new User(username, OidcAuthProviderId, "PasswordResetProviderId");
        return (TestUsers.ManagerFor(user), user);
    }

    // A synced alice whose first Quick Connect code was rejected, so the next attempt is a retry.
    private async Task<(IUserManager UserManager, User User, IQuickConnect QuickConnect, OidcController Controller, string Token, StateManager StateManager)>
        SetUpFailedFirstAttempt(AuthorizedSession session)
    {
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(session)!;
        var (userManager, user) = MakeSyncableUser("alice", "keycloak");
        ConfigureForSyncableUser("alice", "keycloak");
        _fixture.Plugin.Configuration.ManageUserPolicy = false;
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), "999999").Returns(Task.FromResult(false));
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);
        await controller.QuickConnectAuthorize("keycloak", new QuickConnectAuthorizeRequest { Token = token, Code = "999999" });
        return (userManager, user, quickConnect, controller, token, stateManager);
    }

    private void ConfigureForSyncableUser(string username, string providerId) =>
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            ManageUserPolicy = false, // these tests are about the account, not its roles
            UserProviderMap = [new UserProviderEntry { Username = username, ProviderId = providerId }],
            Providers = [new OidcProviderConfig { ProviderId = providerId, Enabled = true }]
        });

    [Fact]
    public async Task QuickConnectAuthorize_InvalidToken_ReturnsUnauthorized()
    {
        var controller = MakeController();

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = "does-not-exist", Code = "123456" });

        Assert.IsType<UnauthorizedObjectResult>(result);
    }

    [Fact]
    public async Task QuickConnectAuthorize_ProviderMismatch_ReturnsBadRequest()
    {
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(providerId: "keycloak"));
        var controller = MakeController(stateManager: stateManager);

        // Session was authorized for "keycloak" but Authorize is called for "okta".
        var result = await controller.QuickConnectAuthorize(
            "okta", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task QuickConnectAuthorize_ProviderDisabled_ReturnsNotFound()
    {
        // Provider existed when authorized but was disabled afterward.
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = false }]
        });
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var controller = MakeController(stateManager: stateManager);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task QuickConnectAuthorize_QuickConnectDisabled_ReturnsBadRequest()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = true }]
        });
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession());
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(false);
        var controller = MakeController(stateManager: stateManager, quickConnect: quickConnect);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        Assert.IsType<BadRequestObjectResult>(result);
        // The session must remain valid - the admin might enable Quick Connect and the user retries.
        Assert.NotNull(stateManager.PeekAuthorizedSession(token!));
    }

    [Fact]
    public async Task QuickConnectAuthorize_MissingCode_ReturnsBadRequest()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = true }]
        });
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession());
        var controller = MakeController(stateManager: stateManager);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "   " });

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task QuickConnectAuthorize_UserSyncFails_Returns403WithReason()
    {
        // User does not exist and auto-creation is disabled, so SyncUserAsync throws.
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "unknown-user"));
        var userManager = Substitute.For<IUserManager>();
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = false,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = true }]
        });
        var controller = MakeController(stateManager: stateManager, userManager: userManager);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        var denied = Assert.IsType<ContentResult>(result);
        Assert.Equal(403, denied.StatusCode);
        Assert.StartsWith("text/plain", denied.ContentType);
        Assert.Contains("auto-creation is disabled", denied.Content);
    }

    [Fact]
    public async Task QuickConnectAuthorize_Success_ReturnsOkAndInvalidatesSession()
    {
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var (userManager, _) = MakeSyncableUser("alice", "keycloak");
        ConfigureForSyncableUser("alice", "keycloak");
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), "123456").Returns(Task.FromResult(true));
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        Assert.IsType<OkObjectResult>(result);
        // The one-time session must be invalidated so the token can't be replayed.
        Assert.Null(stateManager.PeekAuthorizedSession(token!));
    }

    [Fact]
    public async Task QuickConnectAuthorize_CodeTrimmed_StillMatches()
    {
        // A code pasted with surrounding whitespace must still authorize.
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var (userManager, _) = MakeSyncableUser("alice", "keycloak");
        ConfigureForSyncableUser("alice", "keycloak");
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), "123456").Returns(Task.FromResult(true));
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "  123456  " });

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task QuickConnectAuthorize_AuthorizationRejected_ReturnsBadRequestAndKeepsSessionValid()
    {
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var (userManager, _) = MakeSyncableUser("alice", "keycloak");
        ConfigureForSyncableUser("alice", "keycloak");
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), Arg.Any<string>()).Returns(Task.FromResult(false));
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "999999" });

        Assert.IsType<BadRequestObjectResult>(result);
        // A retry with the correct code should still be possible.
        Assert.NotNull(stateManager.PeekAuthorizedSession(token!));
    }

    [Fact]
    public async Task QuickConnectAuthorize_RetryAfterBadCode_DoesNotReProvisionTheUser()
    {
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var (userManager, _) = MakeSyncableUser("alice", "keycloak");
        ConfigureForSyncableUser("alice", "keycloak");
        _fixture.Plugin.Configuration.ManageUserPolicy = false;
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), "999999").Returns(Task.FromResult(false));
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), "123456").Returns(Task.FromResult(true));
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);

        var rejected = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "999999" });
        var accepted = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        Assert.IsType<BadRequestObjectResult>(rejected);
        Assert.IsType<OkObjectResult>(accepted);
        // The retry re-checks the sign-in but never provisions again.
        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }

    [Theory]
    [InlineData("link removed")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("no subject")]
    [InlineData("no longer admitted")]
    [InlineData("role removed")]
    public async Task QuickConnectAuthorize_RetryAfterAccessChanged_DoesNotAuthorize(string change)
    {
        var session = change == "no subject"
            ? new AuthorizedSession { ProviderId = "keycloak", Username = "alice", Roles = [] }
            : MakeQcSession();
        var (userManager, user, quickConnect, controller, token, _) = await SetUpFailedFirstAttempt(session);

        switch (change)
        {
            case "link removed":
                _fixture.MapStore.ReplaceWithLink(new UserProviderEntry
                {
                    Username = "alice", ProviderId = "keycloak", UserId = user.Id.ToString(), AdminLinked = true,
                    ExpectedUsername = "someone-else"
                });
                break;
            case "disabled":
                user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
                break;
            case "deleted":
                userManager.GetUserById(user.Id).Returns((User?)null);
                userManager.GetUserByName("alice").Returns((User?)null);
                break;
            case "no longer admitted":
                _fixture.Plugin.Configuration.AllowedGroups = ["staff"];
                break;
            case "role removed":
                _fixture.Plugin.Configuration.ManageUserPolicy = true;
                break;
        }

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        Assert.IsNotType<OkObjectResult>(result);
        await quickConnect.DidNotReceive().AuthorizeRequest(Arg.Any<Guid>(), "123456");
        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task QuickConnectAuthorize_UnknownCode_ReturnsBadRequestAndKeepsSessionValid()
    {
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var (userManager, _) = MakeSyncableUser("alice", "keycloak");
        ConfigureForSyncableUser("alice", "keycloak");
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), Arg.Any<string>())
            .Returns<bool>(_ => throw new ResourceNotFoundException());
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "000000" });

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.NotNull(stateManager.PeekAuthorizedSession(token!));
    }

    [Fact]
    public async Task QuickConnectAuthorize_QuickConnectNotActive_ReturnsBadRequest()
    {
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var (userManager, _) = MakeSyncableUser("alice", "keycloak");
        ConfigureForSyncableUser("alice", "keycloak");
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), Arg.Any<string>())
            .Returns<bool>(_ => throw new AuthenticationException());
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "000000" });

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task QuickConnectAuthorize_UserSyncThrowsUnexpected_Returns500AndKeepsSessionValid()
    {
        // Anything other than InvalidOperationException from the sync path (DB timeout, transient
        // Jellyfin API error) must land on the catch-all, not propagate unhandled.
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns<User?>(_ => throw new TimeoutException("db timeout"));
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = true }]
        });
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        Assert.Equal(500, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.NotNull(stateManager.PeekAuthorizedSession(token!));
    }

    [Fact]
    public async Task QuickConnectAuthorize_AuthorizeThrowsUnexpected_Returns500AndKeepsSessionValid()
    {
        // Safety net for when the by-name exception filters go stale against a future core version.
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "alice", providerId: "keycloak"));
        var (userManager, _) = MakeSyncableUser("alice", "keycloak");
        ConfigureForSyncableUser("alice", "keycloak");
        var quickConnect = Substitute.For<IQuickConnect>();
        quickConnect.IsEnabled.Returns(true);
        quickConnect.AuthorizeRequest(Arg.Any<Guid>(), Arg.Any<string>())
            .Returns<bool>(_ => throw new TimeoutException("quick connect backend timeout"));
        var controller = MakeController(stateManager: stateManager, userManager: userManager, quickConnect: quickConnect);

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "000000" });

        Assert.Equal(500, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.NotNull(stateManager.PeekAuthorizedSession(token!));
    }

    [Fact]
    public void GetProviders_ServerBaseUrlWithoutTheBasePath_IsUsedAsGiven()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            ServerBaseUrl = "https://custom.server",
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", DisplayName = "Keycloak", Enabled = true }]
        });
        var controller = MakeController();
        controller.HttpContext.Request.PathBase = new PathString("/jellyfin");

        var ok = Assert.IsType<OkObjectResult>(controller.GetProviders());

        Assert.Contains("https://custom.server/sso/OIDC/Start/keycloak", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Theory]
    [InlineData("access_denied", "Authentication failed: access_denied")]
    [InlineData("Call 555-0100", "Authentication failed: the identity provider reported an error")]
    public async Task Callback_Error_ShowsOnlyKnownCodes(string error, string shown)
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        var controller = MakeController();
        controller.HttpContext.Request.QueryString = QueryString.Create("error", error);

        var page = Assert.IsType<ContentResult>(await controller.Callback("keycloak", null, null));

        Assert.Contains(shown, page.Content);
        Assert.DoesNotContain("555-0100", page.Content);
    }

    [Fact]
    public async Task QuickConnectAuthorize_ServerErrorOnRetry_KeepsTheSession()
    {
        var (userManager, user, _, controller, token, stateManager) = await SetUpFailedFirstAttempt(MakeQcSession());
        userManager.GetUserById(user.Id).Returns<User?>(_ => throw new InvalidOperationException("database"));
        userManager.GetUserByName("alice").Returns<User?>(_ => throw new InvalidOperationException("database"));

        var result = await controller.QuickConnectAuthorize(
            "keycloak", new QuickConnectAuthorizeRequest { Token = token!, Code = "123456" });

        Assert.Equal(500, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.NotNull(stateManager.PeekAuthorizedSession(token!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstSignIn_WithNoMatchingRole_CreatesNoAccount(bool quickConnect)
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", Enabled = true }]
        });
        var stateManager = new StateManager(NullLogger<StateManager>.Instance);
        var token = stateManager.StoreAuthorizedSession(MakeQcSession(username: "newcomer"))!;
        var userManager = Substitute.For<IUserManager>();
        var controller = MakeController(stateManager: stateManager, userManager: userManager);

        var result = quickConnect
            ? await controller.QuickConnectAuthorize(
                "keycloak", new QuickConnectAuthorizeRequest { Token = token, Code = "123456" })
            : await controller.Authenticate("keycloak", new AuthenticateRequest { Token = token });

        Assert.Equal(403, Assert.IsType<ContentResult>(result).StatusCode);
        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }
}
