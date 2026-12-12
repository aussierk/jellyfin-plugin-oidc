using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using NSubstitute;

namespace Jellyfin.Plugin.OIDC.Tests.Fixtures;

/// User managers for the common cases. Unstubbed lookups return null and unstubbed tasks
/// complete, so tests only need to set up what differs.
public static class TestUsers
{
    /// A server holding these accounts, findable by id and by name.
    public static IUserManager ManagerFor(params User[] users)
    {
        var userManager = Substitute.For<IUserManager>();
        foreach (var user in users)
        {
            userManager.GetUserById(user.Id).Returns(user);
            userManager.GetUserByName(user.Username).Returns(user);
        }

        return userManager;
    }

    /// A server without this account that returns it when asked to create it.
    public static IUserManager ManagerThatCreates(User user)
    {
        var userManager = Substitute.For<IUserManager>();
        userManager.CreateUserAsync(user.Username).Returns(user);
        return userManager;
    }
}
