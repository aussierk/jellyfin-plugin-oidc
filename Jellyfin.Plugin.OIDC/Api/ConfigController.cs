using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Duende.IdentityModel.Client;
using Jellyfin.Plugin.OIDC.Configuration;
using Jellyfin.Plugin.OIDC.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OIDC.Api;

[ApiController]
[Route("sso/OIDC/Config")]
[Authorize(Policy = Policies.RequiresElevation)]
public class ConfigController : ControllerBase
{
    private const string MapUnreadableMessage = "The identity map file can't be read. See the server log.";

    private const string DiscoveryFailedMessage =
        "Unable to retrieve a discovery document from the given Issuer URL. Check the URL and try again; see the server log for details.";

    private readonly RbacService _rbacService;
    private readonly ILocalizationManager _localization;
    private readonly OidcProtocolService _protocol;
    private readonly UserProviderMapStore _mapStore;
    private readonly IUserManager _userManager;
    private readonly ILogger<ConfigController> _logger;

    public ConfigController(
        RbacService rbacService,
        ILocalizationManager localization,
        OidcProtocolService protocol,
        UserProviderMapStore mapStore,
        IUserManager userManager,
        ILogger<ConfigController> logger)
    {
        _rbacService = rbacService;
        _localization = localization;
        _protocol = protocol;
        _mapStore = mapStore;
        _userManager = userManager;
        _logger = logger;
    }

    [HttpGet("Libraries")]
    public ActionResult<Dictionary<string, string>> GetLibraries()
    {
        return Ok(_rbacService.GetAvailableLibraries());
    }

    /// The parental ratings this server knows (from its configured metadata country), for the
    /// role-mapping "Max Parental Rating" dropdown. Name is what the mapping stores; Score/SubScore
    /// are informational (ordering + display).
    [HttpGet("Ratings")]
    public ActionResult GetRatings()
    {
        var ratings = _localization.GetParentalRatings()
            .Where(r => !string.IsNullOrWhiteSpace(r.Name))
            .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Select(r => new
            {
                r.Name,
                Score = r.RatingScore?.Score,
                SubScore = r.RatingScore?.SubScore
            })
            .OrderBy(r => r.Score ?? int.MaxValue)
            .ThenBy(r => r.SubScore ?? int.MaxValue)
            .ToList();

        return Ok(ratings);
    }

    [HttpGet("Status")]
    public ActionResult GetStatus()
    {
        var config = OidcPlugin.CurrentConfig;
        return Ok(new
        {
            PluginVersion = OidcPlugin.Instance?.Version?.ToString() ?? "unknown",
            ProviderCount = config.Providers.Count,
            RoleMappingCount = config.RoleMappings.Count,
            IdentityMapCount = _mapStore.Count,
            EnabledProviders = config.Providers.Where(p => p.Enabled).Select(p => p.DisplayName).ToList()
        });
    }

    /// Links the admin can remove: unclaimed ones, and those an administrator created.
    [HttpGet("IdentityMap")]
    public ActionResult GetLinks()
        => _mapStore.IsUnreadable ? MapUnreadable() : Ok(_mapStore.Snapshot()
            .Where(UserProviderMapStore.IsRemovableLink)
            .Select(e => new
            {
                e.UserId,
                Username = UserSyncService.FindOwner(_userManager, e)?.Username ?? e.Username,
                e.ProviderId,
                e.ExpectedUsername,
                Claimed = !string.IsNullOrEmpty(e.Subject),
                e.AdminLinked
            })
            .ToList());

    /// Lets the next sign-in with the expected (else account) username at this provider claim the
    /// account, replacing any identity it is linked to now.
    [HttpPost("IdentityMap")]
    public ActionResult CreateLink([FromBody] IdentityLinkRequest request)
    {
        if (_mapStore.IsUnreadable)
        {
            return MapUnreadable();
        }

        var provider = OidcPlugin.CurrentConfig.FindProvider(request.ProviderId);
        if (provider == null)
        {
            return BadRequest("Unknown provider. Save the provider before linking accounts to it.");
        }

        // GetUserById throws on an empty id.
        var user = request.UserId == Guid.Empty ? null : _userManager.GetUserById(request.UserId);
        if (user == null)
        {
            return BadRequest("Unknown user.");
        }

        var expected = request.ExpectedUsername?.Trim() ?? string.Empty;

        // One lock from the checks to the change, so two requests can't both pass them.
        var result = _mapStore.Atomically(() => AddLink(request, user, provider, expected));

        // Saved outside that lock: see SaveNow.
        return result is NoContentResult ? Saved() : result;
    }

    private ActionResult Saved()
        => _mapStore.SaveNow()
            ? NoContent()
            : StatusCode(
                StatusCodes.Status507InsufficientStorage,
                "The change is in effect but couldn't be saved, so a restart would undo it. See the server log.");

