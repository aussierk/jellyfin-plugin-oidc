using System.Reflection;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.OIDC.Configuration;
using Jellyfin.Plugin.OIDC.Services;
using Jellyfin.Plugin.OIDC.Tests.Fixtures;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.OIDC.Tests.Services;

[Xunit.Collection("OidcPlugin")]
public class UserSyncServiceTests
{
    private const string OidcProviderId = "Jellyfin.Plugin.OIDC.Auth.OidcAuthProvider";
    private const string LocalProviderId = "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider";
    private const string PasswordResetProviderId = "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider";

    private readonly PluginTestFixture _fixture;

    public UserSyncServiceTests(PluginTestFixture fixture) => _fixture = fixture;

    private UserSyncService MakeService(IUserManager userManager)
    {
        // These tests are about which account a sign-in gets. Role refusal has its own tests.
        _fixture.Plugin.Configuration.ManageUserPolicy = false;

        var libraryManager = Substitute.For<ILibraryManager>();
        var rbac = new RbacService(
            userManager, libraryManager, Substitute.For<ILocalizationManager>(), NullLogger<RbacService>.Instance);

        // Not exercised by these tests (no profile-image sync coverage here).
        var profileImageService = new ProfileImageService(
            TestHttp.GuardedFactory(),
            userManager,
            Substitute.For<IServerConfigurationManager>(),
            Substitute.For<IProviderManager>(),
            NullLogger<ProfileImageService>.Instance);
        return new UserSyncService(userManager, rbac, profileImageService, _fixture.MapStore, NullLogger<UserSyncService>.Instance);
    }

    private static User MakeOidcUser(string username, bool disabled = false)
    {
        var user = new User(username, OidcProviderId, PasswordResetProviderId);
        if (disabled)
        {
            user.SetPermission(PermissionKind.IsDisabled, true);
        }

        return user;
    }

    private static User MakeLocalUser(string username)
        => new User(username, LocalProviderId, PasswordResetProviderId);

    // ── username validation ────────────────────────────────────────────────────

