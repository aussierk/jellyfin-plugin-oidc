using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.OIDC.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OIDC.Services;

public class UserSyncService
{
    private const int MaxUsernameLength = 255;

    // Static because the service is scoped: two first sign-ins must not both create the account.
    private static readonly SemaphoreSlim AccountLock = new(1, 1);

    private static readonly string OidcProviderId = typeof(Auth.OidcAuthProvider).FullName!;

    private readonly IUserManager _userManager;
    private readonly RbacService _rbacService;
    private readonly ProfileImageService _profileImageService;
    private readonly UserProviderMapStore _mapStore;
    private readonly ILogger<UserSyncService> _logger;

    public UserSyncService(
        IUserManager userManager,
        RbacService rbacService,
        ProfileImageService profileImageService,
        UserProviderMapStore mapStore,
        ILogger<UserSyncService> logger)
    {
        _userManager = userManager;
        _rbacService = rbacService;
        _profileImageService = profileImageService;
        _mapStore = mapStore;
        _logger = logger;
    }

    /// Ensures the Jellyfin user exists and is bound to this identity, resolving by sub, then verified email, then username.
    public Task<Guid> SyncUserAsync(
        string username,
        string? displayName,
        string? subject,
        string? email,
        bool emailVerified,
        string providerId,
        string[] roles)
        => SyncAsync(username, displayName, subject, email, emailVerified, providerId, onlyUserId: null, roles);

    // With onlyUserId set, any other outcome is refused before anything is written or created.
    private async Task<Guid> SyncAsync(
        string username,
        string? displayName,
        string? subject,
        string? email,
        bool emailVerified,
        string providerId,
        Guid? onlyUserId,
        string[] roles)
    {
        if (_mapStore.IsUnreadable)
        {
            throw new SsoDeniedException(
                "SSO sign-in is unavailable because the server can't read its account links. Contact an administrator.");
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            throw new SsoDeniedException("Username from IdP token is empty.");
        }

        if (username.Length > MaxUsernameLength)
        {
            throw new SsoDeniedException(
                $"Username '{username[..20]}...' exceeds the maximum allowed length of {MaxUsernameLength} characters.");
        }

        if (username.Any(char.IsControl))
        {
            throw new SsoDeniedException("Username from IdP token contains invalid control characters.");
        }

        // '/' and '\' aren't rejected by CreateUserAsync/Jellyfin's own validation until deeper in
        // the framework, where the failure surfaces as an ArgumentException - caught by the generic
        // handler at the controller call site and returned as a 500, logged as an error, even though
        // this is a deterministic bad-input case (a colliding/crafted preferred_username), not a
        // server fault. Reject it here instead so it takes the same clean 403 path as every other
        // rejected username.
        if (username.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new SsoDeniedException("Username from IdP token contains a path separator ('/' or '\\'), which Jellyfin does not allow in usernames.");
        }

        var config = OidcPlugin.CurrentConfig;
        var sub = (subject ?? string.Empty).Trim();
        var mail = (email ?? string.Empty).Trim();

        Jellyfin.Database.Implementations.Entities.User? user;
        var created = false;

        // Held until a new account is bound, so a concurrent sign-in can't see it half made.
        await AccountLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // One lock from the first lookup to the write, so an administrator's change can't land
            // between deciding which account wins and binding it.
            user = _mapStore.Atomically(
                () => SignInExisting(config, providerId, sub, username, mail, emailVerified, onlyUserId, roles));

            if (user == null)
            {
                created = true;
                _rbacService.RequireRoleMatch(roles, providerId, username);

                // The up-front checks above catch the common cases ('/', '\', control chars, length),
                // but Jellyfin's own username rules can reject more (and can change between versions).
                // Map that to the same clean deny path rather than letting it bubble up as a 500.
                try
                {
                    user = await _userManager.CreateUserAsync(username).ConfigureAwait(false);
                }
                catch (ArgumentException ex)
                {
                    _logger.LogWarning(
                        "OIDC audit: decision=deny provider={Provider} subject={Subject} user={User} reason=invalid-username",
                        providerId, ClaimParser.RedactSubject(sub), username);
                    throw new SsoDeniedException(
                        $"Username '{username}' from the IdP token is not valid for Jellyfin: {ex.Message}", ex);
                }

                user.AuthenticationProviderId = OidcProviderId;
                user.SetPermission(PermissionKind.IsDisabled, false);
                await _userManager.UpdateUserAsync(user).ConfigureAwait(false);

                _mapStore.Upsert(UserProviderMapStore.CreateEntry(
                    user.Username, providerId, sub, user.Id.ToString(), mail, emailVerified, idpUsername: username));

                _logger.LogInformation(
                    "Created new OIDC user: {Username} (provider={Provider}, subject={Subject})",
                    user.Username, providerId, ClaimParser.RedactSubject(sub));
            }
        }
        finally
        {
            AccountLock.Release();
        }

