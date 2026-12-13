using System;
using System.Net;
using System.Net.Http;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.OIDC.Api;
using Jellyfin.Plugin.OIDC.Configuration;
using Jellyfin.Plugin.OIDC.Services;
using Jellyfin.Plugin.OIDC.Tests.Fixtures;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.OIDC.Tests.Api;

[Xunit.Collection("OidcPlugin")]
public class ConfigControllerTests
{
    // Authority values below deliberately use IP literals (never bare hostnames) so
    // AuthorityGuard's DNS-resolution path is never exercised against real DNS in tests -
    // it short-circuits on IPAddress.TryParse instead.

    private readonly PluginTestFixture _fixture;

    public ConfigControllerTests(PluginTestFixture fixture) => _fixture = fixture;

    private static string DiscoveryDocument(string authority) => $$"""
        {
            "issuer": "{{authority}}",
            "authorization_endpoint": "{{authority}}/authorize",
            "token_endpoint": "{{authority}}/token",
            "userinfo_endpoint": "{{authority}}/userinfo",
            "jwks_uri": "{{authority}}/jwks",
            "scopes_supported": ["openid", "profile", "email"]
        }
        """;

    private static ConfigController MakeController(
        HttpMessageHandler handler,
        ILocalizationManager? localization = null,
        IUserManager? userManager = null,
        UserProviderMapStore? store = null)
    {
        userManager ??= Substitute.For<IUserManager>();
        var libraryManager = Substitute.For<ILibraryManager>();
        localization ??= Substitute.For<ILocalizationManager>();
        var rbacService = new RbacService(userManager, libraryManager, localization, NullLogger<RbacService>.Instance);

        var mapStore = store ?? new UserProviderMapStore(
            new System.Collections.Generic.List<UserProviderEntry>(), NullLogger<UserProviderMapStore>.Instance);
        var protocol = new OidcProtocolService(
            TestHttp.GuardedFactory(handler), NullLogger<OidcProtocolService>.Instance);
        return new ConfigController(
            rbacService, localization, protocol, mapStore, userManager, NullLogger<ConfigController>.Instance);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_EmptyAuthority_ReturnsValidationMessage()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        var controller = MakeController(new MockHttpMessageHandler(HttpStatusCode.OK, DiscoveryDocument("https://203.0.113.10")));

        var result = await controller.TestProvider(new ProviderTestRequest { Authority = " " });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("Issuer URL is required", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_HttpErrorFromDiscoveryEndpoint_ReturnsGenericMessage()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        var controller = MakeController(new MockHttpMessageHandler(HttpStatusCode.NotFound, "not found", "text/plain"));

        var result = await controller.TestProvider(new ProviderTestRequest { Authority = "https://203.0.113.10" });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("Unable to retrieve a discovery document", json);
        Assert.DoesNotContain("NotFound", json);
        Assert.DoesNotContain("404", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_TransportExceptionDuringDiscovery_ReturnsGenericMessage()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        var controller = MakeController(new ThrowingHttpMessageHandler(new HttpRequestException("No route to host")));

        var result = await controller.TestProvider(new ProviderTestRequest { Authority = "https://10.0.40.253:9" });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("Unable to retrieve a discovery document", json);
        Assert.DoesNotContain("No route to host", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_DifferentFailureCauses_ReturnIdenticalErrorText()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        var httpErrorController = MakeController(new MockHttpMessageHandler(HttpStatusCode.NotFound, "not found", "text/plain"));
        var transportErrorController = MakeController(new ThrowingHttpMessageHandler(new HttpRequestException("No route to host")));

        var httpErrorResult = await httpErrorController.TestProvider(new ProviderTestRequest { Authority = "https://203.0.113.10" });
        var transportErrorResult = await transportErrorController.TestProvider(new ProviderTestRequest { Authority = "https://10.0.40.253:9" });

        var httpErrorJson = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(httpErrorResult).Value);
        var transportErrorJson = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(transportErrorResult).Value);

        Assert.Equal(httpErrorJson, transportErrorJson);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_LoopbackAuthority_ReturnsBlockedMessageWithoutFetching()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        // Handler would throw if the discovery fetch were ever attempted - proves the guard
        // short-circuits before any network call, not just that the fetch happened to fail.
        var controller = MakeController(new ThrowingHttpMessageHandler(new HttpRequestException("should never be called")));

        var result = await controller.TestProvider(new ProviderTestRequest { Authority = "https://127.0.0.1/realms/test" });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("loopback address", json);
        Assert.DoesNotContain("Unable to retrieve a discovery document", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_LinkLocalAuthority_ReturnsBlockedMessage()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        var controller = MakeController(new ThrowingHttpMessageHandler(new HttpRequestException("should never be called")));

        var result = await controller.TestProvider(new ProviderTestRequest { Authority = "https://169.254.169.254/" });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("link-local address", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_LoopbackAuthority_WithLoopbackOptOut_ProceedsToFetch()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        const string authority = "https://127.0.0.1";
        var controller = MakeController(new MockHttpMessageHandler(HttpStatusCode.OK, DiscoveryDocument(authority)));

        var result = await controller.TestProvider(new ProviderTestRequest
        {
            Authority = authority,
            AllowLoopbackAuthority = true
        });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"Success\":true", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_LinkLocalAuthority_WithOnlyLoopbackOptOut_StillBlocked()
    {
        // Opt-outs must be independent: allowing loopback must not also allow link-local.
        _fixture.SetConfiguration(new PluginConfiguration());
        var controller = MakeController(new ThrowingHttpMessageHandler(new HttpRequestException("should never be called")));

        var result = await controller.TestProvider(new ProviderTestRequest
        {
            Authority = "https://169.254.169.254/",
            AllowLoopbackAuthority = true
        });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("link-local address", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_Rfc1918Authority_DefaultConfig_ProceedsToFetch()
    {
        // RFC1918 is deliberately not blocked by default - no opt-out required.
        _fixture.SetConfiguration(new PluginConfiguration());
        const string authority = "https://10.0.40.10";
        var controller = MakeController(new MockHttpMessageHandler(HttpStatusCode.OK, DiscoveryDocument(authority)));

        var result = await controller.TestProvider(new ProviderTestRequest { Authority = authority });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"Success\":true", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_Rfc1918Authority_WithGlobalBlockEnabled_ReturnsBlockedMessageWithoutFetching()
    {
        _fixture.SetConfiguration(new PluginConfiguration { BlockPrivateNetworkAuthorities = true });
        var controller = MakeController(new ThrowingHttpMessageHandler(new HttpRequestException("should never be called")));

        var result = await controller.TestProvider(new ProviderTestRequest { Authority = "https://10.0.40.10/" });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("private-network address", json);
    }

    [Fact]
    public async System.Threading.Tasks.Task TestProvider_SuccessfulDiscovery_ReturnsIssuerAndEndpoints()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        const string authority = "https://203.0.113.10";
        var controller = MakeController(new MockHttpMessageHandler(HttpStatusCode.OK, DiscoveryDocument(authority)));

        var result = await controller.TestProvider(new ProviderTestRequest { Authority = authority });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"Success\":true", json);
        Assert.Contains("https://203.0.113.10/authorize", json);
        Assert.Contains("https://203.0.113.10/jwks", json);
    }

    [Fact]
    public void GetRatings_ProjectsNameScoreSubScore_OrderedByScore_Deduped()
    {
        var localization = Substitute.For<MediaBrowser.Model.Globalization.ILocalizationManager>();
        localization.GetParentalRatings().Returns(new List<MediaBrowser.Model.Entities.ParentalRating>
        {
            new("PG-13", new MediaBrowser.Model.Entities.ParentalRatingScore(9, null)),
            new("G", new MediaBrowser.Model.Entities.ParentalRatingScore(1, null)),
            new("pg-13", new MediaBrowser.Model.Entities.ParentalRatingScore(9, null)), // dup by name
            new(string.Empty, new MediaBrowser.Model.Entities.ParentalRatingScore(0, null)), // dropped
        });

        var controller = MakeController(new MockHttpMessageHandler(HttpStatusCode.OK, "{}"), localization);

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.GetRatings());
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);

        Assert.Equal("[{\"Name\":\"G\",\"Score\":1,\"SubScore\":null},{\"Name\":\"PG-13\",\"Score\":9,\"SubScore\":null}]", json);
    }

    // ── identity links ─────────────────────────────────────────────────────────

    private void ConfigureKeycloak()
        => _fixture.SetConfiguration(new PluginConfiguration
        {
            Providers = [new OidcProviderConfig { ProviderId = "keycloak" }]
        });

    private (ConfigController Controller, UserProviderMapStore Store, User User) MakeLinkController()
    {
        ConfigureKeycloak();
        var user = new User("alice", "local", "reset");
        var userManager = TestUsers.ManagerFor(user);
        var store = _fixture.MapStore;
        var controller = MakeController(
            new MockHttpMessageHandler(HttpStatusCode.OK, string.Empty), userManager: userManager, store: store);
        return (controller, store, user);
    }

    [Fact]
    public async System.Threading.Tasks.Task CreateLink_TwoAtOnceForOneName_LeaveOnePendingLink()
    {
        var (_, store, _) = MakeLinkController();
        var users = new[] { "carol", "dave", "erin" }.Select(n => new User(n, "local", "reset")).ToArray();
        store.Upsert(new UserProviderEntry
        {
            Username = "carol", ProviderId = "keycloak", UserId = users[0].Id.ToString(), AdminLinked = true
        });

        // Holds each request inside the name check until the other arrives, or gives up.
        using var bothChecking = new System.Threading.Barrier(2);
        User? Carol()
        {
            bothChecking.SignalAndWait(TimeSpan.FromMilliseconds(500));
            return users[0];
        }

        var userManager = Substitute.For<IUserManager>();
        foreach (var user in users)
        {
            userManager.GetUserById(user.Id).Returns(user);
        }

        userManager.GetUserById(users[0].Id).Returns(_ => Carol());
        userManager.GetUserByName("shared").Returns(_ => { Carol(); return null; });
        var controller = MakeController(
            new MockHttpMessageHandler(HttpStatusCode.OK, string.Empty), userManager: userManager, store: store);

        await System.Threading.Tasks.Task.WhenAll(users.Skip(1).Select(user => System.Threading.Tasks.Task.Run(
            () => controller.CreateLink(new IdentityLinkRequest
            {
                UserId = user.Id, ProviderId = "keycloak", ExpectedUsername = "shared"
            }))));

        Assert.Single(store.Snapshot(), e => e.ExpectedUsername == "shared");
    }

    [Fact]
    public void CreateLink_AddsAPendingRow_ReplacingTheOldIdentity()
    {
        var (controller, store, user) = MakeLinkController();
        store.Upsert(UserProviderMapStore.CreateEntry("alice", "old-idp", "old-sub", user.Id.ToString(), string.Empty, false));

        var result = controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "KEYCLOAK", Replace = true });

        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(result);
        Assert.True(store.IsRevoked("old-idp", "old-sub"));
        var row = Assert.Single(store.Snapshot(), e => !e.Revoked);
        Assert.Equal("keycloak", row.ProviderId);
        Assert.Empty(row.Subject);
        Assert.True(store.IsAdminLinked("keycloak", user.Id, "alice", "new-sub"));
    }

    [Theory]
    [InlineData("nope", true)]
    [InlineData("keycloak", false)]
    public void CreateLink_UnknownProviderOrUser_IsRejected(string providerId, bool knownUser)
    {
        var (controller, store, user) = MakeLinkController();

        var result = controller.CreateLink(
            new IdentityLinkRequest { UserId = knownUser ? user.Id : Guid.NewGuid(), ProviderId = providerId });

        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(result);
        Assert.Empty(store.Snapshot());
    }

    [Fact]
    public void CreateLink_OverAClaimedIdentity_NeedsConfirmation()
    {
        var (controller, store, user) = MakeLinkController();
        store.Upsert(UserProviderMapStore.CreateEntry("alice", "keycloak", "sub-1", user.Id.ToString(), string.Empty, false));

        var refused = controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak" });

        Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(refused);
        Assert.Equal("sub-1", Assert.Single(store.Snapshot()).Subject);

        controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak", Replace = true });

        Assert.Empty(Assert.Single(store.Snapshot(), e => !e.Revoked).Subject);
        Assert.True(store.IsRevoked("keycloak", "sub-1"));
    }

    [Fact]
    public void CreateLink_BlankIdpUsername_WhenTheIdpSendsAnotherName_AsksForIt()
    {
        var (controller, store, user) = MakeLinkController();
        var row = UserProviderMapStore.CreateEntry("alice", "keycloak", "sub-1", user.Id.ToString(), string.Empty, false);
        row.IdpUsername = "asmith";
        store.Upsert(row);

        var request = new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak", Replace = true };
        var refused = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(controller.CreateLink(request));

        Assert.Equal(428, refused.StatusCode);
        Assert.Contains("asmith", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Equal("sub-1", Assert.Single(store.Snapshot()).Subject);

        // Naming it, even as the account name, is an explicit choice.
        request.ExpectedUsername = "alice";
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(controller.CreateLink(request));
    }

    [Fact]
    public void Links_ListAndRemove_CoverRowsWithoutAUserId_ButNotOrdinaryClaimedRows()
    {
        var (controller, store, user) = MakeLinkController();
        store.Upsert(UserProviderMapStore.CreateEntry("alice", "keycloak", "sub-1", user.Id.ToString(), string.Empty, false));
        store.Upsert(new UserProviderEntry { Username = "legacy", ProviderId = "keycloak" });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.GetLinks());

        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("legacy", json);
        Assert.DoesNotContain("alice", json);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(controller.DeleteLink("keycloak", user.Id.ToString()));
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(controller.DeleteLink("keycloak", username: "legacy"));
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(controller.DeleteLink("keycloak", username: "legacy"));
    }

    [Fact]
    public void DeleteLink_LeavesTheAccountUnclaimableByUsername_UntilLinkedAgain()
    {
        var (controller, store, user) = MakeLinkController();
        controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak" });

        controller.DeleteLink("keycloak", user.Id.ToString("N"));

        var bind = store.BindOidcLogin(
            "keycloak", "stranger", "alice", user.Id.ToString(), string.Empty, false, trustLink: false);
        Assert.Equal(MapBindOutcome.Revoked, bind.Outcome);
        Assert.False(store.IsAdminLinked("keycloak", user.Id, "alice", "stranger"));

        // Relinking needs no "replace" confirmation: the removed link holds no identity.
        var relinked = controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak" });
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(relinked);
        Assert.True(store.IsAdminLinked("keycloak", user.Id, "alice", "new-sub"));
    }

    [Fact]
    public void CreateLink_DoesNotTouchAnAccountThatUsedToHaveThisName()
    {
        // "bob" was renamed to "robert" in the dashboard (his row still says bob), then a new "bob" was added.
        var (controller, store, user) = MakeLinkController();
        var robert = Guid.NewGuid();
        store.Upsert(UserProviderMapStore.CreateEntry("alice", "keycloak", "sub-a", robert.ToString(), string.Empty, false));

        var result = controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak" });

        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(result);
        Assert.Equal(robert.ToString(), store.FindBySubject("keycloak", "sub-a")!.UserId);
    }

    [Fact]
    public void Links_AreListedUnderTheCurrentName_AndRemovedByUserId()
    {
        var (controller, store, user) = MakeLinkController();
        store.Upsert(new UserProviderEntry
        {
            Username = "old-name", ProviderId = "keycloak", UserId = user.Id.ToString(), AdminLinked = true
        });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.GetLinks());
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);

