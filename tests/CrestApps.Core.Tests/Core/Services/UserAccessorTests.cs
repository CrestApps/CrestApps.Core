using System.Security.Claims;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.Http;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class UserAccessorTests
{
    [Fact]
    public void User_WhenNothingWasAssigned_FallsBackToTheHttpRequestPrincipal()
    {
        // Arrange
        var requestUser = CreatePrincipal("request-user");
        var accessor = new UserAccessor(CreateHttpContextAccessor(requestUser));

        // Act
        var user = accessor.User;

        // Assert
        Assert.Same(requestUser, user);
    }

    [Fact]
    public void User_WhenThereIsNoHttpContext_ReturnsNull()
    {
        // Arrange
        var accessor = new UserAccessor(new HttpContextAccessor());

        // Act
        var user = accessor.User;

        // Assert
        Assert.Null(accessor.User);
    }

    [Fact]
    public void User_WhenAssigned_OverridesTheHttpRequestPrincipal()
    {
        // Arrange
        var hubUser = CreatePrincipal("hub-user");
        var accessor = new UserAccessor(CreateHttpContextAccessor(CreatePrincipal("request-user")))
        {
            User = hubUser,
        };

        // Act
        var user = accessor.User;

        // Assert
        Assert.Same(hubUser, user);
    }

    [Fact]
    public void User_WhenAssignedNull_FallsBackToTheHttpRequestPrincipal()
    {
        // Arrange
        var requestUser = CreatePrincipal("request-user");
        var accessor = new UserAccessor(CreateHttpContextAccessor(requestUser))
        {
            User = CreatePrincipal("hub-user"),
        };

        // Act
        accessor.User = null;

        // Assert
        Assert.Same(requestUser, accessor.User);
    }

    [Fact]
    public async Task User_WhenAssigned_FlowsAcrossAsynchronousContinuations()
    {
        // Arrange
        var hubUser = CreatePrincipal("hub-user");
        var accessor = new UserAccessor(new HttpContextAccessor())
        {
            User = hubUser,
        };

        // Act
        await Task.Yield();

        var observedUser = await Task.Run(() => accessor.User, TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(hubUser, observedUser);
    }

    [Fact]
    public async Task User_WhenAssignedInsideAnAsynchronousFlow_DoesNotLeakToTheCaller()
    {
        // Arrange
        var accessor = new UserAccessor(new HttpContextAccessor());

        // Act
        var observedUser = await AssignAndObserveAsync(accessor, CreatePrincipal("hub-user"));

        // Assert
        Assert.NotNull(observedUser);
        Assert.Null(accessor.User);
    }

    [Fact]
    public async Task User_IsIsolatedBetweenConcurrentFlows()
    {
        // Arrange
        var accessor = new UserAccessor(new HttpContextAccessor());
        var firstUser = CreatePrincipal("first-user");
        var secondUser = CreatePrincipal("second-user");

        // Act
        var results = await Task.WhenAll(
            AssignAndObserveAsync(accessor, firstUser),
            AssignAndObserveAsync(accessor, secondUser));

        // Assert
        Assert.Same(firstUser, results[0]);
        Assert.Same(secondUser, results[1]);
        Assert.Null(accessor.User);
    }

    [Fact]
    public void BeginScope_WinsOverTheRequestPrincipal_AndRestoresItWhenDisposed()
    {
        var requestUser = CreatePrincipal("staff");
        var service = CreatePrincipal("service");
        var accessor = new UserAccessor(CreateHttpContextAccessor(requestUser));

        using (accessor.BeginScope(service))
        {
            Assert.Same(service, accessor.User);
        }

        Assert.Same(requestUser, accessor.User);
    }

    [Fact]
    public void BeginScope_WithNoPrincipal_IsAVisitor_NotTheRequestPrincipal()
    {
        var accessor = new UserAccessor(CreateHttpContextAccessor(CreatePrincipal("staff")));

        using (accessor.BeginScope(null))
        {
            Assert.NotNull(accessor.User);
            Assert.False(accessor.User.Identity?.IsAuthenticated ?? false);
        }

        Assert.Equal("staff", accessor.User?.Identity?.Name);
    }

    [Fact]
    public void BeginScope_LeavesTheAssignedPrincipalUntouched_AndNests()
    {
        var hubUser = CreatePrincipal("hub");
        var outer = CreatePrincipal("outer");
        var inner = CreatePrincipal("inner");
        var accessor = new UserAccessor(new HttpContextAccessor());

        accessor.User = hubUser;

        using (accessor.BeginScope(outer))
        {
            using (accessor.BeginScope(inner))
            {
                Assert.Same(inner, accessor.User);
            }

            Assert.Same(outer, accessor.User);
        }

        Assert.Same(hubUser, accessor.User);
    }

    [Fact]
    public async Task BeginScope_DoesNotLeakIntoAFlowThatStartedBeforeIt()
    {
        var accessor = new UserAccessor(CreateHttpContextAccessor(CreatePrincipal("staff")));
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        var other = Task.Run(async () =>
        {
            started.SetResult();
            await release.Task;

            return accessor.User;
        }, TestContext.Current.CancellationToken);

        await started.Task;

        using (accessor.BeginScope(CreatePrincipal("service")))
        {
            release.SetResult();

            Assert.Equal("staff", (await other)?.Identity?.Name);
        }
    }

    [Fact]
    public void BeginScope_DisposedOutOfOrder_NeverBringsADisposedScopeBack()
    {
        var accessor = new UserAccessor(CreateHttpContextAccessor(CreatePrincipal("staff")));

        var outer = accessor.BeginScope(CreatePrincipal("outer"));
        var inner = accessor.BeginScope(CreatePrincipal("inner"));

        // The outer scope ends first: the inner one is still the current scope, and stays so.
        outer.Dispose();

        Assert.Equal("inner", accessor.User?.Identity?.Name);

        // Once the inner one ends too, the outer one, already disposed, does not come back.
        inner.Dispose();

        Assert.Equal("staff", accessor.User?.Identity?.Name);

        // Disposing either again changes nothing.
        outer.Dispose();
        inner.Dispose();

        Assert.Equal("staff", accessor.User?.Identity?.Name);
    }

    [Fact]
    public void BeginScope_DisposedOutOfOrder_KeepsTheScopesStillOpen()
    {
        var accessor = new UserAccessor(new HttpContextAccessor());

        var first = accessor.BeginScope(CreatePrincipal("first"));
        var second = accessor.BeginScope(CreatePrincipal("second"));
        var third = accessor.BeginScope(CreatePrincipal("third"));

        second.Dispose();
        third.Dispose();

        // The second scope ended before the third one: the first one, still open, owns the flow again.
        Assert.Equal("first", accessor.User?.Identity?.Name);

        first.Dispose();

        Assert.Null(accessor.User);
    }

    [Fact]
    public async Task BeginScope_InnerDisposedInAnotherFlow_DoesNotOutliveEveryScope()
    {
        var accessor = new UserAccessor(CreateHttpContextAccessor(CreatePrincipal("staff")));

        var outer = accessor.BeginScope(CreatePrincipal("outer"));
        var inner = accessor.BeginScope(CreatePrincipal("inner"));

        // The inner scope ends in another flow: this flow still holds it as its current scope.
        await Task.Run(inner.Dispose, TestContext.Current.CancellationToken);

        Assert.Equal("outer", accessor.User?.Identity?.Name);

        // Once the outer scope ends too, no scope is open, so the principal of the request is back.
        outer.Dispose();

        Assert.Equal("staff", accessor.User?.Identity?.Name);

        // A scope begun now nests in no ended scope.
        using (accessor.BeginScope(CreatePrincipal("next")))
        {
            Assert.Equal("next", accessor.User?.Identity?.Name);
        }

        Assert.Equal("staff", accessor.User?.Identity?.Name);
    }


    [Fact]
    public void User_AssignedInsideAScope_DoesNotReplaceTheScopesPrincipal()
    {
        var hubUser = CreatePrincipal("admin");
        var accessor = new UserAccessor(new HttpContextAccessor());

        using (accessor.BeginScope(CreatePrincipal("service")))
        {
            // A hub that assigns its caller inside a service identity's scope does not elevate the scope.
            accessor.User = hubUser;

            Assert.Equal("service", accessor.User?.Identity?.Name);
        }

        // The assignment set the principal outside the scope, found once the scope ends.
        Assert.Same(hubUser, accessor.User);
    }

    [Fact]
    public void User_AssignedInsideAVisitorScope_LeavesAVisitor()
    {
        var accessor = new UserAccessor(new HttpContextAccessor());

        using (accessor.BeginScope(null))
        {
            accessor.User = CreatePrincipal("admin");

            Assert.NotNull(accessor.User);
            Assert.False(accessor.User.Identity?.IsAuthenticated ?? false);
        }
    }

    [Fact]
    public void User_AssignedNull_ClearsTheAssignedPrincipal_InsideAScopeAsOutside()
    {
        var requestUser = CreatePrincipal("request-user");
        var accessor = new UserAccessor(CreateHttpContextAccessor(requestUser))
        {
            User = CreatePrincipal("hub-user"),
        };

        using (accessor.BeginScope(CreatePrincipal("service")))
        {
            // Inside a scope, null clears the assigned principal as it does outside one; the scope still wins.
            accessor.User = null;

            Assert.Equal("service", accessor.User?.Identity?.Name);
        }

        Assert.Same(requestUser, accessor.User);
    }

    private static async Task<ClaimsPrincipal> AssignAndObserveAsync(UserAccessor accessor, ClaimsPrincipal user)
    {
        accessor.User = user;

        await Task.Delay(10, TestContext.Current.CancellationToken);

        return accessor.User;
    }

    private static HttpContextAccessor CreateHttpContextAccessor(ClaimsPrincipal user)
    {
        return new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = user,
            },
        };
    }

    private static ClaimsPrincipal CreatePrincipal(string name)
    {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "Test"));
    }
}