        if (!created
            && config.MigrateLocalUsers
            && !string.Equals(user.AuthenticationProviderId, OidcProviderId, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "Migrating user {Username} from {OldProvider} to OidcAuthProvider (provider={Provider})",
                user.Username, user.AuthenticationProviderId ?? "none", providerId);
            user.AuthenticationProviderId = OidcProviderId;
            await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
        }

        await ApplyDisplayNameAsync(user, displayName, config, providerId).ConfigureAwait(false);

        _logger.LogDebug(
            "Synced OIDC user: username={Username}, subject={Subject}, provider={Provider}",
            user.Username, ClaimParser.RedactSubject(sub), providerId);

        return user.Id;
    }

    /// For a retry of an already-synced session: every account check again, without creating or
    /// switching accounts, because an administrator can change either in between.
    public Task ConfirmAsync(
        Guid userId, string username, string? displayName, string? subject, string? email, bool emailVerified, string providerId)
        => string.IsNullOrWhiteSpace(subject)
            ? throw Unconfirmed()
            : SyncAsync(username, displayName, subject, email, emailVerified, providerId, userId, roles: []);

    private static SsoDeniedException Unconfirmed() => new("Your sign-in could not be confirmed. Sign in again.");

    /// Decides which account this identity signs in to, checks it may, and binds it. Returns null
    /// when a new account should be created. Call inside the map's lock.
    private Jellyfin.Database.Implementations.Entities.User? SignInExisting(
        PluginConfiguration config, string providerId, string sub, string username, string mail, bool emailVerified,
        Guid? onlyUserId, string[] roles)
    {
        // An administrator's pending link outranks whatever this identity resolved to before.
        var claimant = sub.Length > 0
            ? PendingLinkOwners(_userManager, _mapStore, providerId, username).FirstOrDefault()
            : null;

        // Except a disabled account's, when the identity already has an account. With none it still
        // applies, so skipping it can't create one.
        if (claimant != null && claimant.HasPermission(PermissionKind.IsDisabled)
            && _mapStore.FindBySubject(providerId, sub) is { } bound && FindOwner(_userManager, bound) != null)
        {
            claimant = null;
        }

        // Only an administrator's new link, claimed above, lifts a revocation.
        if (claimant == null && sub.Length > 0 && _mapStore.IsRevoked(providerId, sub))
        {
            _logger.LogWarning(
                "OIDC audit: decision=deny provider={Provider} subject={Subject} user={User} reason=identity-revoked",
                providerId, ClaimParser.RedactSubject(sub), username);
            throw new SsoDeniedException(
                "An administrator removed this sign-in's access. To restore it, an administrator can link an account "
                + "to this sign-in on the plugin's configuration page.");
        }

        var entry = claimant == null && sub.Length > 0 ? _mapStore.FindBySubject(providerId, sub) : null;

        var user = entry != null ? FindOwner(_userManager, entry) : claimant;
        var resolvedBySubject = entry != null && user != null;

        // Opt-in, and only from a TrustedForEmailLinking provider: a verified email is only as
        // trustworthy as the IdP asserting it. Both stored and incoming email must be verified.
        var linkedByEmail = false;
        if (user == null && config.LinkExistingUsersByEmail && emailVerified && mail.Length > 0
            && ProviderTrustedForEmailLinking(config, providerId))
        {
            var byEmail = _mapStore.FindByVerifiedEmail(mail);
            if (byEmail != null)
            {
                var candidate = FindOwner(_userManager, byEmail);
                if (candidate != null && candidate.HasPermission(PermissionKind.IsAdministrator))
                {
                    _logger.LogWarning(
                        "OIDC audit: decision=deny provider={Provider} subject={Subject} user={User} reason=admin-email-link-refused",
                        providerId, ClaimParser.RedactSubject(sub), candidate.Username);
                    throw new SsoDeniedException(
                        $"'{candidate.Username}' is an administrator account and cannot be linked to an OIDC identity by email. "
                        + "Sign in with the identity already registered to it.");
                }

                if (candidate != null)
                {
                    user = candidate;
                    linkedByEmail = true;
                    _logger.LogInformation(
                        "Linked OIDC login to existing user {Username} by verified email (provider={Provider})",
                        user.Username, providerId);
                }
            }
        }

        user ??= _userManager.GetUserByName(username);

        if (onlyUserId != null && user?.Id != onlyUserId)
        {
            throw Unconfirmed();
        }

        if (user == null)
        {
            if (!config.AutoCreateUsers)
            {
                _logger.LogWarning(
                    "OIDC audit: decision=deny provider={Provider} subject={Subject} user={User} reason=auto-create-disabled",
                    providerId, ClaimParser.RedactSubject(sub), username);
                throw new SsoDeniedException(
                    $"User '{username}' does not exist and auto-creation is disabled");
            }

            return null;
        }

        var adminLinked = sub.Length > 0 && _mapStore.IsAdminLinked(providerId, user.Id, user.Username, sub, username);

        // Users can often choose their own IdP username, so it alone (an old subject-less row
        // included) never reaches an administrator.
        if (!resolvedBySubject && !adminLinked && user.HasPermission(PermissionKind.IsAdministrator))
        {
            _logger.LogWarning(
                "OIDC audit: decision=deny provider={Provider} subject={Subject} user={User} reason=admin-no-nonsub-link",
                providerId, ClaimParser.RedactSubject(sub), user.Username);
            throw new SsoDeniedException(
                $"'{user.Username}' is an administrator account that is not linked to this sign-in. "
                + "Link it under \"Link Existing Accounts\" on the plugin's configuration page.");
        }

        if (user.HasPermission(PermissionKind.IsDisabled))
        {
            _logger.LogWarning(
                "OIDC audit: decision=deny provider={Provider} subject={Subject} user={User} reason=account-disabled",
                providerId, ClaimParser.RedactSubject(sub), user.Username);
            throw new SsoDeniedException(
                $"User '{user.Username}' is disabled in Jellyfin. Remove them from the IdP or re-enable them in Jellyfin.");
        }

        // Only an administrator's link lets a local account in unmigrated, so switching an
        // account back to password authentication still cuts off SSO.
        var isOidcUser = string.Equals(user.AuthenticationProviderId, OidcProviderId, StringComparison.Ordinal);
        if (!isOidcUser && !config.MigrateLocalUsers && !adminLinked)
        {
            _logger.LogWarning(
                "Login blocked: user '{Username}' is a local account that is not linked to provider {Provider}, "
                + "and MigrateLocalUsers is disabled.",
                user.Username, providerId);
            throw new SsoDeniedException(
                $"'{user.Username}' is a local account that is not linked to this sign-in. An administrator "
                + "can link it on the plugin's configuration page, or enable \"Migrate local users to SSO\".");
        }

        // Before the account is bound or migrated: a refused sign-in must leave it as it was. A retry
        // (onlyUserId) carries no roles; the first sign-in already passed this.
        if (onlyUserId == null)
        {
            _rbacService.RequireRoleMatch(roles, providerId, username);
        }

        var bind = _mapStore.BindOidcLogin(
            providerId, sub, user.Username, user.Id.ToString(), mail, emailVerified, trustLink: linkedByEmail,
            idpUsername: username);

        switch (bind.Outcome)
        {
            case MapBindOutcome.Created or MapBindOutcome.Rebound or MapBindOutcome.Unchanged:
                break;

            case MapBindOutcome.Revoked:
                _logger.LogWarning(
                    "OIDC audit: decision=deny provider={Provider} subject={Subject} user={User} reason=link-removed",
                    providerId, ClaimParser.RedactSubject(sub), user.Username);
                throw new SsoDeniedException(
                    $"An administrator removed the sign-in link for '{user.Username}'. "
                    + "An administrator can link it again on the plugin's configuration page.");

            // Anything else is refused, so a new outcome can't let a login through unhandled.
            default:
                // Owned by a different identity, and no verified-email link vouched for it.
                _logger.LogWarning(
                    "Login blocked: user '{Username}' is already owned by a different {What} " +
                    "(provider={RegisteredProvider}); login attempted via provider={AttemptedProvider} " +
                    "subject={Subject}.",
                    user.Username, bind.MismatchOnProvider ? "provider" : "subject",
                    bind.PreviousProviderId, providerId, ClaimParser.RedactSubject(sub));
                throw new SsoDeniedException(
                    $"User '{user.Username}' is registered to a different OIDC identity. " +
                    "Use the correct account or contact an administrator.");
        }

        if (bind is { Outcome: MapBindOutcome.Rebound, WasIdentityMismatch: true })
        {
            _logger.LogInformation(
                "OIDC audit: decision=migrate-provider provider={Provider} user={User} from={OldProvider}",
                providerId, user.Username, bind.PreviousProviderId);
        }

        return user;
    }

    /// The account a link row is for: by id, or by name for rows without one.
    internal static Jellyfin.Database.Implementations.Entities.User? FindOwner(IUserManager userManager, UserProviderEntry row)
    {
        if (Guid.TryParse(row.UserId, out var id))
        {
            return userManager.GetUserById(id);
        }

        return string.IsNullOrWhiteSpace(row.Username) ? null : userManager.GetUserByName(row.Username);
    }

    /// The accounts whose pending link at this provider waits for this IdP username.
    internal static IEnumerable<Jellyfin.Database.Implementations.Entities.User> PendingLinkOwners(
        IUserManager userManager, UserProviderMapStore mapStore, string providerId, string idpUsername)
    {
        foreach (var link in mapStore.PendingAdminLinks(providerId))
        {
            // A link naming another IdP username can't match, so skip the account lookup.
            if (!string.IsNullOrEmpty(link.ExpectedUsername)
                && !string.Equals(link.ExpectedUsername, idpUsername, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var owner = FindOwner(userManager, link);
            if (owner != null && UserProviderMapStore.IsExpected(link, owner.Username, idpUsername))
            {
                yield return owner;
            }
        }
    }

    public Task ApplyRolesAsync(Guid userId, string[] roles, string providerId)
        => _rbacService.ApplyRoleMappingsAsync(userId, roles, providerId);

    public Task ApplyProfileImageAsync(Guid userId, string? pictureUrl, string providerId)
        => _profileImageService.ApplyProfileImageAsync(userId, pictureUrl, providerId);

    private async Task ApplyDisplayNameAsync(
        Jellyfin.Database.Implementations.Entities.User user,
        string? displayName,
        PluginConfiguration config,
        string providerId)
    {
        var providerCfg = config.FindProvider(providerId);
        if (providerCfg?.SyncDisplayName != true || string.IsNullOrWhiteSpace(displayName))
        {
            return;
        }

        var desired = SanitizeUsername(displayName);
        if (desired.Length == 0 || string.Equals(desired, user.Username, StringComparison.Ordinal))
        {
            return;
        }

        var old = user.Username;
        try
        {
            await _userManager.RenameUser(user.Id, old, desired).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(
                "Skipped OIDC display-name rename '{Old}' -> '{Desired}': {Message}", old, desired, ex.Message);
            return;
        }

        _mapStore.Rename(user.Id.ToString(), old, desired);

        _logger.LogInformation(
            "Renamed Jellyfin user '{Old}' -> '{New}' from OIDC display name (provider={Provider})",
            old, desired, providerId);
    }

    private static bool ProviderTrustedForEmailLinking(PluginConfiguration config, string providerId)
        => config.FindProvider(providerId)?.TrustedForEmailLinking == true;

    /// Fold a display-name claim to Jellyfin's allowed username charset and length.
    private static string SanitizeUsername(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '\'' or '.' or '_' or '@' or '+' ? ch : ' ');
        }

        var s = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        return s.Length > MaxUsernameLength ? s[..MaxUsernameLength].Trim() : s;
    }
}