    [Fact]
    public async Task EmptyUsername_Throws()
    {
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(Substitute.For<IUserManager>()).SyncUserAsync("", null, null, null, false, "keycloak", []));
    }

    [Fact]
    public async Task WhitespaceUsername_Throws()
    {
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(Substitute.For<IUserManager>()).SyncUserAsync("   ", null, null, null, false, "keycloak", []));
    }

    [Fact]
    public async Task Username255Chars_IsValid()
    {
        // 255 chars is exactly at the limit.
        var atLimit = new string('a', 255);
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName(atLimit).Returns(MakeOidcUser(atLimit));
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            UserProviderMap = [new UserProviderEntry { Username = atLimit, ProviderId = "keycloak" }]
        });

        var userId = await MakeService(userManager).SyncUserAsync(atLimit, null, null, null, false, "keycloak", []);

        Assert.NotEqual(Guid.Empty, userId);
    }

    [Fact]
    public async Task Username256Chars_Throws()
    {
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });
        var overLimit = new string('a', 256);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(Substitute.For<IUserManager>()).SyncUserAsync(overLimit, null, null, null, false, "keycloak", []));
    }

    [Fact]
    public async Task ControlCharUsername_Throws()
    {
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(Substitute.For<IUserManager>()).SyncUserAsync("alice\x00", null, null, null, false, "keycloak", []));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("../etc")]
    public async Task PathSeparatorInUsername_Throws(string username)
    {
        // Must fail here with a clean InvalidOperationException (-> 403), not fall through to
        // CreateUserAsync and surface as an unhandled ArgumentException (-> 500).
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(Substitute.For<IUserManager>()).SyncUserAsync(username, null, null, null, false, "keycloak", []));
    }

    [Fact]
    public async Task CreateUserAsync_RejectsUsername_MappedToCleanDeny()
    {
        // A username the up-front checks let through but Jellyfin's own rules reject: the
        // ArgumentException must be mapped to InvalidOperationException (-> 403), not bubble as a 500.
        var userManager = Substitute.For<IUserManager>();
        userManager.CreateUserAsync("weird.name")
            .Returns<Task<User>>(_ => Task.FromException<User>(new ArgumentException("Usernames can contain unicode symbols, numbers...")));
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(userManager).SyncUserAsync("weird.name", null, null, null, false, "keycloak", []));
        Assert.IsType<ArgumentException>(ex.InnerException);
    }

    // ── new user creation ──────────────────────────────────────────────────────

    [Fact]
    public async Task NewUser_AutoCreateEnabled_ReturnsNewUserId()
    {
        var newUser = MakeOidcUser("alice");
        var userManager = TestUsers.ManagerThatCreates(newUser);
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });

        var userId = await MakeService(userManager).SyncUserAsync("alice", "Alice", null, null, false, "keycloak", []);

        Assert.Equal(newUser.Id, userId);
    }

    [Fact]
    public async Task NewUser_AutoCreateEnabled_SetsOidcAuthProvider()
    {
        var newUser = MakeOidcUser("alice");
        var userManager = TestUsers.ManagerThatCreates(newUser);
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });

        await MakeService(userManager).SyncUserAsync("alice", "Alice", null, null, false, "keycloak", []);

        Assert.Equal(OidcProviderId, newUser.AuthenticationProviderId);
    }

    [Fact]
    public async Task NewUser_AutoCreateEnabled_RegistersInUserProviderMap()
    {
        var userManager = TestUsers.ManagerThatCreates(MakeOidcUser("alice"));
        var config = new PluginConfiguration { AutoCreateUsers = true };
        _fixture.SetConfiguration(config);

        await MakeService(userManager).SyncUserAsync("alice", null, null, null, false, "keycloak", []);

        Assert.Contains(config.UserProviderMap,
            e => e.Username == "alice" && e.ProviderId == "keycloak");
    }

    [Fact]
    public async Task NewUser_AutoCreateDisabled_Throws()
    {
        var userManager = Substitute.For<IUserManager>();
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = false });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(userManager).SyncUserAsync("alice", null, null, null, false, "keycloak", []));
    }

    // ── existing OIDC user ─────────────────────────────────────────────────────

    [Fact]
    public async Task ExistingOidcUser_SameProvider_ReturnsUserId()
    {
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            UserProviderMap = [new UserProviderEntry { Username = "alice", ProviderId = "keycloak" }]
        });

        var userId = await MakeService(userManager).SyncUserAsync("alice", null, null, null, false, "keycloak", []);

        Assert.Equal(user.Id, userId);
    }

    [Fact]
    public async Task ExistingOidcUser_CrossProvider_Throws()
    {
        // Alice was created by "keycloak"; "okta" tries to log in as alice.
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            UserProviderMap = [new UserProviderEntry { Username = "alice", ProviderId = "keycloak" }]
        });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(userManager).SyncUserAsync("alice", null, null, null, false, "okta", []));
    }

    // ── cross-provider account reclaim by verified email ──────────────────────

    [Fact]
    public async Task LinkExistingUsersByEmail_CrossProvider_ReclaimsAndReownsRow()
    {
        // Alice was owned by "keycloak"; the admin switched to "authentik". Same username, matching verified email.
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        userManager.GetUserById(user.Id).Returns(user);
        var config = new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "authentik", TrustedForEmailLinking = true }],
            UserProviderMap = [new UserProviderEntry
            {
                Username = "alice", ProviderId = "keycloak", Subject = "old-sub", UserId = user.Id.ToString(),
                Email = "alice@example.com", EmailVerified = true
            }]
        };
        _fixture.SetConfiguration(config);

        var userId = await MakeService(userManager)
            .SyncUserAsync("alice", null, "new-sub", "alice@example.com", emailVerified: true, "authentik", []);

        Assert.Equal(user.Id, userId);
        var row = Assert.Single(config.UserProviderMap);
        Assert.Equal("authentik", row.ProviderId);
        Assert.Equal("new-sub", row.Subject);
    }

    [Fact]
    public async Task LinkExistingUsersByEmail_CrossProvider_DifferentUsername_Reclaims()
    {
        // alice2's login resolves via the by-email link, not by username (which also changed).
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(user.Id).Returns(user);
        userManager.GetUserByName("alice2").Returns((User?)null);
        var config = new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "authentik", TrustedForEmailLinking = true }],
            UserProviderMap = [new UserProviderEntry
            {
                Username = "alice", ProviderId = "keycloak", Subject = "old-sub", UserId = user.Id.ToString(),
                Email = "alice@example.com", EmailVerified = true
            }]
        };
        _fixture.SetConfiguration(config);

        var userId = await MakeService(userManager)
            .SyncUserAsync("alice2", null, "new-sub", "alice@example.com", emailVerified: true, "authentik", []);

        Assert.Equal(user.Id, userId);
        var row = Assert.Single(config.UserProviderMap);
        Assert.Equal("authentik", row.ProviderId);
    }

    [Fact]
    public async Task UsernameOnlyMatch_CrossProvider_WithoutVerifiedEmail_StillThrows()
    {
        // No verified email at all - the cross-provider-takeover protection must still hold.
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            UserProviderMap = [new UserProviderEntry { Username = "alice", ProviderId = "keycloak" }]
        });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => MakeService(userManager)
            .SyncUserAsync("alice", null, "new-sub", null, emailVerified: false, "authentik", []));
    }

    // ── same-provider subject mismatch (username collision) ────────────────────
    // Regression coverage for a silent-impersonation bug: a second principal at the SAME
    // provider presenting a colliding preferred_username must not be let in as (or overwrite
    // ownership of) the existing account just because the username matched.

    [Fact]
    public async Task SameProvider_UsernameMatchWithDifferingSubject_NoVerifiedEmail_Throws()
    {
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            UserProviderMap = [new UserProviderEntry
            {
                Username = "alice", ProviderId = "keycloak", Subject = "victim-sub", UserId = user.Id.ToString()
            }]
        });

        // Same provider, same preferred_username, but a different subject and no verified email
        // to vouch for the caller - must be denied, not silently authenticated as alice.
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => MakeService(userManager)
            .SyncUserAsync("alice", null, "attacker-sub", null, emailVerified: false, "keycloak", []));
    }

    [Fact]
    public async Task SameProvider_UsernameMatchWithDifferingSubject_UnvouchedVerifiedEmail_Throws()
    {
        // The caller supplies a DIFFERENT verified email (not the account's stored one), so the
        // byEmail lookup at the top of SyncUserAsync can't vouch for them either - this must not
        // be enough to rewrite the account's ownership to the attacker's subject.
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        var config = new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", TrustedForEmailLinking = true }],
            UserProviderMap = [new UserProviderEntry
            {
                Username = "alice", ProviderId = "keycloak", Subject = "victim-sub", UserId = user.Id.ToString(),
                Email = "alice@example.com", EmailVerified = true
            }]
        };
        _fixture.SetConfiguration(config);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => MakeService(userManager)
            .SyncUserAsync("alice", null, "attacker-sub", "attacker@evil.com", emailVerified: true, "keycloak", []));

        // Ownership must be untouched - the old bug rewrote Subject/UserId here instead of throwing.
        var row = Assert.Single(config.UserProviderMap);
        Assert.Equal("victim-sub", row.Subject);
        Assert.Equal(user.Id.ToString(), row.UserId);
    }

    [Fact]
    public async Task SameProvider_UsernameMatchWithDifferingSubject_VouchedByMatchingVerifiedEmail_Reclaims()
    {
        // Legitimate case (must keep working): the caller's verified email matches the account's
        // stored verified email, so the byEmail link vouches for them even though their subject
        // (e.g. after an IdP-side identity rebuild) differs from what's on file.
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(user.Id).Returns(user);
        userManager.GetUserByName("alice").Returns(user);
        var config = new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", TrustedForEmailLinking = true }],
            UserProviderMap = [new UserProviderEntry
            {
                Username = "alice", ProviderId = "keycloak", Subject = "old-sub", UserId = user.Id.ToString(),
                Email = "alice@example.com", EmailVerified = true
            }]
        };
        _fixture.SetConfiguration(config);

        var userId = await MakeService(userManager)
            .SyncUserAsync("alice", null, "new-sub", "alice@example.com", emailVerified: true, "keycloak", []);

        Assert.Equal(user.Id, userId);
        Assert.Equal("new-sub", Assert.Single(config.UserProviderMap).Subject);
    }

    // ── email-link trust gate + admin exclusion ──────────────────────────────

    [Fact]
    public async Task LinkExistingUsersByEmail_ProviderNotTrusted_DoesNotLink_CreatesNewAccount()
    {
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(user.Id).Returns(user);
        userManager.GetUserByName("alice2").Returns((User?)null);
        userManager.CreateUserAsync("alice2").Returns(Task.FromResult(MakeOidcUser("alice2")));
        var config = new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            // "authentik" is configured but NOT TrustedForEmailLinking.
            Providers = [new OidcProviderConfig { ProviderId = "authentik", TrustedForEmailLinking = false }],
            UserProviderMap = [new UserProviderEntry
            {
                Username = "alice", ProviderId = "keycloak", Subject = "old-sub", UserId = user.Id.ToString(),
                Email = "alice@example.com", EmailVerified = true
            }]
        };
        _fixture.SetConfiguration(config);

        var userId = await MakeService(userManager)
            .SyncUserAsync("alice2", null, "new-sub", "alice@example.com", emailVerified: true, "authentik", []);

        Assert.NotEqual(user.Id, userId);
        await userManager.Received(1).CreateUserAsync("alice2");
    }

    [Fact]
    public async Task EmailLink_ToAdministratorAccount_IsRefused()
    {
        var admin = MakeOidcUser("root");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(admin.Id).Returns(admin);
        userManager.GetUserByName("root").Returns(admin);
        var config = new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "authentik", TrustedForEmailLinking = true }],
            UserProviderMap = [new UserProviderEntry
            {
                Username = "root", ProviderId = "keycloak", Subject = "old-sub", UserId = admin.Id.ToString(),
                Email = "root@example.com", EmailVerified = true
            }]
        };
        _fixture.SetConfiguration(config);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => MakeService(userManager)
            .SyncUserAsync("root", null, "new-sub", "root@example.com", emailVerified: true, "authentik", []));
    }

    [Fact]
    public async Task UsernameMatch_ToAdministratorAccount_WithoutSubjectMatch_IsRefused()
    {
        var admin = MakeOidcUser("admin");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("admin").Returns(admin);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            UserProviderMap = [new UserProviderEntry
            {
                Username = "admin", ProviderId = "keycloak", Subject = "real-admin-sub", UserId = admin.Id.ToString()
            }]
        });

        // Fresh subject, username "admin" collides with the existing administrator - must not bind.
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => MakeService(userManager)
            .SyncUserAsync("admin", null, "attacker-sub", null, emailVerified: false, "keycloak", []));
    }

    [Fact]
    public async Task SubjectMatch_ToAdministratorAccount_StillWorks()
    {
        // The safe path: an admin whose OIDC subject is on file signs in normally.
        var admin = MakeOidcUser("admin");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(admin.Id).Returns(admin);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            UserProviderMap = [new UserProviderEntry
            {
                Username = "admin", ProviderId = "keycloak", Subject = "admin-sub", UserId = admin.Id.ToString()
            }]
        });

        var userId = await MakeService(userManager)
            .SyncUserAsync("admin", null, "admin-sub", null, emailVerified: false, "keycloak", []);

        Assert.Equal(admin.Id, userId);
    }

    // ── link precedence ────────────────────────────────────────────────────────

    [Fact]
    public async Task LinkRemovedDuringALogin_WaitsForTheWholeDecision()
    {
        var user = MakeLocalUser("alice");
        var userManager = SetUpExisting(user, false, PendingLink(user));
        Task<bool>? removal = null;
        var landedMidLogin = false;
        userManager.GetUserById(user.Id).Returns(_ =>
        {
            if (removal == null)
            {
                var store = _fixture.MapStore;
                removal = Task.Run(() => store.RemoveLink("keycloak", user.Id.ToString(), null));
                landedMidLogin = removal.Wait(TimeSpan.FromMilliseconds(500));
            }

            return user;
        });

        var id = await MakeService(userManager).SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []);

        Assert.False(landedMidLogin, "the link was removed between two steps of one sign-in");
        Assert.Equal(user.Id, id);
        await removal!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdminLinkForAnotherProvider_DoesNotOpenTheAccount(bool administrator)
    {
        var user = MakeLocalUser("alice");
        user.SetPermission(PermissionKind.IsAdministrator, administrator);
        var link = PendingLink(user);
        link.ProviderId = "okta";
        var userManager = SetUpExisting(user, false, link);

        var ex = await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []));

        Assert.Contains("is not linked to this sign-in", ex.Message);
    }

    // Each source is removed in turn, so the next one down has to win.
    [Theory]
    [InlineData(true, true, true, "linked")]
    [InlineData(false, true, true, "subject")]
    [InlineData(false, false, true, "email")]
    [InlineData(false, false, false, "named")]
    public async Task AccountPrecedence_AdminLinkThenSubjectThenEmailThenUsername(
        bool adminLink, bool subjectRow, bool emailRow, string winner)
    {
        var accounts = new[] { "linked", "subject", "email", "named" }.ToDictionary(n => n, n => MakeOidcUser(n));
        var rows = new List<UserProviderEntry>();
        if (adminLink)
        {
            var link = PendingLink(accounts["linked"]);
            link.ExpectedUsername = "named";
            rows.Add(link);
        }

        if (subjectRow)
        {
            rows.Add(UserProviderMapStore.CreateEntry(
                "subject", "keycloak", "sub-1", accounts["subject"].Id.ToString(), string.Empty, false));
        }

        if (emailRow)
        {
            rows.Add(UserProviderMapStore.CreateEntry(
                "email", "keycloak", subjectRow ? "sub-2" : string.Empty, accounts["email"].Id.ToString(), "a@x.test", true));
        }

        _fixture.SetConfiguration(new PluginConfiguration
        {
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", TrustedForEmailLinking = true }],
            UserProviderMap = rows,
        });
        var userManager = TestUsers.ManagerFor(accounts.Values.ToArray());

        var id = await MakeService(userManager).SyncUserAsync("named", null, "sub-1", "a@x.test", true, "keycloak", []);

        Assert.Equal(accounts[winner].Id, id);
    }

    // ── explicit account links (#31, #35) ──────────────────────────────────────

    private IUserManager SetUpExisting(User user, bool migrateLocal, params UserProviderEntry[] rows)
    {
        _fixture.SetConfiguration(new PluginConfiguration { MigrateLocalUsers = migrateLocal, UserProviderMap = [.. rows] });
        return TestUsers.ManagerFor(user);
    }

    // An administrator's link waiting to be claimed. `userId` defaults to the account's own id.
    private static UserProviderEntry PendingLink(User user, string? userId = null, string expected = "") =>
        new()
        {
            Username = user.Username, ProviderId = "keycloak", UserId = userId ?? user.Id.ToString(),
            ExpectedUsername = expected, AdminLinked = true
        };

    [Theory]
    [InlineData("D")] // as this plugin writes it
    [InlineData("N")] // as Jellyfin's API shows it, for hand-added rows
    [InlineData(null)] // legacy row with no user id
    public async Task AdminWithSubjectlessRow_SignsInAndRecordsTheSubject(string? idFormat)
    {
        var admin = MakeOidcUser("root");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var userManager = SetUpExisting(
            admin, false, PendingLink(admin, idFormat == null ? string.Empty : admin.Id.ToString(idFormat)));

        var id = await MakeService(userManager).SyncUserAsync("root", null, "sub-1", null, false, "keycloak", []);

        Assert.Equal(admin.Id, id);
        Assert.Equal("sub-1", Assert.Single(_fixture.MapStore.Snapshot()).Subject);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // no user id either
    public async Task AdminWithAnOldSubjectlessRow_IsNotClaimableByUsername(bool hasUserId)
    {
        var admin = MakeOidcUser("root");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var userManager = SetUpExisting(admin, false, new UserProviderEntry
        {
            Username = "root", ProviderId = "keycloak", UserId = hasUserId ? admin.Id.ToString() : string.Empty
        });

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("root", null, "stranger", null, false, "keycloak", []));

        Assert.Empty(Assert.Single(_fixture.MapStore.Snapshot()).Subject);
    }

    [Fact]
    public async Task ClaimedLink_RefusesASecondIdentity()
    {
        var admin = MakeOidcUser("root");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var userManager = SetUpExisting(admin, false, PendingLink(admin));
        var service = MakeService(userManager);
        await service.SyncUserAsync("root", null, "sub-1", null, false, "keycloak", []);

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => service.SyncUserAsync("root", null, "sub-2", null, false, "keycloak", []));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedLocalUser_SignsIn_KeepingPasswordUnlessMigrating(bool migrate)
    {
        var local = MakeLocalUser("bob");
        var userManager = SetUpExisting(local, migrate, PendingLink(local));
        var service = MakeService(userManager);

        await service.SyncUserAsync("bob", null, "sub-1", null, false, "keycloak", []);
        await service.SyncUserAsync("bob", null, "sub-1", null, false, "keycloak", []);

        Assert.Equal(migrate ? OidcProviderId : LocalProviderId, local.AuthenticationProviderId);
    }

    [Fact]
    public async Task LinkForAnotherProvider_DoesNotAdmitALocalUser()
    {
        var local = MakeLocalUser("bob");
        var userManager = SetUpExisting(local, false, PendingLink(local));

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("bob", null, "sub-1", null, false, "other", []));
    }

    [Theory]
    [InlineData("keycloak")]
    [InlineData("old-idp")]
    public async Task MigratingLocalUser_AlreadyOwnedByAnotherIdentity_IsRefused(string storedProvider)
    {
        var local = MakeLocalUser("bob");
        var userManager = SetUpExisting(local, true, new UserProviderEntry
        {
            Username = "bob", ProviderId = storedProvider, Subject = "owner", UserId = local.Id.ToString()
        });

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("bob", null, "intruder", null, false, "keycloak", []));

        Assert.Equal(LocalProviderId, local.AuthenticationProviderId);
        Assert.Equal("owner", Assert.Single(_fixture.MapStore.Snapshot()).Subject);
    }

    [Theory]
    [InlineData("")] // legacy row
    [InlineData("sub-1")] // migrated earlier, then switched back to password authentication
    public async Task LocalUser_WithAnOrdinaryRow_IsRefused(string storedSubject)
    {
        var local = MakeLocalUser("bob");
        var userManager = SetUpExisting(local, false, new UserProviderEntry
        {
            Username = "bob", ProviderId = "keycloak", Subject = storedSubject, UserId = local.Id.ToString()
        });

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("bob", null, "sub-1", null, false, "keycloak", []));
    }

    [Fact]
    public async Task SameSubjectAtAnotherProvider_DoesNotBlockALinkedAccount()
    {
        var bob = MakeOidcUser("bob");
        var userManager = SetUpExisting(
            bob,
            false,
            new UserProviderEntry { Username = "alice", ProviderId = "a", Subject = "1", UserId = Guid.NewGuid().ToString() },
            PendingLink(bob));

        var id = await MakeService(userManager).SyncUserAsync("bob", null, "1", null, false, "keycloak", []);

        Assert.Equal(bob.Id, id);
    }

    [Fact]
    public async Task PendingAdminLink_OutranksTheAccountTheIdentityAlreadyOwns()
    {
        var alice = MakeOidcUser("alice");
        var userManager = SetUpExisting(
            alice,
            false,
            new UserProviderEntry { Username = "Alice Smith", ProviderId = "keycloak", Subject = "s", UserId = Guid.NewGuid().ToString() },
            PendingLink(alice));

        var id = await MakeService(userManager).SyncUserAsync("alice", null, "s", null, false, "keycloak", []);

        Assert.Equal(alice.Id, id);
        Assert.Equal("alice", _fixture.MapStore.FindBySubject("keycloak", "s")!.Username);
        var old = Assert.Single(_fixture.MapStore.Snapshot(), e => e.Username == "Alice Smith");
        Assert.True(old.Revoked);
        Assert.Empty(old.Subject);
    }

    // ── links expecting a different IdP username ───────────────────────────────

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LinkExpectingAnIdpUsername_ClaimsTheAccount(bool isAdmin, bool isLocal)
    {
        var john = isLocal ? MakeLocalUser("John Doe") : MakeOidcUser("John Doe");
        john.SetPermission(PermissionKind.IsAdministrator, isAdmin);
        var userManager = SetUpExisting(john, false, PendingLink(john, expected: "jdoe"));
        _fixture.Plugin.Configuration.AutoCreateUsers = true;
        var service = MakeService(userManager);

        Assert.Equal(john.Id, await service.SyncUserAsync("JDoe", null, "sub-j", null, false, "keycloak", []));
        Assert.Equal(john.Id, await service.SyncUserAsync("JDoe", null, "sub-j", null, false, "keycloak", []));

        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
        var row = Assert.Single(_fixture.MapStore.Snapshot());
        Assert.Equal(("sub-j", "John Doe", string.Empty), (row.Subject, row.Username, row.ExpectedUsername));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LinkExpectingAnIdpUsername_IsNotClaimableByTheAccountName(bool isAdmin, bool migrateLocal)
    {
        var john = migrateLocal ? MakeLocalUser("John Doe") : MakeOidcUser("John Doe");
        john.SetPermission(PermissionKind.IsAdministrator, isAdmin);
        var userManager = SetUpExisting(john, migrateLocal, PendingLink(john, expected: "jdoe"));

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("John Doe", null, "stranger", null, false, "keycloak", []));

        Assert.Empty(Assert.Single(_fixture.MapStore.Snapshot()).Subject);
    }

    [Fact]
    public async Task PendingLink_FollowsADashboardRename()
    {
        var robert = MakeOidcUser("robert");
        var link = PendingLink(robert);
        link.Username = "bob";
        var userManager = SetUpExisting(robert, false, link);
        _fixture.Plugin.Configuration.AutoCreateUsers = true;

        var id = await MakeService(userManager).SyncUserAsync("robert", null, "sub-r", null, false, "keycloak", []);

        Assert.Equal(robert.Id, id);
        Assert.Equal("sub-r", Assert.Single(_fixture.MapStore.Snapshot()).Subject);
    }

    // ── removed links ──────────────────────────────────────────────────────────

    /// "John Doe" signs in as "jdoe" through an admin's link, then the admin removes it.
    private async Task<(User John, IUserManager UserManager, UserSyncService Service)> SetUpRemovedLink()
    {
        var john = MakeOidcUser("John Doe");
        var userManager = SetUpExisting(john, false, PendingLink(john));
        userManager.CreateUserAsync(Arg.Any<string>()).Returns(c => Task.FromResult(MakeOidcUser(c.Arg<string>())));
        _fixture.Plugin.Configuration.AutoCreateUsers = true;
        var service = MakeService(userManager);
        // Claimed by hand: "jdoe" is not the account name.
        _fixture.MapStore.BindOidcLogin("keycloak", "sub-j", "John Doe", john.Id.ToString(), string.Empty, false, false);
        Assert.Equal(john.Id, await service.SyncUserAsync("jdoe", null, "sub-j", null, false, "keycloak", []));
        Assert.True(_fixture.MapStore.RemoveLink("keycloak", john.Id.ToString(), null));
        return (john, userManager, service);
    }

    [Theory]
    [InlineData("jdoe")]
    [InlineData("John Doe")]
    public async Task RemovedLink_DeniesThatIdentity(string idpName)
    {
        var (_, userManager, service) = await SetUpRemovedLink();

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => service.SyncUserAsync(idpName, null, "sub-j", null, false, "keycloak", []));

        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task RemovedLink_StaysRevoked_WhenTheAccountIsLinkedToSomeoneElse()
    {
        var (john, userManager, service) = await SetUpRemovedLink();
        _fixture.MapStore.Upsert(PendingLink(john));
        Assert.Equal(john.Id, await service.SyncUserAsync("John Doe", null, "sub-other", null, false, "keycloak", []));

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => service.SyncUserAsync("jdoe", null, "sub-j", null, false, "keycloak", []));

        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task RemovedLink_IsRestored_ByALinkThatTheSameIdentityClaims()
    {
        var (john, _, service) = await SetUpRemovedLink();
        _fixture.MapStore.Upsert(PendingLink(john));

        Assert.Equal(john.Id, await service.SyncUserAsync("John Doe", null, "sub-j", null, false, "keycloak", []));
        Assert.Equal(john.Id, await service.SyncUserAsync("jdoe", null, "sub-j", null, false, "keycloak", []));
    }

    [Fact]
    public async Task RemovedPendingLink_StillBlocksClaimingTheAccountByUsername()
    {
        var bob = MakeOidcUser("bob");
        var userManager = SetUpExisting(bob, true, PendingLink(bob));
        _fixture.MapStore.RemoveLink("keycloak", bob.Id.ToString(), null);

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("bob", null, "sub-1", null, false, "keycloak", []));
        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("bob", null, "sub-1", null, false, "other", []));
    }

    [Fact]
    public async Task RemovedLink_IsNotABinding()
    {
        var (john, _, _) = await SetUpRemovedLink();
        var store = _fixture.MapStore;

        Assert.Null(store.FindBySubject("keycloak", "sub-j"));
        Assert.False(store.IsAdminLinked("keycloak", john.Id, "John Doe", "sub-j"));
        // Logout still finds it, so the identity provider can end its existing sessions.
        Assert.NotNull(store.ResolveForLogout("keycloak", "sub-j", null, "jdoe"));
        Assert.Null(store.LinkReplacedBy("keycloak", john.Id, "John Doe"));
        Assert.False(store.SetLogoutSid("keycloak", "sub-j", "sid"));
        Assert.False(store.RemoveLink("keycloak", john.Id.ToString(), null));
    }

    [Fact]
    public async Task RemovedLink_IsReportedAsRemoved_NotAsAnotherIdentity()
    {
        var carol = MakeOidcUser("carol");
        var userManager = SetUpExisting(carol, false, PendingLink(carol));
        _fixture.MapStore.RemoveLink("keycloak", carol.Id.ToString(), null);

        var ex = await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("carol", null, "sub-c", null, false, "keycloak", []));

        Assert.Contains("removed", ex.Message);
        Assert.DoesNotContain("different OIDC identity", ex.Message);
    }

    // ── local user migration ───────────────────────────────────────────────────

    [Fact]
    public async Task LocalUser_MigrateDisabled_Throws()
    {
        var user = MakeLocalUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration { MigrateLocalUsers = false });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(userManager).SyncUserAsync("alice", null, null, null, false, "keycloak", []));
    }

    [Fact]
    public async Task LocalUser_MigrateEnabled_UpdatesAuthProvider()
    {
        var user = MakeLocalUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration { MigrateLocalUsers = true });

        await MakeService(userManager).SyncUserAsync("alice", null, null, null, false, "keycloak", []);

        Assert.Equal(OidcProviderId, user.AuthenticationProviderId);
    }

    // ── disabled user ──────────────────────────────────────────────────────────

    [Fact]
    public async Task DisabledUser_AlwaysThrows()
    {
        var user = MakeOidcUser("alice", disabled: true);
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => MakeService(userManager).SyncUserAsync("alice", null, null, null, false, "keycloak", []));
    }

    // ── sub-keyed identity (1.1) ───────────────────────────────────────────────

    [Fact]
    public async Task SubKeyedLookup_ResolvesByUserId_EvenWhenUsernameDiffers()
    {
        // The map row points at a user whose Jellyfin name is no longer the claim name.
        var user = MakeOidcUser("renamed-alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(user.Id).Returns(user);
        userManager.GetUserByName("alice").Returns((User?)null);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            UserProviderMap = [new UserProviderEntry
            {
                Username = "renamed-alice", ProviderId = "keycloak", Subject = "sub-123", UserId = user.Id.ToString()
            }]
        });

        // Claim username is "alice" but subject matches the row.
        var userId = await MakeService(userManager).SyncUserAsync("alice", null, "sub-123", null, false, "keycloak", []);

        // Resolved the existing account, did not create a new one.
        Assert.Equal(user.Id, userId);
        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task LegacyUsernameOnlyRow_BackfillsSubjectAndUserId()
    {
        // A pre-sub-keying row (Subject/UserId empty).
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        var config = new PluginConfiguration
        {
            AutoCreateUsers = true,
            UserProviderMap = [new UserProviderEntry { Username = "alice", ProviderId = "keycloak" }]
        };
        _fixture.SetConfiguration(config);

        await MakeService(userManager).SyncUserAsync("alice", null, "sub-xyz", null, false, "keycloak", []);

        // The row self-healed.
        var row = Assert.Single(config.UserProviderMap);
        Assert.Equal("sub-xyz", row.Subject);
        Assert.Equal(user.Id.ToString(), row.UserId);
    }

    [Fact]
    public async Task DisplayNameSync_Off_DoesNotRename()
    {
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", SyncDisplayName = false }],
            UserProviderMap = [new UserProviderEntry { Username = "alice", ProviderId = "keycloak", Subject = "s", UserId = user.Id.ToString() }]
        });

        await MakeService(userManager).SyncUserAsync("alice", "Alice Anderson", "s", null, false, "keycloak", []);

        await userManager.DidNotReceive().RenameUser(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task DisplayNameSync_On_RenamesToSanitizedClaim()
    {
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        userManager.RenameUser(user.Id, "alice", Arg.Any<string>()).Returns(Task.CompletedTask);
        var config = new PluginConfiguration
        {
            AutoCreateUsers = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", SyncDisplayName = true }],
            UserProviderMap = [new UserProviderEntry { Username = "alice", ProviderId = "keycloak", Subject = "s", UserId = user.Id.ToString() }]
        };
        _fixture.SetConfiguration(config);

        // "Alice (Ops)!" has characters Jellyfin rejects → folded to spaces + collapsed.
        await MakeService(userManager).SyncUserAsync("alice", "Alice (Ops)!", "s", null, false, "keycloak", []);

        await userManager.Received().RenameUser(user.Id, "alice", "Alice Ops");
        Assert.Equal("Alice Ops", Assert.Single(config.UserProviderMap).Username);
    }

    [Fact]
    public async Task LinkExistingUsersByEmail_MatchesVerifiedEmailRow()
    {
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(user.Id).Returns(user);
        userManager.GetUserByName("alice2").Returns((User?)null);
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", TrustedForEmailLinking = true }],
            UserProviderMap = [new UserProviderEntry
            {
                Username = "alice", ProviderId = "keycloak", Subject = "old-sub", UserId = user.Id.ToString(),
                Email = "alice@example.com", EmailVerified = true
            }]
        });

        var userId = await MakeService(userManager)
            .SyncUserAsync("alice2", null, "new-sub", "ALICE@example.com", emailVerified: true, "keycloak", []);

        Assert.Equal(user.Id, userId);
        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task LinkExistingUsersByEmail_StoredEmailNotVerified_DoesNotMatch()
    {
        // The stored row's email was never verified, even though the incoming one matches exactly.
        var user = MakeOidcUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserById(user.Id).Returns(user);
        userManager.GetUserByName("alice2").Returns((User?)null);
        userManager.CreateUserAsync("alice2").Returns(Task.FromResult(MakeOidcUser("alice2")));
        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", TrustedForEmailLinking = true }],
            UserProviderMap = [new UserProviderEntry
            {
                Username = "alice", ProviderId = "keycloak", Subject = "old-sub", UserId = user.Id.ToString(),
                Email = "alice@example.com", EmailVerified = false
            }]
        });

        var userId = await MakeService(userManager)
            .SyncUserAsync("alice2", null, "new-sub", "alice@example.com", emailVerified: true, "keycloak", []);

        // A brand-new account was created instead of linking to alice's.
        Assert.NotEqual(user.Id, userId);
        await userManager.Received(1).CreateUserAsync("alice2");
    }

    [Fact]
    public async Task NewUser_VerifiedEmail_IsStoredAsVerified()
    {
        var userManager = TestUsers.ManagerThatCreates(MakeOidcUser("alice"));
        var config = new PluginConfiguration { AutoCreateUsers = true };
        _fixture.SetConfiguration(config);

        await MakeService(userManager)
            .SyncUserAsync("alice", null, "sub-1", "alice@example.com", emailVerified: true, "keycloak", []);

        var row = Assert.Single(config.UserProviderMap);
        Assert.Equal("alice@example.com", row.Email);
        Assert.True(row.EmailVerified);
    }

    [Fact]
    public async Task NewUser_UnverifiedEmail_IsNotStored()
    {
        var userManager = TestUsers.ManagerThatCreates(MakeOidcUser("alice"));
        var config = new PluginConfiguration { AutoCreateUsers = true };
        _fixture.SetConfiguration(config);

        await MakeService(userManager)
            .SyncUserAsync("alice", null, "sub-1", "alice@example.com", emailVerified: false, "keycloak", []);

        var row = Assert.Single(config.UserProviderMap);
        Assert.Equal(string.Empty, row.Email);
        Assert.False(row.EmailVerified);
    }

    [Fact]
    public void Upsert_ConcurrentCalls_DoNotCorruptOrLoseEntries()
    {
        // Regression: the map is a plain List<T> mutated via RemoveAll/Add; concurrent logins used
        // to be able to race on it (corrupted enumeration or a lost write). UserProviderMapStore
        // now serializes the whole read-modify-write internally.
        _fixture.SetConfiguration(new PluginConfiguration());
        var store = _fixture.MapStore;

        const int concurrentLogins = 200;
        Parallel.For(0, concurrentLogins, i =>
        {
            store.Upsert(new UserProviderEntry
            {
                Subject = $"sub-{i}", Username = $"user-{i}", UserId = Guid.NewGuid().ToString(), ProviderId = "keycloak"
            });
        });

        var entries = store.Snapshot();
        Assert.Equal(concurrentLogins, entries.Count);
        Assert.Equal(concurrentLogins, entries.Select(e => e.Username).Distinct().Count());
    }

    private static UserProviderEntry OldRow(User user) =>
        new() { Username = user.Username, ProviderId = "keycloak", UserId = user.Id.ToString() };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalAccount_WithAnOldRowAndAnAdminLink_SignsInInEitherOrder(bool oldRowFirst)
    {
        var local = MakeLocalUser("alice");
        var rows = new[] { OldRow(local), PendingLink(local) };
        if (!oldRowFirst)
        {
            Array.Reverse(rows);
        }

        var userManager = SetUpExisting(local, false, rows);

        var id = await MakeService(userManager).SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []);

        Assert.Equal(local.Id, id);
    }

    [Theory]
    [InlineData("sub-1", true)]
    [InlineData("sub-2", false)]
    public async Task LocalAccount_WithAnOldRowAndAClaimedAdminLink_AdmitsOnlyItsSubject(string subject, bool admitted)
    {
        var local = MakeLocalUser("alice");
        var claimed = PendingLink(local);
        claimed.Subject = "sub-1";
        var userManager = SetUpExisting(local, false, OldRow(local), claimed);

        var error = await Record.ExceptionAsync(
            () => MakeService(userManager).SyncUserAsync("alice", null, subject, null, false, "keycloak", []));

        Assert.Equal(admitted, error == null);
    }

    // ── retries, blank links, disabled links ─────────────────────────────────

    private IUserManager ConfigureLinkingAndManagerFor(params User[] users)
    {
        var userManager = TestUsers.ManagerFor(users);

        _fixture.SetConfiguration(new PluginConfiguration
        {
            AutoCreateUsers = true,
            LinkExistingUsersByEmail = true,
            Providers = [new OidcProviderConfig { ProviderId = "keycloak", TrustedForEmailLinking = true }]
        });
        return userManager;
    }

    private static UserProviderEntry Bound(User user, string subject, string email = "")
        => UserProviderMapStore.CreateEntry(
            user.Username, "keycloak", subject, user.Id.ToString(), email, email.Length > 0);

    private string Rows() => System.Text.Json.JsonSerializer.Serialize(_fixture.MapStore.Snapshot());

    [Fact]
    public void PendingLinkOwners_SkipsTheAccountLookupForALinkNamingAnotherUsername()
    {
        var john = MakeOidcUser("John");
        var userManager = ConfigureLinkingAndManagerFor(john);
        _fixture.MapStore.Upsert(PendingLink(john, expected: "jdoe"));

        var owners = UserSyncService.PendingLinkOwners(userManager, _fixture.MapStore, "keycloak", "someone-else");

        Assert.Empty(owners);
        userManager.DidNotReceive().GetUserById(Arg.Any<Guid>());
        Assert.Single(UserSyncService.PendingLinkOwners(userManager, _fixture.MapStore, "keycloak", "JDOE"));
    }

    [Fact]
    public async Task Confirm_WhenANewLinkNamesAnotherAccount_RefusesAndChangesNothing()
    {
        var mine = MakeOidcUser("alice");
        var other = MakeOidcUser("other");
        var userManager = ConfigureLinkingAndManagerFor(mine, other);
        _fixture.MapStore.Upsert(Bound(mine, "sub-1"));
        _fixture.MapStore.Upsert(PendingLink(other, expected: "alice"));
        var before = Rows();

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).ConfirmAsync(mine.Id, "alice", null, "sub-1", null, false, "keycloak"));

        Assert.Equal(before, Rows());
    }

    [Fact]
    public async Task Confirm_WhenNoAccountWouldBeFound_DoesNotCreateOne()
    {
        var mine = MakeOidcUser("renamed");
        var userManager = ConfigureLinkingAndManagerFor(mine);

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).ConfirmAsync(mine.Id, "alice", null, "sub-1", null, false, "keycloak"));

        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task BlankPendingLink_IsNotClaimedByAnotherNameThroughEmail()
    {
        var john = MakeOidcUser("John");
        var userManager = ConfigureLinkingAndManagerFor(john);
        // Only older data holds both rows: linking now replaces the account's rows.
        var config = _fixture.Plugin.Configuration;
        config.UserProviderMap =
        [
            PendingLink(john),
            UserProviderMapStore.CreateEntry("John", "other", "other-sub", john.Id.ToString(), "j@example.com", true)
        ];
        _fixture.SetConfiguration(config);

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("mallory", null, "sub-9", "j@example.com", true, "keycloak", []));

        Assert.Empty(_fixture.MapStore.Snapshot()[0].Subject);
    }

    [Fact]
    public async Task DisabledPendingLink_DoesNotOutrankTheBoundAccount()
    {
        var mine = MakeOidcUser("alice");
        var old = MakeOidcUser("old", disabled: true);
        var userManager = ConfigureLinkingAndManagerFor(mine, old);
        _fixture.MapStore.Upsert(Bound(mine, "sub-1"));
        _fixture.MapStore.Upsert(PendingLink(old, expected: "alice"));

        var id = await MakeService(userManager).SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []);

        Assert.Equal(mine.Id, id);
    }

    [Fact]
    public async Task DisabledPendingLink_WithNoBoundAccount_StillDenies()
    {
        var old = MakeOidcUser("old", disabled: true);
        var userManager = ConfigureLinkingAndManagerFor(old);
        _fixture.MapStore.Upsert(PendingLink(old, expected: "alice"));

        var ex = await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []));

        Assert.Contains("is disabled", ex.Message);
        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }

    // ── stale ids and concurrent first sign-ins ──────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowForADeletedAccount_DoesNotPassToANewOneWithItsName(bool admin)
    {
        var gone = MakeOidcUser("alice");
        var namesake = MakeOidcUser("alice");
        namesake.SetPermission(PermissionKind.IsAdministrator, admin);
        var userManager = ConfigureLinkingAndManagerFor(namesake);
        _fixture.MapStore.Upsert(Bound(gone, "sub-1"));
        var before = Rows();

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => MakeService(userManager).SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []));

        Assert.Equal(before, Rows());
    }

    [Fact]
    public async Task ConcurrentFirstSignIns_CreateTheAccountOnce()
    {
        var userManager = ConfigureLinkingAndManagerFor();
        var user = MakeOidcUser("alice");
        var created = new TaskCompletionSource<User>();
        userManager.CreateUserAsync("alice").Returns(created.Task);
        var service = MakeService(userManager);

        var first = service.SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []);
        var second = service.SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []);
        userManager.GetUserById(user.Id).Returns(user);
        userManager.GetUserByName("alice").Returns(user);
        created.SetResult(user);

        Assert.Equal(user.Id, await first);
        Assert.Equal(user.Id, await second);
        await userManager.Received(1).CreateUserAsync("alice");
    }

    [Fact]
    public async System.Threading.Tasks.Task SyncUser_UnreadableIdentityMap_IsRefused()
    {
        _fixture.SetConfiguration(new PluginConfiguration());
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"oidc-mapstore-{Guid.NewGuid():N}.json");
        System.IO.File.WriteAllText(path, "[,]");
        var userManager = Substitute.For<IUserManager>();
        var store = new UserProviderMapStore(path, NullLogger<UserProviderMapStore>.Instance);
        var service = new UserSyncService(userManager, null!, null!, store, NullLogger<UserSyncService>.Instance);

        try
        {
            await Assert.ThrowsAsync<SsoDeniedException>(
                () => service.SyncUserAsync("alice", null, "sub-1", null, false, "keycloak", []));
            Assert.Empty(userManager.ReceivedCalls());
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task SyncUser_ExistingAccountWithNoMatchingRole_IsNeitherBoundNorMigrated()
    {
        var user = MakeLocalUser("alice");
        var userManager = Substitute.For<IUserManager>();
        userManager.GetUserByName("alice").Returns(user);
        _fixture.SetConfiguration(new PluginConfiguration { MigrateLocalUsers = true });
        var service = MakeService(userManager);
        _fixture.Plugin.Configuration.ManageUserPolicy = true;
        var before = Rows();

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => service.SyncUserAsync("alice", null, "sub-a", null, false, "keycloak", []));

        Assert.NotEqual(OidcProviderId, user.AuthenticationProviderId);
        Assert.Equal(before, Rows());
        await userManager.DidNotReceive().UpdateUserAsync(Arg.Any<Jellyfin.Database.Implementations.Entities.User>());
    }

    [Fact]
    public async System.Threading.Tasks.Task SyncUser_NewAccountWithNoMatchingRole_IsNeverCreated()
    {
        _fixture.SetConfiguration(new PluginConfiguration { AutoCreateUsers = true });
        var userManager = Substitute.For<IUserManager>();
        var service = MakeService(userManager);
        _fixture.Plugin.Configuration.ManageUserPolicy = true;

        await Assert.ThrowsAsync<SsoDeniedException>(
            () => service.SyncUserAsync("newcomer", null, "sub-n", null, false, "keycloak", []));

        await userManager.DidNotReceive().CreateUserAsync(Arg.Any<string>());
    }
}
