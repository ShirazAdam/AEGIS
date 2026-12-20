using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using Aegis.Api;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orchestration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Aegis.IntegrationTests;

public sealed class GoalSubmissionTests
{
    private const string TokenIssuer = "goal-identity-test-issuer";
    private const string TokenAudience = "goal-identity-test-audience";
    private const string Subject = "private-test-subject";
    private const string AlternateSubjectClaim = "user_id";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid RejectionAuditTenant = new("acdf0d2b-6e9a-4bfc-a0aa-cab9fcbaa541");
    private static readonly Guid RejectionAuditExecution = new("6aa4b6d6-14e9-4c15-850c-ad435a9ac876");
    private static readonly SigningCredentials SigningCredentials = new(
        new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)), SecurityAlgorithms.HmacSha256);

    [Theory]
    [InlineData("tenant_id", "missing", "MissingTenantClaim")]
    [InlineData("tenant_id", "duplicate", "DuplicateTenantClaim")]
    [InlineData("tenant_id", "malformed", "InvalidTenantClaim")]
    [InlineData("tenant_id", "empty-guid", "InvalidTenantClaim")]
    [InlineData("sub", "missing", "MissingSubjectClaim")]
    [InlineData(AlternateSubjectClaim, "duplicate", "DuplicateSubjectClaim")]
    [InlineData("sub", "blank", "InvalidSubjectClaim")]
    [InlineData("sub", "too-long", "InvalidSubjectClaim")]
    public async Task GoalEndpointsAuditRejectedClaimsWithoutRecordingRequestData(
        string claimType, string claimVariant, string reasonCode)
    {
        var subjectClaim = claimType == AlternateSubjectClaim ? AlternateSubjectClaim : "sub";
        var validClaims = ValidClaims(subjectClaim);
        var claims = validClaims.Where(claim => claim.Type != claimType).Concat(claimVariant switch
        {
            "missing" => [],
            "duplicate" => validClaims.Where(claim => claim.Type == claimType)
                .Append(new Claim(claimType, claimType == "tenant_id" ? Guid.NewGuid().ToString("D") : "another-subject")),
            "malformed" => [new Claim(claimType, "private-invalid-tenant")],
            "empty-guid" => [new Claim(claimType, Guid.Empty.ToString("D"))],
            "blank" => [new Claim(claimType, "  ")],
            "too-long" => [new Claim(claimType, new string('s', 257))],
            _ => throw new ArgumentOutOfRangeException(nameof(claimVariant))
        });
        var audit = new InMemoryAuditEventStore();
        var work = new RecordingStore();
        await using var app = BuildGoalEndpointHost(audit, work, subjectClaim);
        await app.StartAsync();
        var execution = Guid.NewGuid();
        using var client = CreateGoalClient(app, execution, claims);

        using var submission = await client.PostAsJsonAsync("/api/goals", new SubmitGoalRequest("Private goal text"));
        Assert.Equal(HttpStatusCode.Unauthorized, submission.StatusCode);
        Assert.Empty(await submission.Content.ReadAsStringAsync());
        Assert.Empty(submission.Headers.WwwAuthenticate);
        var submittedEvents = await audit.GetExecutionEventsAsync(RejectionAuditTenant, RejectionAuditExecution);
        AssertRejectionEvent(Assert.Single(submittedEvents), "goal.submit", reasonCode);

        using var retrieval = await client.GetAsync($"/api/goals/{execution:D}/response");
        Assert.Equal(HttpStatusCode.Unauthorized, retrieval.StatusCode);
        Assert.Empty(await retrieval.Content.ReadAsStringAsync());
        Assert.Empty(retrieval.Headers.WwwAuthenticate);
        var events = await audit.GetExecutionEventsAsync(RejectionAuditTenant, RejectionAuditExecution);
        Assert.Collection(events,
            item => Assert.Equal(submittedEvents[0].EventId, item.EventId),
            item => AssertRejectionEvent(item, "goal.response", reasonCode));
        Assert.Empty(await audit.GetExecutionEventsAsync(Tenant, execution));
        Assert.Null(work.Submission);
        Assert.Null(work.RequestedExecutionId);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.Accepted, HttpStatusCode.NotFound)]
    public async Task NormalGoalRequestsKeepTheirStatusAndDoNotRecordClaimRejections(
        bool authenticated, HttpStatusCode submissionStatus, HttpStatusCode retrievalStatus)
    {
        var audit = new InMemoryAuditEventStore();
        var work = new RecordingStore();
        await using var app = BuildGoalEndpointHost(audit, work);
        await app.StartAsync();
        var execution = Guid.NewGuid();
        using var client = CreateGoalClient(app, execution, authenticated ? ValidClaims() : null);

        using var submission = await client.PostAsJsonAsync("/api/goals", new SubmitGoalRequest("Prepare a report"));
        using var retrieval = await client.GetAsync($"/api/goals/{execution:D}/response");

        Assert.Equal(submissionStatus, submission.StatusCode);
        Assert.Equal(retrievalStatus, retrieval.StatusCode);
        if (authenticated)
        {
            Assert.Equal(execution, work.Submission?.ExecutionId);
            Assert.Equal(execution, work.RequestedExecutionId);
            Assert.True(retrieval.Headers.CacheControl?.NoStore);
            Assert.NotEmpty(await audit.GetExecutionEventsAsync(Tenant, execution));
        }
        else
        {
            Assert.Contains(submission.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
            Assert.Contains(retrieval.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
            Assert.Null(work.Submission);
            Assert.Null(work.RequestedExecutionId);
        }

        Assert.Empty(await audit.GetExecutionEventsAsync(RejectionAuditTenant, RejectionAuditExecution));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmissionRequiresAnExplicitAuditedGrant(bool allowed)
    {
        var tenant = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenant, "subject", GovernanceActorKind.Human, "subject");
        var permission = new GovernancePermission(
            GovernanceActions.ManageExecution, GovernanceResourceKind.ExecutionEntity, "goal.submit");
        var grant = new ExecutionScopeGrant(identity,
            permissions: allowed ? [permission] : [],
            resourceBoundaries: [new GovernanceResourceBoundary(GovernanceResourceKind.ExecutionEntity, "goal.submit")]);
        var scope = await new ScopeManager(new IdentityAccessor(identity), new GrantResolver(grant))
            .ResolveForExecutionAsync(tenant, "subject", execution);
        var context = new ExecutionScopeContext();
        using var lease = context.Enter(scope);
        var audit = new InMemoryAuditEventStore();
        var engine = new StaticPolicyEngine([], [], [new GovernancePolicy("allow", [
            new GovernancePolicyRule("allow", permission, PolicyEffect.Allow, "Allowed")])]);
        var executor = new GovernedOperationExecutor(
            new AuthorisationService(engine, new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), audit)),
            audit);
        var store = new RecordingStore();
        var service = new GoalSubmissionService(context, executor, store);
        if (allowed)
        {
            var result = await service.SubmitAsync("Prepare a report", execution);
            Assert.Equal(execution, result.ExecutionId);
            Assert.Equal(tenant, store.Submission!.TenantId);
            Assert.Equal("subject", store.Submission.SubjectId);
        }
        else
        {
            await Assert.ThrowsAsync<AuthorisationDeniedException>(async () =>
                await service.SubmitAsync("Prepare a report", execution));
            Assert.Null(store.Submission);
        }

        Assert.NotEmpty(await audit.GetExecutionEventsAsync(tenant, execution));
    }

    [Fact]
    public async Task AuditFailurePreventsSubmission()
    {
        var tenant = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenant, "subject", GovernanceActorKind.Human, "subject");
        var permission = new GovernancePermission(
            GovernanceActions.ManageExecution, GovernanceResourceKind.ExecutionEntity, "goal.submit");
        var scope = await new ScopeManager(new IdentityAccessor(identity), new GrantResolver(
            new ExecutionScopeGrant(identity, permissions: [permission],
                resourceBoundaries: [new GovernanceResourceBoundary(GovernanceResourceKind.ExecutionEntity, "goal.submit")])))
            .ResolveForExecutionAsync(tenant, "subject", execution);
        var context = new ExecutionScopeContext();
        using var lease = context.Enter(scope);
        var engine = new StaticPolicyEngine([], [], [new GovernancePolicy("allow", [
            new GovernancePolicyRule("allow", permission, PolicyEffect.Allow, "Allowed")])]);
        var store = new RecordingStore();
        var service = new GoalSubmissionService(context,
            new GovernedOperationExecutor(new AuthorisationService(engine, new FailingAuditSink()), new InMemoryAuditEventStore()),
            store);
        await Assert.ThrowsAsync<AuthorisationAuditException>(async () =>
            await service.SubmitAsync("Prepare a report", execution));
        Assert.Null(store.Submission);
    }

    private static Claim[] ValidClaims(string subjectClaim = "sub") =>
        [new("tenant_id", Tenant.ToString("D")), new(subjectClaim, Subject)];

    private static WebApplication BuildGoalEndpointHost(IAuditEventStore audit, RecordingStore work, string subjectClaim = "sub")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:Authentication:SubjectClaim"] = subjectClaim,
            ["Aegis:Authorization:Grants:0:TenantId"] = Tenant.ToString("D"),
            ["Aegis:Authorization:Grants:0:SubjectId"] = Subject,
            ["Aegis:Authorization:Grants:0:Permissions:0:Action"] = GovernanceActions.ManageExecution,
            ["Aegis:Authorization:Grants:0:Permissions:0:ResourceKind"] = "ExecutionEntity",
            ["Aegis:Authorization:Grants:0:Permissions:0:ResourceId"] = "goal.submit",
            ["Aegis:Authorization:Grants:0:Permissions:1:Action"] = GovernanceActions.AccessData,
            ["Aegis:Authorization:Grants:0:Permissions:1:ResourceKind"] = "ExecutionEntity",
            ["Aegis:Authorization:Grants:0:Permissions:1:ResourceId"] = "goal.response",
            ["Aegis:GoalResponses:KeyId"] = "test-key",
            ["Aegis:GoalResponses:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        });
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = TokenIssuer,
                ValidAudience = TokenAudience,
                IssuerSigningKey = SigningCredentials.Key,
                ValidateIssuerSigningKey = true
            };
        });
        builder.Services.AddAuthorization();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<ExecutionIdentityAccessor>();
        builder.Services.AddSingleton<ITrustedExecutionIdentityAccessor>(services =>
            services.GetRequiredService<ExecutionIdentityAccessor>());
        builder.Services.AddSingleton<ConfiguredExecutionGrants>();
        builder.Services.AddSingleton<IExecutionScopeGrantResolver>(services =>
            services.GetRequiredService<ConfiguredExecutionGrants>());
        builder.Services.AddSingleton<IPolicyEngine>(services => services.GetRequiredService<ConfiguredExecutionGrants>());
        builder.Services.AddSingleton<IScopeManager, ScopeManager>();
        builder.Services.AddSingleton<ExecutionScopeContext>();
        builder.Services.AddSingleton<ICurrentExecutionScopeAccessor>(services => services.GetRequiredService<ExecutionScopeContext>());
        builder.Services.AddSingleton(audit);
        builder.Services.AddSingleton<IGoalWorkStore>(work);
        builder.Services.AddSingleton<IExecutionGraph, InMemoryExecutionGraph>();
        builder.Services.AddSingleton<IAuthorisationAuditSink, ExecutionGraphAuthorisationAuditSink>();
        builder.Services.AddSingleton<IAuthorisationService, AuthorisationService>();
        builder.Services.AddSingleton<IGovernedOperationExecutor, GovernedOperationExecutor>();
        builder.Services.AddSingleton<IGoalResponseProtector, GoalResponseProtector>();
        builder.Services.AddSingleton<GoalSubmissionService>();
        builder.Services.AddSingleton<GoalResponseService>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGoalSubmission();
        return app;
    }

    private static HttpClient CreateGoalClient(WebApplication app, Guid execution, IEnumerable<Claim>? claims)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("Idempotency-Key", execution.ToString("D"));
        if (claims is not null)
        {
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = TokenIssuer,
                Audience = TokenAudience,
                Subject = new ClaimsIdentity(claims),
                SigningCredentials = SigningCredentials
            });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static void AssertRejectionEvent(AuditEvent auditEvent, string operation, string reasonCode)
    {
        Assert.True(auditEvent.IsPersisted);
        Assert.Equal(AuditEventKind.Governance, auditEvent.Kind);
        Assert.Equal(AuditEventPhase.Observed, auditEvent.Phase);
        Assert.Equal("ExecutionIdentityRejected", auditEvent.Name);
        Assert.Equal("unverified", auditEvent.ActorId);
        Assert.Null(auditEvent.OperationId);
        Assert.Equal(2, auditEvent.Attributes.Count);
        Assert.Equal(operation, auditEvent.Attributes["operation"]);
        Assert.Equal(reasonCode, auditEvent.Attributes["reasonCode"]);
    }

    private sealed class IdentityAccessor(ExecutionIdentity identity) : ITrustedExecutionIdentityAccessor
    {
        public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionIdentity?>(identity);
    }

    private sealed class GrantResolver(ExecutionScopeGrant grant) : IExecutionScopeGrantResolver
    {
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(ExecutionIdentity identity, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScopeGrant?>(grant);
    }

    private sealed class FailingAuditSink : IAuthorisationAuditSink
    {
        public ValueTask WriteAsync(AuthorisationDecision decision, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InvalidOperationException("Audit unavailable."));
    }

    private sealed class RecordingStore : IGoalWorkStore
    {
        public GoalSubmissionRecord? Submission { get; private set; }
        public Guid? RequestedExecutionId { get; private set; }
        public ValueTask<GoalWorkItem> SubmitAsync(GoalSubmissionRecord submission, CancellationToken cancellationToken = default)
        {
            Submission = submission;
            return ValueTask.FromResult(new GoalWorkItem(
                Guid.NewGuid(), submission.TenantId, submission.ExecutionId, submission.OperationId, submission.GoalId,
                submission.TaskId, submission.SubjectId, submission.ActorId, submission.ContentSha256,
                submission.SubmittedAt, GoalWorkStatus.Pending, 0, null, null, null, null));
        }

        public ValueTask<GoalWorkItem?> ClaimNextAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<GoalWorkItem?> GetAsync(Guid tenantId, Guid workId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> MarkDispatchStartedAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> CompleteAsync(Guid workId, Guid leaseToken, string responseSha256, ProtectedGoalResponse response, string providerId, string modelId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<StoredGoalResponse?> GetResponseAsync(Guid tenantId, Guid executionId, string subjectId, CancellationToken cancellationToken = default)
        {
            RequestedExecutionId = executionId;
            return ValueTask.FromResult<StoredGoalResponse?>(null);
        }
        public ValueTask<bool> FailAsync(Guid workId, Guid leaseToken, string errorCode, bool uncertain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> ReleaseBeforeDispatchAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
