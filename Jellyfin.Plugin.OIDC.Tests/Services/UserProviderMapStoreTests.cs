using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OIDC.Configuration;
using Jellyfin.Plugin.OIDC.Services;
using Jellyfin.Plugin.OIDC.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.OIDC.Tests.Services;

[Xunit.Collection("OidcPlugin")]
public class UserProviderMapStoreTests : IDisposable
{
    private readonly PluginTestFixture _fixture;
    private readonly string _path;

    public UserProviderMapStoreTests(PluginTestFixture fixture)
    {
        _fixture = fixture;
        _path = Path.Combine(Path.GetTempPath(), $"oidc-mapstore-{Guid.NewGuid():N}.json");
    }

    public void Dispose()
    {
        try { File.Delete(_path); } catch { /* best effort */ }
    }

    private UserProviderMapStore NewStore() => new(_path, NullLogger<UserProviderMapStore>.Instance);

    private static UserProviderEntry Row(string sub, string user, string id = "u") =>
        new() { ProviderId = "kc", Subject = sub, Username = user, UserId = id };

    [Fact]
    public void Upsert_RoundTripsThroughItsOwnFile()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));
        store.Upsert(Row("s-2", "bob", "u2"));
        store.SaveNow();

        var reloaded = NewStore().Snapshot();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal(new[] { "alice", "bob" }, reloaded.Select(e => e.Username).OrderBy(x => x));
    }

    [Fact]
    public void Upsert_ReplacesRowsCollidingOnUsernameOrSubjectProvider()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));
        store.Upsert(Row("s-1", "alice-renamed", "u1")); // same (subject, provider) → replaces

        var row = Assert.Single(store.Snapshot());
        Assert.Equal("alice-renamed", row.Username);
    }

    [Fact]
    public void FindBySubject_ReturnsCopy()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));

        var bySub = store.FindBySubject("kc", "s-1");
        Assert.NotNull(bySub);
        bySub!.Username = "mutated"; // must not affect the store
        Assert.Equal("alice", store.FindBySubject("kc", "s-1")!.Username);
        Assert.Null(store.FindBySubject("kc", "nope"));
    }

    [Fact]
    public void BindOidcLogin_UnchangedRow_DoesNotWrite()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));

        Assert.Equal(MapBindOutcome.Unchanged,
            store.BindOidcLogin("kc", "s-1", "alice", "u1", string.Empty, false, trustLink: false).Outcome);
    }

    [Fact]
    public void BindOidcLogin_BackfillsLegacyRow()
    {
        var store = NewStore();
        store.Upsert(new UserProviderEntry { ProviderId = "kc", Subject = "", Username = "alice", UserId = "" });

        var r = store.BindOidcLogin("kc", "s-1", "alice", "u1", string.Empty, false, trustLink: false);

        Assert.Equal(MapBindOutcome.Rebound, r.Outcome);
        Assert.False(r.WasIdentityMismatch); // legacy back-fill, not a provider migration
        var row = store.FindBySubject("kc", "s-1")!;
        Assert.Equal("u1", row.UserId);
    }

    [Fact]
    public void BindOidcLogin_ProviderMigration_WithTrustLink_Rebinds()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));

        var r = store.BindOidcLogin("authentik", "s-1", "alice", "u1", string.Empty, false, trustLink: true);

        Assert.Equal(MapBindOutcome.Rebound, r.Outcome);
        Assert.True(r.WasIdentityMismatch);
        Assert.True(r.MismatchOnProvider);
        Assert.Equal("kc", r.PreviousProviderId);
        Assert.Equal("authentik", store.FindBySubject("authentik", "s-1")!.ProviderId);
    }

    [Fact]
    public void BindOidcLogin_SubjectBoundToAnotherUser_IsConflict_EvenWithTrustLink()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));

        // No-displace: even a trusted link can't rebind a row that already points at another user.
        foreach (var trust in new[] { false, true })
        {
            var denied = store.BindOidcLogin("kc", "s-1", "alice", "u2", string.Empty, false, trustLink: trust);
            Assert.Equal(MapBindOutcome.Conflict, denied.Outcome);
            Assert.Equal("s-1", store.FindBySubject("kc", "s-1")!.Subject); // row untouched
            Assert.Equal("u1", store.FindBySubject("kc", "s-1")!.UserId);
        }
    }

    [Fact]
    public void BindOidcLogin_DifferentSubjectSameUser_WithTrustLink_Rebinds()
    {
        // The verified-email link resolved to the SAME Jellyfin user the row already owns
        // (e.g. an IdP-side identity rebuild changed the subject) - allowed to re-bind.
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));

        var r = store.BindOidcLogin("kc", "s-2", "alice", "u1", string.Empty, false, trustLink: true);

        Assert.Equal(MapBindOutcome.Rebound, r.Outcome);
        Assert.Equal("s-2", store.FindBySubject("kc", "s-2")!.Subject);
    }

    [Fact]
    public void BindOidcLogin_NoRow_Creates()
    {
        var store = NewStore();

        var r = store.BindOidcLogin("kc", "s-9", "carol", "u9", string.Empty, false, trustLink: false);
        Assert.Equal(MapBindOutcome.Created, r.Outcome);
        Assert.Equal("u9", store.FindBySubject("kc", "s-9")!.UserId);
    }

    [Fact]
    public void SetLogoutSid_And_ResolveForLogout()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));

        Assert.True(store.SetLogoutSid("kc", "s-1", "sess-42"));
        Assert.False(store.SetLogoutSid("kc", "s-1", "sess-42")); // unchanged

        Assert.Equal("u1", store.ResolveForLogout("kc", sub: "", sid: "sess-42", username: null)!.UserId);
        Assert.Equal("u1", store.ResolveForLogout("kc", sub: "s-1", sid: null, username: null)!.UserId);
        Assert.Null(store.ResolveForLogout("kc", sub: "", sid: "", username: null));
    }

    [Fact]
    public async Task SaveDebounced_CoalescesAndFlushesOnStop()
    {
        var store = NewStore();
        for (var i = 0; i < 25; i++)
        {
            store.Upsert(Row($"s-{i}", $"u{i}", $"id{i}")); // each calls SaveDebounced internally
        }

        Assert.False(File.Exists(_path)); // nothing written on the calling path

        await store.StopAsync(CancellationToken.None); // shutdown flush
        Assert.True(File.Exists(_path));
        Assert.Equal(25, NewStore().Count);
    }

    [Fact]
    public void PruneUser_RemovesMatchingRowsAndPersists()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));
        store.Upsert(Row("s-2", "bob", "u2"));
        store.Upsert(new UserProviderEntry { ProviderId = "kc", Subject = "leg", Username = "legacy", UserId = "" });

        Assert.Equal(1, store.PruneUser(Guid.Empty, "legacy")); // legacy row matched by username
        Assert.Equal(0, store.PruneUser(Guid.NewGuid(), "nobody"));

        Assert.Equal(2, NewStore().Count);
    }

    [Fact]
    public void Load_CorruptFile_StartsEmpty()
    {
        File.WriteAllText(_path, "{ not json");

        Assert.Empty(NewStore().Snapshot());
    }

    [Fact]
    public void Construction_RemovesStaleTempFile()
    {
        File.WriteAllText(_path + ".tmp", "leftover from a crash mid-write");

        _ = NewStore();

        Assert.False(File.Exists(_path + ".tmp"));
    }

    [Fact]
    public async Task StartAsync_MigratesRowsOutOfPluginConfig()
    {
        _fixture.SetConfiguration(new PluginConfiguration
        {
            UserProviderMap = [Row("s-1", "alice", "u1"), Row("s-2", "bob", "u2")]
        });

        var store = NewStore(); // file absent
        await store.StartAsync(CancellationToken.None);

        Assert.Equal(2, store.Count);
        Assert.True(File.Exists(_path));
        Assert.Empty(_fixture.Plugin.Configuration.UserProviderMap); // old copy cleared
    }

    [Fact]
    public async Task StartAsync_FailedMigrationWrite_KeepsTheRowsForTheNextWrite()
    {
        _fixture.SetConfiguration(new PluginConfiguration { UserProviderMap = [Row("s-1", "alice", "u1")] });
        Directory.CreateDirectory(_path + ".tmp"); // blocks the write
        var store = NewStore();
        await store.StartAsync(CancellationToken.None);

        Assert.False(File.Exists(_path));
        Assert.Single(_fixture.Plugin.Configuration.UserProviderMap);
        Assert.NotNull(store.FindBySubject("kc", "s-1"));

        Directory.Delete(_path + ".tmp");
        await store.StopAsync(CancellationToken.None);

        Assert.Equal("alice", Assert.Single(NewStore().Snapshot()).Username);
    }

    // Stored names go stale when an account is renamed in the Jellyfin dashboard.

    [Fact]
    public void Rename_LeavesAnotherAccountsStaleNameAlone()
    {
        var store = NewStore();
        store.Upsert(Row("s-a", "bob", Guid.NewGuid().ToString()));

        Assert.False(store.Rename(Guid.NewGuid().ToString(), "bob", "bobby"));

        Assert.Equal("bob", store.FindBySubject("kc", "s-a")!.Username);
    }

    [Fact]
    public void BindOidcLogin_AnotherAccountsStaleName_DoesNotBlockTheNewOwnerOfIt()
    {
        var store = NewStore();
        store.Upsert(Row("s-a", "bob", "u1"));

        var r = store.BindOidcLogin("kc", "s-b", "bob", "u2", string.Empty, false, trustLink: false);

        Assert.Equal(MapBindOutcome.Created, r.Outcome);
        Assert.Equal("u1", store.FindBySubject("kc", "s-a")!.UserId);
    }

    [Fact]
    public void BindOidcLogin_RenamedAccount_StillRefusesASecondIdentity()
    {
        var store = NewStore();
        store.Upsert(Row("s-a", "bob", "u1"));

        var r = store.BindOidcLogin("kc", "s-x", "robert", "u1", string.Empty, false, trustLink: false);

        Assert.Equal(MapBindOutcome.Conflict, r.Outcome);
    }

    [Fact]
    public void PruneUser_KeepsRevocations_WithoutReservingTheName()
    {
        var store = new UserProviderMapStore([], NullLogger<UserProviderMapStore>.Instance);
        var user = Guid.NewGuid();
        store.Upsert(UserProviderMapStore.CreateEntry("alice", "keycloak", "sub-1", user.ToString(), string.Empty, false));
        store.Upsert(new UserProviderEntry { Username = "bob", ProviderId = "keycloak", Subject = "sub-2", Revoked = true });
        store.RemoveLink("keycloak", null, "nobody");
        store.ReplaceWithLink(new UserProviderEntry { Username = "alice", ProviderId = "keycloak", UserId = user.ToString(), AdminLinked = true });

        store.PruneUser(user, "alice");
        store.PruneUser(Guid.NewGuid(), "bob");

        Assert.True(store.IsRevoked("keycloak", "sub-1"));
        Assert.True(store.IsRevoked("keycloak", "sub-2"));
        Assert.All(store.Snapshot(), e => Assert.True(e.Revoked));
        var bind = store.BindOidcLogin("keycloak", "new-sub", "bob", Guid.NewGuid().ToString(), string.Empty, false, trustLink: false);
        Assert.Equal(MapBindOutcome.Created, bind.Outcome);
    }

    [Fact]
    public void BindOidcLogin_RecordsTheIdpUsername_AndKeepsItWhenRevoked()
    {
        var store = new UserProviderMapStore([], NullLogger<UserProviderMapStore>.Instance);
        var user = Guid.NewGuid();
        store.Upsert(UserProviderMapStore.CreateEntry("John Doe", "keycloak", "sub-1", user.ToString(), string.Empty, false));

        var bind = store.BindOidcLogin(
            "keycloak", "sub-1", "John Doe", user.ToString(), string.Empty, false, trustLink: false, idpUsername: "jdoe");

        Assert.Equal(MapBindOutcome.Rebound, bind.Outcome);
        Assert.Equal("jdoe", store.LastIdpUsername(user, "keycloak"));
    }

    [Fact]
    public void RemovedLink_StillResolvesForLogout_ByItsSidAndSubject()
    {
        var store = new UserProviderMapStore([], NullLogger<UserProviderMapStore>.Instance);
        var user = Guid.NewGuid();
        store.Upsert(new UserProviderEntry
        {
            Username = "tv", ProviderId = "kc", Subject = "s-1", UserId = user.ToString(), AdminLinked = true
        });
        store.SetLogoutSid("kc", "s-1", "sess-9");
        store.RemoveLink("kc", user.ToString(), null);

        Assert.Equal(user.ToString(), store.ResolveForLogout("kc", sub: "", sid: "sess-9", username: null)!.UserId);
        Assert.Equal(user.ToString(), store.ResolveForLogout("kc", sub: "s-1", sid: null, username: null)!.UserId);
        Assert.Null(store.FindBySubject("kc", "s-1"));

        store.PruneUser(user, "tv");
        Assert.Empty(Assert.Single(store.Snapshot()).LogoutSid);
    }

    [Fact]
    public void LastIdpUsername_IsOnlyWhatThatProviderSent()
    {
        var store = new UserProviderMapStore([], NullLogger<UserProviderMapStore>.Instance);
        var user = Guid.NewGuid();
        store.Upsert(new UserProviderEntry
        {
            Username = "alice", ProviderId = "old", Subject = "s", UserId = user.ToString(), IdpUsername = "alice@corp.com"
        });

        Assert.Null(store.LastIdpUsername(user, "new"));
        Assert.Equal("alice@corp.com", store.LastIdpUsername(user, "old"));
    }

    // The blank-name rule is for administrator links; an old row has no name to wait for.
    [Fact]
    public void LegacyRow_IsStillPickedForItsProvider_WhenTheIdpNameDiffers()
    {
        var id = Guid.NewGuid().ToString();
        var store = new UserProviderMapStore(
            [
                UserProviderMapStore.CreateEntry("john", "other", "other-sub", id, string.Empty, false),
                new() { Username = "john", ProviderId = "keycloak", UserId = id }
            ],
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UserProviderMapStore>.Instance);

        var bind = store.BindOidcLogin(
            "keycloak", "sub-1", "john", id, string.Empty, false, trustLink: false, idpUsername: "jdoe");

        Assert.Equal(MapBindOutcome.Rebound, bind.Outcome);
    }

    [Theory]
    [InlineData("[{ \"Username\": \"alice\", \"ProviderId\": \"kc\", \"Subject\": \"s-1\", \"Revoked\": true },]")]
    [InlineData("[null]")]
    [InlineData("null")]
    [InlineData("")]
    public async System.Threading.Tasks.Task UnreadableFile_IsNeverOverwritten(string content)
    {
        File.WriteAllText(_path, content);
        _fixture.SetConfiguration(new PluginConfiguration { UserProviderMap = [Row("s-9", "legacy")] });

        var store = NewStore();
        await store.StartAsync(default);
        store.Upsert(Row("s-2", "bob"));
        store.SaveNow();
        await store.StopAsync(default);

        Assert.True(store.IsUnreadable);
        Assert.Equal(content, File.ReadAllText(_path));
    }

    [Fact]
    public void MissingFile_IsNotUnreadable() => Assert.False(NewStore().IsUnreadable);

    [Fact]
    public void ResolveForLogout_UsernameFallback_SkipsPendingAndRemovedLinks()
    {
        var store = new UserProviderMapStore(
            [
                new() { ProviderId = "kc", Username = "bob", UserId = "u1", AdminLinked = true },
                new() { ProviderId = "kc", Username = "carol", UserId = "u2", Revoked = true }
            ],
            NullLogger<UserProviderMapStore>.Instance);

        Assert.Null(store.ResolveForLogout("kc", "unknown", null, "bob"));
        Assert.Null(store.ResolveForLogout("kc", "unknown", null, "carol"));
    }

    [Fact]
    public void Load_AllZeroUserId_IsTreatedAsNone()
    {
        File.WriteAllText(_path, "[{ \"Username\": \"admin\", \"UserId\": \"00000000-0000-0000-0000-000000000000\" }]");

        Assert.Empty(Assert.Single(NewStore().Snapshot()).UserId);
    }

    [Fact]
    public void SaveNow_PersistsARemovalAtOnce_AndCountSkipsIt()
    {
        var store = NewStore();
        store.Upsert(new UserProviderEntry { Username = "alice", ProviderId = "kc", UserId = "u1", AdminLinked = true });
        store.RemoveLink("kc", "u1", null);

        Assert.True(store.SaveNow());

        Assert.True(Assert.Single(NewStore().Snapshot()).Revoked);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void OverlappingWrites_LeaveTheNewerMapOnDisk()
    {
        var store = NewStore();
        store.Upsert(Row("s-1", "alice", "u1"));
        using var paused = new System.Threading.ManualResetEventSlim();
        using var resume = new System.Threading.ManualResetEventSlim();
        var writes = 0;
        store.SnapshotTaken = () =>
        {
            if (System.Threading.Interlocked.Increment(ref writes) == 1)
            {
                paused.Set();
                resume.Wait(TimeSpan.FromSeconds(5));
            }
        };

        var older = new System.Threading.Thread(() => store.SaveNow());
        older.Start();
        Assert.True(paused.Wait(TimeSpan.FromSeconds(5)));

        store.Upsert(Row("s-2", "bob", "u2"));
        var newer = new System.Threading.Thread(() => store.SaveNow());
        newer.Start();
        // Long enough to finish if nothing made it wait for the older write.
        newer.Join(TimeSpan.FromMilliseconds(500));
        resume.Set();
        older.Join();
        newer.Join();

        Assert.Equal(2, NewStore().Count);
    }
}