        Assert.Contains("\"Username\":\"alice\"", json);
        Assert.Contains(user.Id.ToString(), json);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(controller.DeleteLink("keycloak", username: "old-name"));
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(controller.DeleteLink("keycloak", user.Id.ToString()));
    }

    [Theory]
    [InlineData("jdoe", "JDoe")] // same IdP username twice
    [InlineData(null, "bob")] // the other account's own name, which its link waits for
    [InlineData("alice", null)] // our name, already expected by the other
    public void CreateLink_RefusesASecondPendingLinkForTheSameName(string? first, string? second)
    {
        ConfigureKeycloak();
        var alice = new User("alice", "local", "reset");
        var bob = new User("bob", "local", "reset");
        var userManager = TestUsers.ManagerFor(alice, bob);
        var controller = MakeController(
            new MockHttpMessageHandler(HttpStatusCode.OK, string.Empty), userManager: userManager, store: _fixture.MapStore);
        IdentityLinkRequest Link(User user, string? expected)
            => new() { UserId = user.Id, ProviderId = "keycloak", ExpectedUsername = expected };

        controller.CreateLink(Link(bob, first));
        var refused = controller.CreateLink(Link(alice, second));

        var status = Assert.IsType<Microsoft.AspNetCore.Mvc.UnprocessableEntityObjectResult>(refused);
        Assert.Equal(422, status.StatusCode);
        Assert.Single(_fixture.MapStore.Snapshot());

        // Re-linking the account that holds the name is fine.
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(controller.CreateLink(Link(bob, first)));
    }

    [Fact]
    public void CreateLink_WithoutAUserId_IsABadRequest()
    {
        ConfigureKeycloak();
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(Guid.Empty).Returns<User?>(_ => throw new ArgumentException("Guid can't be empty"));
        var controller = MakeController(
            new MockHttpMessageHandler(HttpStatusCode.OK, string.Empty), userManager: userManager, store: _fixture.MapStore);

        var result = controller.CreateLink(new IdentityLinkRequest { ProviderId = "keycloak" });

        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(result);
    }

    [Fact]
    public void CreateLink_KeepsTheExpectedIdpUsername()
    {
        var (controller, store, user) = MakeLinkController();

        controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak", ExpectedUsername = " jdoe " });

        Assert.Equal("jdoe", Assert.Single(store.Snapshot()).ExpectedUsername);
        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.GetLinks());
        Assert.Contains("\"ExpectedUsername\":\"jdoe\"", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    // An old row can have no provider; model binding would reject the empty value if it were required.
    [Fact]
    public void DeleteLink_AcceptsAnEmptyProviderId()
    {
        var parameter = typeof(ConfigController).GetMethod(nameof(ConfigController.DeleteLink))!.GetParameters()[0];
        Assert.Equal(
            System.Reflection.NullabilityState.Nullable,
            new System.Reflection.NullabilityInfoContext().Create(parameter).WriteState);

        var (controller, store, _) = MakeLinkController();
        store.Upsert(new UserProviderEntry { Username = "old", ProviderId = string.Empty });
        store.Upsert(new UserProviderEntry { Username = "keep", ProviderId = "keycloak" });

        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(controller.DeleteLink(null, username: "old"));
        Assert.False(store.Snapshot().Single(e => e.Username == "keep").Revoked);
    }

    [Fact]
    public void CreateLink_OverAPendingLinkAtAnotherProvider_NeedsConfirmation()
    {
        var (controller, store, user) = MakeLinkController();
        store.Upsert(new UserProviderEntry
        {
            Username = "alice", ProviderId = "other", UserId = user.Id.ToString(), AdminLinked = true
        });

        var refused = Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(
            controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak" }));

        Assert.Contains("\"Replaces\":\"other\"", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Equal("other", Assert.Single(store.Snapshot()).ProviderId);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(
            controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak", Replace = true }));
        Assert.Equal("keycloak", Assert.Single(store.Snapshot()).ProviderId);
    }

    [Theory]
    [InlineData("alice")]
    [InlineData("")]
    public void CreateLink_ThatWouldMoveAnotherAccountsSignIn_NeedsConfirmation(string recordedIdpUsername)
    {
        var (_, store, user) = MakeLinkController();
        var other = new User(recordedIdpUsername.Length > 0 ? "samuel" : "alice", "local", "reset");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(user.Id).Returns(user);
        userManager.GetUserById(other.Id).Returns(other);
        var controller = MakeController(
            new MockHttpMessageHandler(HttpStatusCode.OK, string.Empty), userManager: userManager, store: store);
        store.Upsert(UserProviderMapStore.CreateEntry(
            other.Username, "keycloak", "sub-1", other.Id.ToString(), string.Empty, false, recordedIdpUsername));

        var refused = Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(
            controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak" }));

        Assert.Contains($"\"MovesFrom\":\"{other.Username}\"", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Single(store.Snapshot());
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(
            controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak", Replace = true }));
    }

    [Fact]
    public void Links_WithAnUnreadableIdentityMap_AreUnavailable()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"oidc-mapstore-{Guid.NewGuid():N}.json");
        System.IO.File.WriteAllText(path, "[,]");
        var store = new UserProviderMapStore(
            path, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserProviderMapStore>.Instance);
        var controller = MakeController(new MockHttpMessageHandler(HttpStatusCode.OK, string.Empty), store: store);

        try
        {
            foreach (var result in new[]
                     {
                         controller.GetLinks(),
                         controller.CreateLink(new IdentityLinkRequest { UserId = Guid.NewGuid() }),
                         controller.DeleteLink("keycloak", username: "alice")
                     })
            {
                Assert.Equal(503, Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(result).StatusCode);
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void Links_ThatCannotBeSaved_AreReported()
    {
        ConfigureKeycloak();
        var user = new User("alice", "local", "reset");
        var userManager = TestUsers.ManagerFor(user);
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"oidc-missing-{Guid.NewGuid():N}", "map.json");
        var store = new UserProviderMapStore(
            path, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserProviderMapStore>.Instance);
        var controller = MakeController(
            new MockHttpMessageHandler(HttpStatusCode.OK, string.Empty), userManager: userManager, store: store);

        var link = controller.CreateLink(new IdentityLinkRequest { UserId = user.Id, ProviderId = "keycloak" });
        var unlink = controller.DeleteLink("keycloak", user.Id.ToString());

        Assert.Equal(507, Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(link).StatusCode);
        Assert.Equal(507, Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(unlink).StatusCode);
        Assert.True(Assert.Single(store.Snapshot()).Revoked);
    }
}
