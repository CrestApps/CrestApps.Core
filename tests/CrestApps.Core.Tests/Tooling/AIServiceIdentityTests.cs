using System.Security.Claims;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.Tests.Tooling;

public sealed class AIServiceIdentityTests
{
    [Fact]
    public void APrincipalMadeByTheFactory_IsAServiceIdentity()
    {
        var principal = AIServiceIdentity.CreatePrincipal("post-session");

        Assert.True(AIServiceIdentity.IsServicePrincipal(principal));
        Assert.Equal(AIToolCallerTrust.Service, AIToolCaller.FromPrincipal(principal).Trust);
    }

    [Fact]
    public void AMarkedPrincipal_KeepsItsClaims_AndIsAServiceIdentity()
    {
        var marked = AIServiceIdentity.EnsureServicePrincipal(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Analyst")], "custom")),
            "Workflow");

        Assert.True(AIServiceIdentity.IsServicePrincipal(marked));
        Assert.True(marked.IsInRole("Analyst"));
    }

    [Theory]
    [InlineData("Bearer")]
    [InlineData(null)]
    public void TheMarkerClaim_OnAnotherIdentity_DoesNotMakeAServiceIdentity(string authenticationType)
    {
        // A claim mapped from an external token, or put on an identity that is not authenticated, must not pass as a
        // service: only the identities Core makes count.
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AIServiceIdentity.ClaimType, "spoofed")], authenticationType));

        Assert.False(AIServiceIdentity.IsServicePrincipal(principal));
        Assert.NotEqual(AIToolCallerTrust.Service, AIToolCaller.FromPrincipal(principal).Trust);
    }

    [Fact]
    public void AnIdentityOfTheServiceTypeWithoutTheClaim_IsNotAServiceIdentity()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "x")], AIServiceIdentity.AuthenticationType));

        Assert.False(AIServiceIdentity.IsServicePrincipal(principal));
    }
}
