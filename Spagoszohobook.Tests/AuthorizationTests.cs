using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Spagoszohobook.Services;

namespace Spagoszohobook.Tests;

public class AuthorizationTests
{
    private static GraphAuthStatus Status(string provider, bool configured) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SharePoint:Provider"] = provider,
            ["AzureAd:TenantId"] = configured ? "11111111-1111-1111-1111-111111111111" : "",
            ["AzureAd:ClientId"] = configured ? "22222222-2222-2222-2222-222222222222" : "",
            ["AzureAd:ClientSecret"] = configured ? "x" : ""
        }).Build());

    private static async Task<bool> Succeeds(GraphAuthStatus status, bool authenticated)
    {
        var req = new SharePointAccessRequirement();
        var user = authenticated ? new ClaimsPrincipal(new ClaimsIdentity("test")) : new ClaimsPrincipal(new ClaimsIdentity());
        var ctx = new AuthorizationHandlerContext([req], user, null);
        await new SharePointAccessHandler(status).HandleAsync(ctx);
        return ctx.HasSucceeded;
    }

    [Fact] public async Task Mock_AllowsAnonymous() => Assert.True(await Succeeds(Status("Mock", false), false));
    [Fact] public async Task Graph_Configured_BlocksAnonymous() => Assert.False(await Succeeds(Status("Graph", true), false));
    [Fact] public async Task Graph_NotConfigured_StillBlocksAnonymous() => Assert.False(await Succeeds(Status("Graph", false), false));
    [Fact] public async Task Graph_AllowsAuthenticated() => Assert.True(await Succeeds(Status("Graph", true), true));
    [Fact] public void Default_ProviderIsMock() => Assert.False(Status("", true).IsGraphMode);
}
