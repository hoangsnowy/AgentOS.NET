// A role change revokes the member's personal API tokens; the toast used to say only "X is now Y".

using AgentOs.SharedKernel.Identity;
using AgentOs.Web.Components.Pages;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class UsersAppTests
{
    [Theory]
    [InlineData(0, ".")]
    [InlineData(1, ". Their personal API token was revoked.")]
    [InlineData(3, ". Their 3 personal API tokens were revoked.")]
    public void RoleChanged_SaysWhatItCost(int revoked, string rest)
    {
        UsersApp.RoleChanged("lan", UserRoles.Viewer, revoked).ShouldBe($"lan is now {UserRoles.Label(UserRoles.Viewer)}{rest}");
    }
}
