using Aegis.Api;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orchestration;
using Aegis.Orleans;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.TestingHost;

namespace Aegis.IntegrationTests;

public sealed class GoalDispatchSecurityTests : IAsyncLifetime
{
    private readonly TestCluster _cluster;
    private readonly ExecutionScope _scope;
    private readonly ExecutionScopeTicketService _tickets;
    private readonly GoalWorkItem _work;

    public GoalDispatchSecurityTests()
    {
        var tenant = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var workId = Guid.NewGuid();
        var settings = new Dictionary<string, string?>
        {
            ["Aegis:Internal:ScopeTicketSigningKey"] = Convert.ToBase64String(new byte[32]),
            ["Aegis:Authorization:Grants:0:TenantId"] = tenant.ToString("D"),
            ["Aegis:Authorization:Grants:0:SubjectId"] = "subject",
            ["Aegis:Authorization:Grants:0:Permissions:0:Action"] = GovernanceActions.ManageExecution,
            ["Aegis:Authorization:Grants:0:Permissions:0:ResourceKind"] = "ExecutionEntity",
            ["Aegis:Authorization:Grants:0:Permissions:0:ResourceId"] = "goal.submit"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var identity = new ExecutionIdentityAccessor(new HttpContextAccessor(), configuration);
        var manager = new ScopeManager(identity, new ConfiguredExecutionGrants(configuration));
        using (identity.Enter(new ExecutionIdentity(tenant, "subject", GovernanceActorKind.Human, "subject")))
        {
            _scope = manager.ResolveForExecutionAsync(tenant, "subject", execution).AsTask().GetAwaiter().GetResult();
        }

        _tickets = new ExecutionScopeTicketService(configuration);
        _work = new GoalWorkItem(workId, tenant, execution, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "subject", "subject", new string('A', 64), DateTimeOffset.UtcNow, GoalWorkStatus.Leased, 1,
            Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1), null, null);
        TestState.Configuration = configuration;
        TestState.Work = _work;
        TestState.Graph = new InMemoryExecutionGraph();
        TestState.Audit = new InMemoryAuditEventStore();
        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<SiloConfigurator>();
        _cluster = builder.Build();
    }

    public async Task InitializeAsync() => await _cluster.DeployAsync();
    public Task DisposeAsync() => _cluster.DisposeAsync().AsTask();

    [Fact]
    public async Task GrainUsesSignedTicketAndRealGovernance()
    {
        var grain = _cluster.GrainFactory.GetGrain<IGoalDispatchGrain>(RuntimeGrainKey.Create(_work.TenantId, _work.WorkId));
        try
        {
            RequestContext.Set(ExecutionScopeTicketService.RequestContextKey, _tickets.Create(_scope));
            await grain.RecordClaimedWorkAsync(_work.TenantId, _work.ExecutionId, _work.WorkId, _work.LeaseToken!.Value);
            Assert.NotEmpty(await TestState.Audit.GetExecutionEventsAsync(_work.TenantId, _work.ExecutionId));

            RequestContext.Set(ExecutionScopeTicketService.RequestContextKey, _tickets.Create(_scope) + "x");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                grain.RecordClaimedWorkAsync(_work.TenantId, _work.ExecutionId, _work.WorkId, _work.LeaseToken.Value));
            RequestContext.Remove(ExecutionScopeTicketService.RequestContextKey);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                grain.RecordClaimedWorkAsync(_work.TenantId, _work.ExecutionId, _work.WorkId, _work.LeaseToken.Value));
        }
        finally
        {
            RequestContext.Remove(ExecutionScopeTicketService.RequestContextKey);
        }
    }

    public sealed class SiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder builder)
        {
            builder.AddMemoryGrainStorage("AegisRuntime");
            builder.UseInMemoryReminderService();
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IConfiguration>(TestState.Configuration);
                services.AddHttpContextAccessor();
                services.AddSingleton<ExecutionIdentityAccessor>();
                services.AddSingleton<ITrustedExecutionIdentityAccessor>(sp => sp.GetRequiredService<ExecutionIdentityAccessor>());
                services.AddSingleton<ConfiguredExecutionGrants>();
                services.AddSingleton<IExecutionScopeGrantResolver>(sp => sp.GetRequiredService<ConfiguredExecutionGrants>());
                services.AddSingleton<IPolicyEngine>(sp => sp.GetRequiredService<ConfiguredExecutionGrants>());
                services.AddSingleton<IScopeManager, ScopeManager>();
                services.AddSingleton<ExecutionScopeContext>();
                services.AddSingleton<ExecutionScopeTicketService>();
                services.AddSingleton<ICurrentExecutionScopeAccessor, RequestCurrentExecutionScopeAccessor>();
                services.AddSingleton<IExecutionGraph>(TestState.Graph);
                services.AddSingleton<IAuditEventStore>(TestState.Audit);
                services.AddSingleton<IAuthorisationAuditSink, ExecutionGraphAuthorisationAuditSink>();
                services.AddSingleton<IAuthorisationService, AuthorisationService>();
                services.AddSingleton<IGovernedOperationExecutor, GovernedOperationExecutor>();
                services.AddSingleton<IRuntimeOperationAuthorizer, GovernedRuntimeOperationAuthorizer>();
                services.AddSingleton<IGoalWorkStore, Store>();
            });
        }
    }

    private static class TestState
    {
        public static IConfiguration Configuration { get; set; } = null!;
        public static GoalWorkItem Work { get; set; } = null!;
        public static IExecutionGraph Graph { get; set; } = null!;
        public static IAuditEventStore Audit { get; set; } = null!;
    }

    private sealed class Store : IGoalWorkStore
    {
        public ValueTask<GoalWorkItem?> GetAsync(Guid tenantId, Guid workId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<GoalWorkItem?>(tenantId == TestState.Work.TenantId && workId == TestState.Work.WorkId ? TestState.Work : null);
        public ValueTask<GoalWorkItem> SubmitAsync(GoalSubmissionRecord submission, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<GoalWorkItem?> ClaimNextAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> MarkDispatchStartedAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> CompleteAsync(Guid workId, Guid leaseToken, string responseSha256, ProtectedGoalResponse response, string providerId, string modelId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<StoredGoalResponse?> GetResponseAsync(Guid tenantId, Guid executionId, string subjectId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> FailAsync(Guid workId, Guid leaseToken, string errorCode, bool uncertain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> ReleaseBeforeDispatchAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
