using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OIDC.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OIDC.Services;

/// <summary>
/// The OIDC identity → Jellyfin account map, persisted to its own small JSON file next to the
/// plugin config rather than inside it, so a login that writes a row serializes just this file
/// and does so off the request path (debounced). Owns its own lock: every read returns a copy
/// and every write is one atomic lock-mutate-persist, so callers can't forget to synchronize.
/// On first run it migrates any rows still in <see cref="PluginConfiguration.UserProviderMap"/>.
/// </summary>
public sealed class UserProviderMapStore : IHostedService
{
    private const string FileName = "Jellyfin.Plugin.OIDC.UserProviderMap.json";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly TimeSpan FlushDelay = TimeSpan.FromSeconds(5);

    private readonly string? _path;
    private readonly ILogger<UserProviderMapStore> _logger;
    // Guards _entries plus the debounce bookkeeping below (_flushPending/_flushScheduled); both are
    // in-memory-only, so one lock is enough - neither is ever held across the disk write itself.
    private readonly object _gate = new();

    // Deliberately unbounded/unindexed (unlike StateManager/RateLimitAttribute): every row here is
    // added only after a *successful* OIDC login (auth-gated), not reachable by a pre-auth flood, and
    // realistic self-hosted user counts keep a linear scan cheap. Revisit only if this store's growth
    // pattern changes (e.g. per-login writes from an unauthenticated path).
    private readonly List<UserProviderEntry> _entries;

    // Live links only; revoked rows stay in _entries as tombstones. Call inside _gate.
    private IEnumerable<UserProviderEntry> Live => _entries.Where(e => !e.Revoked);
    private readonly bool _fileExisted;
    private bool _flushPending;
    private bool _flushScheduled;

    // Serializes the actual disk write below - PruneUser (synchronous), the debounced background
    // flush, and MigrateFromConfig (startup) can all call WriteFile independently of each other and
    // of _gate. Without this, two overlapping writers race on the same fixed ".tmp" path, and an older
    // snapshot could land after a newer one. Taken before _gate, so never write while holding _gate.
    private readonly object _fileWriteLock = new();

    /// Test-only: runs between taking a write's snapshot and writing it.
    internal Action? SnapshotTaken { get; set; }

    public UserProviderMapStore(IApplicationPaths applicationPaths, ILogger<UserProviderMapStore> logger)
        : this(Path.Combine(applicationPaths.PluginConfigurationsPath, FileName), logger)
    {
    }

    internal UserProviderMapStore(string filePath, ILogger<UserProviderMapStore> logger)
    {
        _path = filePath;
        _logger = logger;
        CleanupTempFile();
        (_entries, _fileExisted) = Load();
    }

    /// Test-only: wraps an existing list with no disk persistence and no migration.
    internal UserProviderMapStore(List<UserProviderEntry> entries, ILogger<UserProviderMapStore> logger)
    {
        _path = null;
        _logger = logger;
        _entries = entries;
        _fileExisted = true;
    }

    /// True when the file exists but couldn't be loaded. It is then never written, and SSO is refused,
    /// because the links and removed identities it holds are unknown.
    public bool IsUnreadable { get; private set; }

