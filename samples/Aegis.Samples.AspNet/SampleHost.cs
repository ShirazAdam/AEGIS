using System.Net;
using System.Text.Json;
using Aegis.DataContext;
using Aegis.Governance;
using Aegis.Providers;

namespace Aegis.Samples.AspNet;

public sealed class SampleHost
{
    internal static readonly Dictionary<string, string?> OfflineRoster = new()
    {
        ["Aegis:ModelRoster:Roles:0:Name"] = "planner",
        ["Aegis:ModelRoster:Roles:0:Priority:0"] = "echo/offline",
        ["Aegis:ModelRoster:Roles:1:Name"] = "writer",
        ["Aegis:ModelRoster:Roles:1:Priority:0"] = "echo/offline",
        ["Aegis:ModelRoster:Providers:0:Id"] = "echo",
        ["Aegis:ModelRoster:Providers:0:Kind"] = "Local",
        ["Aegis:ModelRoster:Providers:0:Endpoint"] = "http://127.0.0.1/v1/chat/completions",
        ["Aegis:ModelRoster:Providers:0:AuthMode"] = "None",
        ["Aegis:ModelRoster:Providers:0:Models:0:Id"] = "offline",
        ["Aegis:ModelRoster:Providers:0:Models:0:Roles:0"] = "planner",
        ["Aegis:ModelRoster:Providers:0:Models:0:Roles:1"] = "writer",
        ["Aegis:ModelRoster:Providers:0:Models:0:MaximumDataClassification"] = "Restricted"
    };
}

internal sealed class EchoChatHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var messages = payload.RootElement.GetProperty("messages");
        var prompt = messages[messages.GetArrayLength() - 1].GetProperty("content").GetString();
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                choices = new[] { new { message = new { content = $"Offline echo ({messages.GetArrayLength()} messages): {prompt}" } } }
            })
        };
    }
}

internal sealed class SamplePrincipal : ITrustedExecutionIdentityAccessor, IExecutionScopeGrantResolver
{
    public const string Subject = "local-demo";
    public const string Agent = "sample-agent";
    private readonly ExecutionIdentity _identity;
    private readonly GovernancePermission[] _permissions;
    private readonly ExecutionScopeGrant _grant;

    public Guid TenantId { get; } = Guid.NewGuid();
    public Guid ExecutionId { get; } = Guid.NewGuid();
    public Guid ConversationId { get; } = Guid.NewGuid();

    public SamplePrincipal(ModelRoster roster)
    {
        _identity = new ExecutionIdentity(TenantId, Subject, GovernanceActorKind.Human, Subject);
        _permissions = roster.Models.Select(model =>
            new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, model.RouteId))
            .Append(new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, Agent))
            .ToArray();
        _grant = new ExecutionScopeGrant(_identity, permissions: _permissions,
            resourceBoundaries: roster.Models.Select(model => new GovernanceResourceBoundary(GovernanceResourceKind.Model, model.RouteId))
                .Append(new GovernanceResourceBoundary(GovernanceResourceKind.Agent, Agent)),
            maximumDataClassification: DataClassification.Restricted);
    }

    public IPolicyEngine CreatePolicy() => new StaticPolicyEngine([], [], [new GovernancePolicy("local-sample",
        _permissions.Select((permission, index) => new GovernancePolicyRule(
            $"demo-{index}", permission, PolicyEffect.Allow, "LocalSample")))]);

    public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<ExecutionIdentity?>(_identity);
    }

    public ValueTask<ExecutionScopeGrant?> ResolveAsync(ExecutionIdentity identity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<ExecutionScopeGrant?>(_identity == identity ? _grant : null);
    }
}
