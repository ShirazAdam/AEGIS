using System.Security.Claims;
using Aegis.Api;
using Aegis.Governance;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Orleans.Runtime;

namespace Aegis.IntegrationTests;

public sealed class GoalIdentityTests
{
    [Fact]
    public async Task ClaimsAndExactGrantsRemainTenantAndSubjectScoped()
    {
        var tenant = Guid.NewGuid();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:Authorization:Grants:0:TenantId"] = tenant.ToString("D"),
            ["Aegis:Authorization:Grants:0:SubjectId"] = "subject",
            ["Aegis:Authorization:Grants:0:Permissions:0:Action"] = GovernanceActions.ManageExecution,
            ["Aegis:Authorization:Grants:0:Permissions:0:ResourceKind"] = "ExecutionEntity",
            ["Aegis:Authorization:Grants:0:Permissions:0:ResourceId"] = "goal.submit"
        }).Build();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("tenant_id", tenant.ToString("D")), new Claim("sub", "subject")], "test"))
        };
        var accessor = new ExecutionIdentityAccessor(new HttpContextAccessor { HttpContext = context }, configuration);
        var grants = new ConfiguredExecutionGrants(configuration);
        var manager = new ScopeManager(accessor, grants);
        var execution = Guid.NewGuid();
        var scope = await manager.ResolveForExecutionAsync(tenant, "subject", execution);
        Assert.True(scope.IsAuthenticated);
        Assert.Equal(execution, scope.ExecutionId);
        Assert.True(scope.Contains(new GovernanceResource(tenant, GovernanceResourceKind.ExecutionEntity, "goal.submit")));
        Assert.False(scope.Contains(new GovernanceResource(tenant, GovernanceResourceKind.ExecutionEntity, "other")));
        var deniedTenant = await manager.ResolveForExecutionAsync(Guid.NewGuid(), "subject", execution);
        var deniedSubject = await manager.ResolveForExecutionAsync(tenant, "other", execution);
        Assert.False(deniedTenant.IsAuthenticated);
        Assert.False(deniedSubject.IsAuthenticated);
        Assert.Equal(execution, deniedTenant.ExecutionId);
        Assert.Equal(execution, deniedSubject.ExecutionId);

        context.User.AddIdentity(new ClaimsIdentity([new Claim("tenant_id", tenant.ToString("D"))], "test"));
        Assert.Null(await accessor.GetCurrentIdentityAsync());
    }

    [Fact]
    public async Task SignedTicketsRejectTamperingAndUseSharedKey()
    {
        var tenant = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenant, "subject", GovernanceActorKind.Human, "subject");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:Internal:ScopeTicketSigningKey"] = Convert.ToBase64String(new byte[32])
        }).Build();
        var accessor = new ExecutionIdentityAccessor(new HttpContextAccessor(), configuration);
        using var identityLease = accessor.Enter(identity);
        var scope = await new ScopeManager(accessor, new GrantResolver(identity))
            .ResolveForExecutionAsync(tenant, "subject", Guid.NewGuid());
        var first = new ExecutionScopeTicketService(configuration);
        var second = new ExecutionScopeTicketService(configuration);
        var encoded = first.Create(scope);
        Assert.True(second.TryValidate(encoded, out var ticket));
        Assert.Equal(scope.ExecutionId, ticket!.ExecutionId);
        Assert.False(second.TryValidate(encoded + "x", out _));
    }

    [Fact]
    public void ScopeTicketsRequireAConfiguredSharedSigningKey()
    {
        var configuration = new ConfigurationBuilder().Build();

        Assert.Throws<InvalidOperationException>(() => new ExecutionScopeTicketService(configuration));
    }

    [Fact]
    public async Task RequestContextTicketRebuildsScopeFromCurrentGrant()
    {
        var tenant = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenant, "subject", GovernanceActorKind.Human, "subject");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:Internal:ScopeTicketSigningKey"] = Convert.ToBase64String(new byte[32])
        }).Build();
        var identities = new ExecutionIdentityAccessor(new HttpContextAccessor(), configuration);
        var manager = new ScopeManager(identities, new GrantResolver(identity));
        ExecutionScope scope;
        using (identities.Enter(identity))
        {
            scope = await manager.ResolveForExecutionAsync(tenant, "subject", Guid.NewGuid());
        }

        var tickets = new ExecutionScopeTicketService(configuration);
        var accessor = new RequestCurrentExecutionScopeAccessor(new ExecutionScopeContext(), tickets, identities, manager);
        try
        {
            RequestContext.Set(ExecutionScopeTicketService.RequestContextKey, tickets.Create(scope));
            var restored = await accessor.GetCurrentScopeAsync();
            Assert.NotNull(restored);
            Assert.True(restored!.IsAuthenticated);
            Assert.Equal(scope.ExecutionId, restored.ExecutionId);
            Assert.Equal(scope.TenantId, restored.TenantId);

            RequestContext.Set(ExecutionScopeTicketService.RequestContextKey, "invalid");
            Assert.Null(await accessor.GetCurrentScopeAsync());
        }
        finally
        {
            RequestContext.Remove(ExecutionScopeTicketService.RequestContextKey);
        }
    }

    private sealed class GrantResolver(ExecutionIdentity identity) : IExecutionScopeGrantResolver
    {
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(
            ExecutionIdentity current, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScopeGrant?>(current == identity ? new ExecutionScopeGrant(identity) : null);
    }
}