    /// <summary>Live row count (for status/observability).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return Live.Count();
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        MigrateFromConfig();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        FlushPending();
        return Task.CompletedTask;
    }

    /// The row for this exact (provider, subject) identity, or null.
    public UserProviderEntry? FindBySubject(string providerId, string subject)
        => Find(e => !e.Revoked && IsIdentity(e, providerId, subject));

    /// True when an administrator removed this identity's link.
    public bool IsRevoked(string providerId, string subject)
        => Find(e => e.Revoked && IsIdentity(e, providerId, subject)) != null;

    /// Any row previously stored with this verified email (across providers), or null.
    public UserProviderEntry? FindByVerifiedEmail(string email)
        => Find(e => !e.Revoked && e.EmailVerified && string.Equals(e.Email, email, StringComparison.OrdinalIgnoreCase));

    /// The row for a back-channel logout that matched no live session: by the persisted sid first
    /// (a sid-scoped logout must not widen to every row for the subject), then subject, then a
    /// legacy row's username. By sid or subject, revoked rows count (live ones first): removing a
    /// link must not stop the identity provider ending the sessions it already has.
    public UserProviderEntry? ResolveForLogout(string providerId, string sub, string? sid, string? username)
    {
        lock (_gate)
        {
            var rows = _entries.OrderBy(x => x.Revoked).ToList();
            UserProviderEntry? e = null;
            if (!string.IsNullOrEmpty(sid))
            {
                e = rows.FirstOrDefault(x => IsAt(x, providerId)
                    && !string.IsNullOrEmpty(x.LogoutSid)
                    && string.Equals(x.LogoutSid, sid, StringComparison.Ordinal));
            }

            if (e == null && !string.IsNullOrEmpty(sub))
            {
                e = rows.FirstOrDefault(x => IsIdentity(x, providerId, sub));
            }

            if (e == null && !string.IsNullOrEmpty(username))
            {
                e = rows.FirstOrDefault(x =>
                    IsAt(x, providerId)
                    // A pending or emptied link has no subject either, but isn't this identity's.
                    && !x.AdminLinked && !x.Revoked
                    && string.IsNullOrEmpty(x.Subject)
                    && string.Equals(x.Username, username, StringComparison.OrdinalIgnoreCase));
            }

            return e == null ? null : Copy(e);
        }
    }

    /// A point-in-time copy of every row.
    public IReadOnlyList<UserProviderEntry> Snapshot()
    {
        lock (_gate)
        {
            return _entries.Select(Copy).ToList();
        }
    }

    /// Runs a read-decide-write sequence with no other change to the map in between. The lock is
    /// reentrant, so the calls made inside are the ordinary ones.
    public T Atomically<T>(Func<T> action)
    {
        lock (_gate)
        {
            return action();
        }
    }

    /// True when the row this sign-in would bind for the account is an administrator's link:
    /// still unclaimed, or claimed by this identity.
    public bool IsAdminLinked(string providerId, Guid userId, string username, string subject, string? idpUsername = null)
    {
        lock (_gate)
        {
            var id = userId.ToString();
            var e = SelectRow(providerId, subject, username, id, idpUsername ?? username);
            // The selected row can be the account's link for another provider, which vouches for nothing here.
            return e is { AdminLinked: true }
                   && (IsUnclaimedLink(e, providerId, id, username, idpUsername ?? username)
                       || (IsIdentity(e, providerId, subject) && IsSameUser(e.UserId, id)));
        }
    }

    /// The one rule for which row a sign-in to an account uses. Call under <see cref="_gate"/>.
    private UserProviderEntry? SelectRow(
        string providerId, string subject, string username, string userId, string idpUsername)
    {
        var adminLink = subject.Length > 0
            ? _entries.FirstOrDefault(x => x.AdminLinked && IsUnclaimedLink(x, providerId, userId, username, idpUsername))
            : null;

        // Subjects are only unique within a provider.
        return adminLink
               ?? Live.FirstOrDefault(x => subject.Length > 0 && string.Equals(x.Subject, subject, StringComparison.Ordinal)
                   && (string.IsNullOrEmpty(x.ProviderId) || IsAt(x, providerId)))
               ?? _entries.FirstOrDefault(x => IsUnclaimedLink(x, providerId, userId, username, idpUsername))
               ?? Live.FirstOrDefault(x => IsSameUser(x.UserId, userId))
               ?? Live.FirstOrDefault(x => IsUnownedNamed(x, username));
    }

    /// Administrator links at this provider still waiting to be claimed, explicit IdP usernames first.
    public IReadOnlyList<UserProviderEntry> PendingAdminLinks(string providerId)
    {
        lock (_gate)
        {
            return Live
                .Where(e => e.AdminLinked && string.IsNullOrEmpty(e.Subject)
                            && IsAt(e, providerId))
                .OrderBy(e => string.IsNullOrEmpty(e.ExpectedUsername))
                .Select(Copy)
                .ToList();
        }
    }

    /// Links an administrator may see and remove.
    internal static bool IsRemovableLink(UserProviderEntry e)
        => !e.Revoked && (string.IsNullOrEmpty(e.Subject) || e.AdminLinked);

    private static bool IsAt(UserProviderEntry e, string providerId)
        => string.Equals(e.ProviderId, providerId, StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentity(UserProviderEntry e, string providerId, string subject)
        => IsAt(e, providerId)
           && string.Equals(e.Subject, subject, StringComparison.Ordinal);

    private static bool IsUnclaimedLink(
        UserProviderEntry e, string providerId, string userId, string username, string idpUsername)
        => !e.Revoked
           && IsExpected(e, username, idpUsername)
           && string.IsNullOrEmpty(e.Subject)
           && IsAt(e, providerId)
           && (string.IsNullOrEmpty(e.UserId)
               ? IsUnownedNamed(e, username)
               : IsSameUser(e.UserId, userId));

    // On an administrator's link, blank means the account's current name. Old rows wait for no name.
    internal static bool IsExpected(UserProviderEntry e, string username, string idpUsername)
    {
        var expected = !string.IsNullOrEmpty(e.ExpectedUsername) ? e.ExpectedUsername
            : e.AdminLinked ? username : idpUsername;
        return string.Equals(expected, idpUsername, StringComparison.OrdinalIgnoreCase);
    }

    /// Stored names go stale on a dashboard rename, so they only identify rows with no user id.
    private static bool IsUnownedNamed(UserProviderEntry e, string username)
        => string.IsNullOrEmpty(e.UserId) && string.Equals(e.Username, username, StringComparison.OrdinalIgnoreCase);

    private static bool IsAccountRow(UserProviderEntry e, string userId, string username)
        => (!string.IsNullOrEmpty(userId) && IsSameUser(e.UserId, userId)) || IsUnownedNamed(e, username);

    /// Also matches as GUIDs: Jellyfin's API writes ids without dashes, this store writes them with.
    private static bool IsSameUser(string storedUserId, string userId)
        => string.Equals(storedUserId, userId, StringComparison.OrdinalIgnoreCase)
           || (Guid.TryParse(storedUserId, out var stored) && Guid.TryParse(userId, out var other) && stored == other);

    /// The account's link that linking it to this provider would discard: one holding an identity,
    /// or one still waiting at another provider.
    public UserProviderEntry? LinkReplacedBy(string providerId, Guid userId, string username)
        => Find(e => !e.Revoked && (!string.IsNullOrEmpty(e.Subject) || !IsAt(e, providerId))
                     && IsAccountRow(e, userId.ToString(), username));

    /// Other accounts' identities at this provider last seen under this IdP username. A link waiting
    /// for that name would move them.
    public IReadOnlyList<UserProviderEntry> IdentitiesNamed(string providerId, string idpUsername, Guid userId, string username)
    {
        lock (_gate)
        {
            return Live
                .Where(e => !string.IsNullOrEmpty(e.Subject) && IsAt(e, providerId)
                            && !IsAccountRow(e, userId.ToString(), username)
                            && string.Equals(
                                string.IsNullOrEmpty(e.IdpUsername) ? e.Username : e.IdpUsername,
                                idpUsername,
                                StringComparison.OrdinalIgnoreCase))
                .Select(Copy)
                .ToList();
        }
    }

    /// Revokes an unclaimed or admin-made link. The row stays, so neither its identity nor a username
    /// match gets the account. <paramref name="username"/> is for rows with no user id.
    public bool RemoveLink(string providerId, string? userId, string? username)
    {
        lock (_gate)
        {
            var links = _entries.Where(e => IsRemovableLink(e)
                    && IsAt(e, providerId)
                    && (string.IsNullOrEmpty(userId)
                        ? IsUnownedNamed(e, username ?? string.Empty)
                        : IsSameUser(e.UserId, userId)))
                .ToList();
            if (links.Count == 0)
            {
                return false;
            }

            links.ForEach(Revoke);
        }

        SaveDebounced();
        return true;
    }

    /// <summary>
    /// A fresh ownership row. A verified, non-empty email is kept (it may later be a link
    /// target - see <see cref="FindByVerifiedEmail"/>); anything else is dropped so an
    /// unverified address never becomes one. The single place that rule lives.
    /// </summary>
    public static UserProviderEntry CreateEntry(
        string username, string providerId, string subject, string userId, string email, bool emailVerified,
        string idpUsername = "")
    {
        var storeEmail = emailVerified && email.Length > 0;
        return new UserProviderEntry
        {
            Username = username,
            ProviderId = providerId,
            Subject = subject,
            UserId = userId,
            Email = storeEmail ? email : string.Empty,
            EmailVerified = storeEmail,
            IdpUsername = idpUsername
        };
    }

    /// <summary>
    /// Establishes ownership for a newly created account or an administrator's link: drops any row
    /// for the same account or (subject, provider) except revoked ones, then adds a fresh row. Use this only when
    /// there is no existing row to preserve - it does not carry over <c>LogoutSid</c>.
    /// </summary>
    public void Upsert(UserProviderEntry entry)
    {
        lock (_gate)
        {
            _entries.RemoveAll(e => !e.Revoked
                && (IsAccountRow(e, entry.UserId, entry.Username)
                    || (!string.IsNullOrEmpty(entry.Subject) && IsIdentity(e, entry.ProviderId, entry.Subject))));
            _entries.Add(Copy(entry));
        }

        SaveDebounced();
    }

    /// An administrator's link: any identity the account is bound to is revoked, not forgotten.
    public void ReplaceWithLink(UserProviderEntry entry)
    {
        lock (_gate)
        {
            foreach (var old in Live.Where(e => !string.IsNullOrEmpty(e.Subject)
                         && IsAccountRow(e, entry.UserId, entry.Username)))
            {
                Revoke(old);
            }

            Upsert(entry);
        }
    }

    /// The username this provider last sent for this account, or null if none is recorded.
    public string? LastIdpUsername(Guid userId, string providerId)
    {
        lock (_gate)
        {
            return _entries
                .Where(e => !string.IsNullOrEmpty(e.IdpUsername) && IsSameUser(e.UserId, userId.ToString())
                            && IsAt(e, providerId))
                .OrderBy(e => !e.Revoked)
                .LastOrDefault()?.IdpUsername;
        }
    }

    /// <summary>
    /// Binds an existing-Jellyfin-user OIDC login to its map row, atomically: finds the owning row
    /// (by subject, else account), and - all under one lock -
    /// <list type="bullet">
    /// <item>rejects the login (<see cref="MapBindOutcome.Revoked"/>) when the identity is revoked, or the
    /// account is and <paramref name="trustLink"/> is false;</item>
    /// <item>rejects it (<see cref="MapBindOutcome.Conflict"/>) when the account is owned by a different
    /// provider/subject and <paramref name="trustLink"/> is false. A rejection changes nothing;</item>
    /// <item>adds a fresh row when none exists (<see cref="MapBindOutcome.Created"/>);</item>
    /// <item>re-points the row at this identity when a field changed - IdP switch, legacy back-fill,
    /// email refresh - preserving <c>LogoutSid</c> (<see cref="MapBindOutcome.Rebound"/>);</item>
    /// <item>does nothing when the row is already correct (<see cref="MapBindOutcome.Unchanged"/>).</item>
    /// </list>
    /// The result carries the mismatch flags and previous provider so the caller can log outside
    /// the lock. Persists (debounced) only when a row was added or changed.
    /// </summary>
    public MapBindResult BindOidcLogin(
        string providerId, string subject, string username, string userId, string email, bool emailVerified, bool trustLink,
        string? idpUsername = null)
    {
        var claimName = idpUsername ?? username;
        MapBindResult result;
        var write = false;

        lock (_gate)
        {
            var e = SelectRow(providerId, subject, username, userId, claimName);
            if (e is { AdminLinked: true, Subject.Length: 0 } && subject.Length > 0
                && IsUnclaimedLink(e, providerId, userId, username, claimName))
            {
                DetachSubject(providerId, subject);
            }

            if (subject.Length > 0 && IsRevoked(providerId, subject))
            {
                return new MapBindResult(MapBindOutcome.Revoked, false, false, providerId);
            }

            var providerMismatch = e != null && !string.IsNullOrEmpty(e.ProviderId)
                                   && !IsAt(e, providerId);
            var subjectMismatch = e != null && !string.IsNullOrEmpty(e.Subject) && subject.Length > 0
                                  && !string.Equals(e.Subject, subject, StringComparison.Ordinal);
            var mismatch = providerMismatch || subjectMismatch;
            var previousProvider = e?.ProviderId ?? string.Empty;

            // Never repoint a row already bound to a different Jellyfin user; not even trustLink
            // overrides this, or one account's login would be handed to another identity.
            var boundToDifferentUser = e != null && !string.IsNullOrEmpty(e.UserId)
                                       && !IsSameUser(e.UserId, userId);

            var revokedAccount = e == null && _entries.Any(x => x.Revoked && IsAccountRow(x, userId, username));

            // A pending link reserves the account for the IdP username it names.
            var reserved = e is { AdminLinked: true, Subject.Length: 0 } && !IsExpected(e, username, claimName);

            if (revokedAccount && !trustLink)
            {
                result = new MapBindResult(MapBindOutcome.Revoked, false, false, previousProvider);
            }
            else if (boundToDifferentUser || reserved || (mismatch && !trustLink))
            {
                result = new MapBindResult(MapBindOutcome.Conflict, true, providerMismatch, previousProvider);
            }
            else if (e == null)
            {
                _entries.Add(CreateEntry(
                    username, providerId, subject, userId, email, emailVerified, idpUsername ?? string.Empty));
                write = true;
                result = new MapBindResult(MapBindOutcome.Created, false, false, previousProvider);
            }
            else
            {
                var emailChanged = emailVerified && email.Length > 0
                                   && !string.Equals(e.Email, email, StringComparison.OrdinalIgnoreCase);
                var nameChanged = idpUsername != null && !string.Equals(e.IdpUsername, idpUsername, StringComparison.Ordinal);
                if (!(mismatch || string.IsNullOrEmpty(e.Subject) || string.IsNullOrEmpty(e.UserId) || emailChanged || nameChanged))
                {
                    result = new MapBindResult(MapBindOutcome.Unchanged, false, false, previousProvider);
                }
                else
                {
                    e.AdminLinked &= !mismatch;
                    e.ProviderId = providerId;
                    e.Subject = subject.Length > 0 ? subject : e.Subject;
                    e.ExpectedUsername = subject.Length > 0 ? string.Empty : e.ExpectedUsername;
                    e.UserId = userId;
                    e.Username = username;
                    e.IdpUsername = idpUsername ?? e.IdpUsername;
                    if (emailVerified && email.Length > 0)
                    {
                        e.Email = email;
                        e.EmailVerified = true;
                    }

                    write = true;
                    result = new MapBindResult(MapBindOutcome.Rebound, mismatch, providerMismatch, previousProvider);
                }
            }
        }

        if (write)
        {
            SaveDebounced();
        }

        return result;
    }

    /// The identity moves to an admin's link, lifting any revocation; the rows it leaves keep their
    /// accounts unclaimable by username. Call under <see cref="_gate"/>.
    private void DetachSubject(string providerId, string subject)
    {
        foreach (var old in _entries.Where(x => IsIdentity(x, providerId, subject)))
        {
            Revoke(old);
            old.Subject = string.Empty;
        }
    }

    private static void Revoke(UserProviderEntry e)
    {
        e.Revoked = true;
        e.Email = string.Empty;
        e.EmailVerified = false;
        e.AdminLinked = false;
    }

    /// <summary>Renames this user's rows (matched by id, else unowned by old username). Returns true (and persists) if any changed.</summary>
    public bool Rename(string userId, string oldUsername, string newUsername)
    {
        lock (_gate)
        {
            var rows = _entries.Where(x => IsSameUser(x.UserId, userId)).ToList();
            if (rows.Count == 0)
            {
                rows = _entries.Where(x => IsUnownedNamed(x, oldUsername)).ToList();
            }

            if (rows.TrueForAll(x => string.Equals(x.Username, newUsername, StringComparison.Ordinal)))
            {
                return false;
            }

            rows.ForEach(x => x.Username = newUsername);
        }

        SaveDebounced();
        return true;
    }

    /// <summary>Records this login's sid on the (provider, subject) row. Returns true (and persists) if it changed.</summary>
    public bool SetLogoutSid(string providerId, string subject, string sid)
    {
        lock (_gate)
        {
            var e = Live.FirstOrDefault(x => IsIdentity(x, providerId, subject));
            if (e == null || string.Equals(e.LogoutSid, sid, StringComparison.Ordinal))
            {
                return false;
            }

            e.LogoutSid = sid;
        }

        SaveDebounced();
        return true;
    }

    /// Removes a deleted user's rows. Revoked identities stay, so deleting the account can't
    /// re-admit them. Returns the number removed.
    public int PruneUser(Guid userId, string username)
    {
        var id = userId.ToString();
        int removed;
        lock (_gate)
        {
            var rows = _entries.Where(e => IsAccountRow(e, id, username)).ToList();
            var kept = rows.Where(e => e.Revoked && !string.IsNullOrEmpty(e.Subject)).ToList();
            // The account's sessions go with it, so there is nothing left for a logout to end.
            kept.ForEach(e => e.LogoutSid = string.Empty);
            // A kept row without an id must not go on reserving the name.
            kept.FindAll(e => string.IsNullOrEmpty(e.UserId)).ForEach(e => e.Username = string.Empty);

            removed = _entries.RemoveAll(e => rows.Contains(e) && !kept.Contains(e));
            if (rows.Count == 0)
            {
                return 0;
            }
        }

        WriteFile();
        return removed;
    }

    /// Writes the map before returning, for changes that must survive a restart. On failure the
    /// change stays in memory and is written again later. Don't call inside <see cref="Atomically"/>.
    public bool SaveNow()
    {
        return WriteFile();
    }

    private void SaveDebounced()
    {
        lock (_gate)
        {
            _flushPending = true;
            if (_flushScheduled)
            {
                return;
            }

            _flushScheduled = true;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(FlushDelay).ConfigureAwait(false);
            lock (_gate)
            {
                _flushScheduled = false;
            }

            try
            {
                FlushPending();
            }
            catch (Exception ex)
            {
                // Fire-and-forget boundary - never let a background write fault go unobserved.
                _logger.LogError(ex, "OIDC identity map background flush failed");
            }
        });
    }

    private void FlushPending()
    {
        lock (_gate)
        {
            if (!_flushPending)
            {
                return;
            }
        }

        WriteFile();
    }

    private UserProviderEntry? Find(Func<UserProviderEntry, bool> predicate)
    {
        lock (_gate)
        {
            var e = _entries.FirstOrDefault(predicate);
            return e == null ? null : Copy(e);
        }
    }

    private static UserProviderEntry Copy(UserProviderEntry e) => new()
    {
        Username = e.Username,
        ProviderId = e.ProviderId,
        Subject = e.Subject,
        UserId = e.UserId,
        Email = e.Email,
        EmailVerified = e.EmailVerified,
        LogoutSid = e.LogoutSid,
        AdminLinked = e.AdminLinked,
        IdpUsername = e.IdpUsername,
        ExpectedUsername = e.ExpectedUsername,
        Revoked = e.Revoked,
    };

    /// <summary>Serializes the map to disk atomically, outside the map lock. Returns false (logged) on failure.</summary>
    private bool WriteFile()
    {
        if (_path is null)
        {
            return true; // in-memory test store
        }

        if (IsUnreadable)
        {
            return false;
        }

        lock (_fileWriteLock)
        {
            List<UserProviderEntry> snapshot;
            lock (_gate)
            {
                snapshot = _entries.Select(Copy).ToList();
                // This write covers everything queued so far; a failure below queues it again.
                _flushPending = false;
            }

            SnapshotTaken?.Invoke();

            try
            {
                var tmp = _path + ".tmp";
                // On disk before the rename, or a power cut can leave the map empty or cut off.
                using (var stream = File.Create(tmp))
                {
                    JsonSerializer.Serialize(stream, snapshot, JsonOpts);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tmp, _path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogError(ex, "Failed to persist the OIDC identity map to {Path}", _path);
                lock (_gate)
                {
                    _flushPending = true;
                }

                return false;
            }
        }
    }

    private void CleanupTempFile()
    {
        try
        {
            if (_path is not null)
            {
                File.Delete(_path + ".tmp"); // leftover from a crash mid-write; no-op if absent
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove stale OIDC identity map temp file {Path}", _path + ".tmp");
        }
    }

    private (List<UserProviderEntry> Entries, bool Existed) Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return (new List<UserProviderEntry>(), false);
            }

            var list = JsonSerializer.Deserialize<List<UserProviderEntry>>(File.ReadAllText(_path), JsonOpts);
            if (list != null && !list.Contains(null!))
            {
                // A hand-written all-zero id means none; Jellyfin's user lookup throws on it.
                list.ForEach(e => e.UserId = Guid.TryParse(e.UserId, out var id) && id == Guid.Empty ? string.Empty : e.UserId);
                return (list, true);
            }

            LogUnreadable(null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogUnreadable(ex);
        }

        IsUnreadable = true;
        return (new List<UserProviderEntry>(), true);
    }

    private void LogUnreadable(Exception? ex)
        => _logger.LogError(
            ex,
            "Failed to read the OIDC identity map at {Path}. SSO sign-in is refused until the file is fixed, "
            + "or deleted to start empty, and Jellyfin is restarted",
            _path);

    private void MigrateFromConfig()
    {
        if (_fileExisted)
        {
            return;
        }

        var legacy = OidcPlugin.Instance?.Configuration?.UserProviderMap;
        if (legacy is not { Count: > 0 })
        {
            return;
        }

        int count;
        lock (_gate)
        {
            _entries.AddRange(legacy);
            count = _entries.Count;
        }

        if (!WriteFile())
        {
            // Leave the config copy in place; retry on the next startup (file still absent).
            lock (_gate)
            {
                _entries.Clear();
            }

            return;
        }

        legacy.Clear();
        try
        {
            OidcPlugin.Instance?.PersistConfiguration();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Migrated the OIDC identity map but could not rewrite the plugin config to drop the old copy");
        }

        _logger.LogInformation("Migrated {Count} OIDC identity row(s) from the plugin config to {Path}", count, _path);
    }
}

/// What <see cref="UserProviderMapStore.BindOidcLogin"/> did.
public enum MapBindOutcome
{
    /// The row was already correct for this login - nothing written.
    Unchanged,

    /// No row existed; a fresh one was added.
    Created,

    /// An existing row was re-pointed at this identity.
    Rebound,

    /// The row is owned by a different provider/subject and no verified-email link vouched for it - nothing written, login must be denied.
    Conflict,

    /// An administrator removed this identity's or account's link - nothing written, login must be denied.
    Revoked,
}

/// <summary>Outcome of a <see cref="UserProviderMapStore.BindOidcLogin"/> call, for the caller to log outside the store lock.</summary>
public readonly record struct MapBindResult(
    MapBindOutcome Outcome,
    bool WasIdentityMismatch,
    bool MismatchOnProvider,
    string PreviousProviderId);
