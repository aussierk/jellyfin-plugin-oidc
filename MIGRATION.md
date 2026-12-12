# Migrating Existing Jellyfin Users to OIDC

If you already have Jellyfin users with watch history, favorites, playlists, etc., you can move them onto OIDC SSO without losing data - as long as the OIDC username matches the existing Jellyfin username.

## How it works

When a user completes SSO for the first time, the plugin (`UserSyncService.SyncUserAsync`) calls `_userManager.GetUserByName(username)` using the value of the configured **Username Claim** (default: `preferred_username`).

- **Existing user found**: that user is reused. All their existing watch state, favorites, playlists, and per-user preferences are preserved.
- **No match**: a new user is created (when `AutoCreateUsers` is enabled).

The match is by **exact username**. Case sensitivity follows whatever `IUserManager.GetUserByName` does in your Jellyfin version (currently case-insensitive in Jellyfin 12).

**Administrator accounts are never matched by username**, including by rows saved before an
upgrade. Before relying on SSO, [link](CONFIGURATION.md#linking-an-existing-account) each
administrator account under **Link Existing Accounts** (sign in with a password to do so), unless
it has already signed in through SSO since identities were keyed on `sub`. If no administrator
can sign in, see [Locked out of every admin account?](CONFIGURATION.md#linking-an-existing-account)

## What gets preserved

- Watch history (resume positions, played status)
- Favorites
- Playlists
- Subtitle, audio language, and other per-user playback preferences
- Created watchlists / collections owned by the user

## What gets overwritten on every SSO login

By default, the matched role mapping is re-applied each time the user logs in via SSO, so
these fields are replaced by the role mapping values:

- `IsAdministrator`
- `EnableMediaPlayback`, `EnableRemoteAccess`, audio/video transcoding flags
- `EnableLiveTvAccess`, `EnableLiveTvManagement`
- `EnableContentDeletion`, `EnableCollectionManagement`, `EnableSubtitleManagement`
- `EnableAllFolders` and the list of enabled folders (library access)
- Max Parental Rating (only when a role provides one; strictest wins across matched roles)

**Everything else is preserved** - access schedules, blocked/allowed tags, unrated-item
blocks, bitrate and session caps, SyncPlay level, and per-channel/device lists all carry
through from the user's current Jellyfin settings untouched. Plan your role mappings to
match the access you want users to have **before** they log in - otherwise their first SSO
login can still change the fields listed above.

If you'd rather not have SSO touch permissions at all for a batch of existing accounts,
turn **Manage user policy** off before migrating them (Role Mappings tab) - see
[Configuration → Turning off policy management](CONFIGURATION.md#turning-off-policy-management).
With it off, an SSO login only provisions/matches the account; nothing about their existing
Jellyfin policy changes. Turn it back on once you're ready for RBAC to take over. For
library access specifically, unchecking **Manage library access from role mappings** does
the same thing while still letting RBAC manage admin status and permissions - see
[Configuration → Role Mappings](CONFIGURATION.md#role-mappings).

## Migration steps

1. **Identify the username mismatch (if any)**

   For each existing Jellyfin user, check what `preferred_username` (or whichever claim you configured) the IdP will emit for them. Authentik exposes this on the user's profile; Keycloak shows it under the user attributes.

2. **Align the names**

   If the OIDC username differs from the Jellyfin username, pick one to change:
   - **Rename the Jellyfin user** - Dashboard → Users → click the user → change Username → Save.
   - **Or change the IdP attribute** - set the user's `preferred_username` in the IdP to match the existing Jellyfin name. (Keycloak: under user attributes; Authentik: under the user's profile.)

3. **Create role mappings that grant the same access the user has today**

   Open Plugins → OIDC RBAC → Role Mappings. For each role/group used in your IdP, define a mapping that grants the same libraries and permissions the user has now. Use the **Test Connection** button on the provider card to confirm discovery succeeds before the first login.

4. **Add the user to the right IdP group(s)**

   Make sure each user is in the IdP group whose name matches a Role Mapping's `RoleName`. With Authentik this is Directory → Groups; with Keycloak it's Groups under the realm.

5. **Log in via SSO**

   The first SSO login finds the existing user by name, leaves their data alone, and applies the role mapping.

## Opt-in migration features

The General settings tab exposes two migration options that default to **off**:

### Migrate local users to SSO (MigrateLocalUsers)

When enabled, the first time an existing local-password user successfully logs in via SSO their `AuthenticationProviderId` is automatically switched to `OidcAuthProvider`. This prevents them from continuing to use their old Jellyfin password. An account that already has an identity row for another provider or subject (for example after switching IdPs) is refused rather than migrated: [link](CONFIGURATION.md#linking-an-existing-account) it.

When disabled (default), a local account can use SSO only once it is [linked](CONFIGURATION.md#linking-an-existing-account) to the provider. It gets RBAC applied and keeps its password login.

### Sync display name from OIDC token (per-provider `SyncDisplayName`)

**Available.** The plugin now keys each account on the OIDC `sub` claim in its own
`UserProviderMap` (with the Jellyfin user id), so a rename can no longer orphan an account -
the next login still resolves by subject, not by the mutable name.

In Jellyfin the username *is* the display name, so enabling this **renames the Jellyfin
account** to match the Display Name Claim on every login. The claim is folded to Jellyfin's
allowed username characters and truncated to 255; a name that still collides with another
user is skipped (logged, login continues). Off by default, opt-in per provider in the
provider card's Claim mapping section.

Existing `UserProviderMap` rows written before sub-keying keep working and self-heal
(back-fill `Subject`/`UserId`) on the user's next login.

The map itself now lives in its own file next to the plugin config
(`plugins/configurations/Jellyfin.Plugin.OIDC.UserProviderMap.json`) so a login that touches
it no longer rewrites the whole plugin config. Any rows still in the old config location are
moved into that file automatically the first time the plugin starts after upgrading - no
action needed.

### Reclaim accounts across an IdP switch (LinkExistingUsersByEmail)

Retiring one IdP for another (e.g. Keycloak → Authentik) and want existing users to keep
their accounts instead of getting a duplicate on first login? Turn on **Link existing users
by verified email** (General tab) **and** tick **Trusted for email-based account linking** on
the new provider. A login whose subject/username doesn't resolve is then matched against an
existing account by email, as long as the email is verified on both the new login and the
account's stored record. The first matching login re-owns the account to the new provider.

The **Trusted for email-based account linking** flag is required because a verified email is
only as trustworthy as the IdP asserting it - many IdPs let a user set their own address.
Tick it only for a provider you fully control. With it off, the option has no effect for that
provider (logins still work, they just won't auto-link).

Two protections are unconditional: an **administrator** account can only be matched by OIDC
subject or an explicit [link](CONFIGURATION.md#linking-an-existing-account) (never by email or a bare username), and an account already bound to one OIDC identity is
never automatically repointed onto a **different** Jellyfin user.

## Caveats

### Duplicate accounts on username mismatch

If a user logs in via SSO before you've aligned usernames, the plugin will create a **second** Jellyfin user with the OIDC username, and the old account's data will not be visible to the new one. To recover, delete the new (empty) account and re-align the names before retrying, or [link](CONFIGURATION.md#linking-an-existing-account) the old account with that IdP username.

### Disabled users are blocked from SSO login

If a Jellyfin admin disables a user account, that user cannot log in via SSO - they will receive a `403 Forbidden` response. The plugin respects the disabled flag and will not re-enable it. To permanently lock someone out of SSO, disable them in Jellyfin or remove them from the IdP group.

### Password login for non-migrated users

If **Migrate local users to SSO** is off (the default), [linked](CONFIGURATION.md#linking-an-existing-account) local users who authenticate via SSO retain their Jellyfin password login. Unlinked local accounts are refused SSO.