    private ObjectResult MapUnreadable()
        => StatusCode(StatusCodes.Status503ServiceUnavailable, MapUnreadableMessage);

    private ActionResult AddLink(
        IdentityLinkRequest request, Jellyfin.Database.Implementations.Entities.User user,
        OidcProviderConfig provider, string expected)
    {
        var known = _mapStore.LastIdpUsername(user.Id, provider.ProviderId);
        if (expected.Length == 0 && known != null && !string.Equals(known, user.Username, StringComparison.OrdinalIgnoreCase))
        {
            // Blank would wait for a name the IdP doesn't send, so make the admin choose.
            return StatusCode(StatusCodes.Status428PreconditionRequired, new { IdpUsername = known });
        }

        var name = expected.Length > 0 ? expected : user.Username;
        var taken = UserSyncService.PendingLinkOwners(_userManager, _mapStore, provider.ProviderId, name)
            .Any(owner => owner.Id != user.Id);
        if (taken)
        {
            return UnprocessableEntity("Another pending link at this provider already expects that username.");
        }

        if (!request.Replace)
        {
            var replaced = _mapStore.LinkReplacedBy(provider.ProviderId, user.Id, user.Username);
            var movesFrom = _mapStore.IdentitiesNamed(provider.ProviderId, name, user.Id, user.Username)
                .Select(e => UserSyncService.FindOwner(_userManager, e)?.Username)
                .FirstOrDefault(owner => owner != null);
            if (replaced != null || movesFrom != null)
            {
                return Conflict(new { Replaces = replaced?.ProviderId, MovesFrom = movesFrom, IdpUsername = name });
            }
        }

        _mapStore.ReplaceWithLink(new UserProviderEntry
        {
            Username = user.Username,
            ProviderId = provider.ProviderId,
            UserId = user.Id.ToString(),
            ExpectedUsername = expected,
            AdminLinked = true
        });
        _logger.LogWarning(
            "OIDC audit: decision=admin-link actor={Actor} user={User} provider={Provider}",
            User?.Identity?.Name, user.Username, provider.ProviderId);

        return NoContent();
    }

    [HttpDelete("IdentityMap")]
    public ActionResult DeleteLink(
        [FromQuery] string? providerId = null, [FromQuery] string? userId = null, [FromQuery] string? username = null)
    {
        if (_mapStore.IsUnreadable)
        {
            return MapUnreadable();
        }

        // Optional because old rows can have no provider; empty matches only those.
        if (!_mapStore.RemoveLink(providerId ?? string.Empty, userId, username))
        {
            return NotFound();
        }

        _logger.LogWarning(
            "OIDC audit: decision=admin-unlink actor={Actor} user={User} provider={Provider}",
            User?.Identity?.Name, string.IsNullOrEmpty(userId) ? username : userId, providerId);

        return Saved();
    }

    [HttpPost("TestProvider")]
    public async Task<ActionResult> TestProvider([FromBody] ProviderTestRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Authority))
        {
            return Ok(new { Success = false, Error = "Issuer URL is required" });
        }

        var (disco, blockReason) = await _protocol.FetchDiscoveryAsync(
            request.Authority, request.AllowLoopbackAuthority, request.AllowLinkLocalAuthority).ConfigureAwait(false);
        if (blockReason != null)
        {
            _logger.LogWarning("TestProvider blocked Authority {Authority}: {Reason}", request.Authority, blockReason);
            return Ok(new { Success = false, Error = blockReason });
        }

        if (disco!.IsError)
        {
            _logger.LogError(
                "TestProvider discovery failed for {Authority}: {ErrorType} - {Error}",
                request.Authority,
                disco.ErrorType,
                disco.Error);
            return Ok(new
            {
                Success = false,
                Error = DiscoveryFailedMessage
            });
        }

        return Ok(new
        {
            Success = true,
            Issuer = disco.Issuer,
            AuthorizationEndpoint = disco.AuthorizeEndpoint,
            TokenEndpoint = disco.TokenEndpoint,
            UserInfoEndpoint = disco.UserInfoEndpoint,
            JwksUri = disco.JwksUri,
            ScopesSupported = disco.ScopesSupported?.ToList() ?? new List<string>(),
            UnsupportedRequestedScopes = OidcProtocolService.MissingScopes(disco, request.Scopes)
        });
    }
}

public class IdentityLinkRequest
{
    public Guid UserId { get; set; }
    public string ProviderId { get; set; } = string.Empty;

    /// Confirms discarding the account's current link, or moving a sign-in off another account.
    public bool Replace { get; set; }

    /// The username the IdP sends for this person; blank means the account name.
    public string? ExpectedUsername { get; set; }
}

public class ProviderTestRequest
{
    public string Authority { get; set; } = string.Empty;
    public string? Scopes { get; set; }
    public bool AllowLoopbackAuthority { get; set; }
    public bool AllowLinkLocalAuthority { get; set; }
}
