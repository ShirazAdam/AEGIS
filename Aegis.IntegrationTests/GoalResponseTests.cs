using System.Security.Cryptography;
using System.Text;
using Aegis.Api;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orchestration;
using Microsoft.Extensions.Configuration;

namespace Aegis.IntegrationTests;

public sealed class GoalResponseTests
{
    [Fact]
    public void ResponseEncryptionBindsTenantExecutionAndWorkAndRejectsTampering()
    {
        var protector = CreateProtector();
        var tenant = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var work = Guid.NewGuid();
        var envelope = protector.Protect(tenant, execution, work, "private response");
        Assert.DoesNotContain("private response", envelope.Ciphertext);
        Assert.Equal("private response", protector.Unprotect(tenant, execution, work, envelope));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(Guid.NewGuid(), execution, work, envelope));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(tenant, Guid.NewGuid(), work, envelope));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(tenant, execution, Guid.NewGuid(), envelope));
        var ciphertext = Convert.FromBase64String(envelope.Ciphertext);
        ciphertext[0] ^= 1;
        var altered = envelope with { Ciphertext = Convert.ToBase64String(ciphertext) };
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(tenant, execution, work, altered));
    }

    [Fact]
    public void RetainedPreviousKeyDecryptsExistingEnvelopeWhileProtectUsesOnlyActiveKey()
    {
        var oldKey = Convert.ToBase64String(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        var activeKey = Convert.ToBase64String(Enumerable.Range(32, 32).Select(value => (byte)value).ToArray());
        var oldProtector = CreateProtector("old-key", oldKey);
        var activeOnlyProtector = CreateProtector("active-key", activeKey);
        var rotatingProtector = CreateProtector(
            "active-key",
            activeKey,
            ("old-key", oldKey));
        var tenant = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var work = Guid.NewGuid();
        var oldEnvelope = oldProtector.Protect(tenant, execution, work, "response from old key");

        var newEnvelope = rotatingProtector.Protect(tenant, execution, work, "response from active key");

        Assert.Equal("old-key", oldEnvelope.KeyId);
        Assert.Equal("active-key", newEnvelope.KeyId);
        Assert.Equal("response from old key", rotatingProtector.Unprotect(tenant, execution, work, oldEnvelope));
        Assert.Equal("response from active key", activeOnlyProtector.Unprotect(tenant, execution, work, newEnvelope));
        Assert.ThrowsAny<CryptographicException>(() =>
            rotatingProtector.Unprotect(tenant, execution, work, oldEnvelope with { KeyId = "retired-key" }));
    }

    [Fact]
    public void PreviousKeyConfigurationRejectsInvalidIdentifiersAndKeys()
    {
        var invalidId = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:GoalResponses:KeyId"] = "active-key",
            ["Aegis:GoalResponses:Key"] = Convert.ToBase64String(new byte[32]),
            ["Aegis:GoalResponses:PreviousKeys:0:KeyId"] = "invalid key id",
            ["Aegis:GoalResponses:PreviousKeys:0:Key"] = Convert.ToBase64String(new byte[32])
        }).Build();
        var invalidKey = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:GoalResponses:KeyId"] = "active-key",
            ["Aegis:GoalResponses:Key"] = Convert.ToBase64String(new byte[32]),
            ["Aegis:GoalResponses:PreviousKeys:0:KeyId"] = "old-key",
            ["Aegis:GoalResponses:PreviousKeys:0:Key"] = Convert.ToBase64String(new byte[16])
        }).Build();
        var invalidBase64 = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:GoalResponses:KeyId"] = "active-key",
            ["Aegis:GoalResponses:Key"] = Convert.ToBase64String(new byte[32]),
            ["Aegis:GoalResponses:PreviousKeys:0:KeyId"] = "old-key",
            ["Aegis:GoalResponses:PreviousKeys:0:Key"] = "not-base64"
        }).Build();
        var duplicateId = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:GoalResponses:KeyId"] = "active-key",
            ["Aegis:GoalResponses:Key"] = Convert.ToBase64String(new byte[32]),
            ["Aegis:GoalResponses:PreviousKeys:0:KeyId"] = "active-key",
            ["Aegis:GoalResponses:PreviousKeys:0:Key"] = Convert.ToBase64String(new byte[32])
        }).Build();

        Assert.Throws<InvalidOperationException>(() => new GoalResponseProtector(invalidId));
        Assert.Throws<InvalidOperationException>(() => new GoalResponseProtector(invalidKey));
        Assert.Throws<InvalidOperationException>(() => new GoalResponseProtector(invalidBase64));
        Assert.Throws<InvalidOperationException>(() => new GoalResponseProtector(duplicateId));
    }

    [Fact]
    public async Task RetrievalRequiresGrantAndSubjectAndAuditsBeforeReturningContent()
    {
        var fixture = await CreateFixture(allow: true);
        using var scope = fixture.Context.Enter(fixture.Scope);
        var service = new GoalResponseService(fixture.Context, fixture.Executor, fixture.Store, fixture.Protector);
        Assert.Equal("private response", await service.GetAsync(fixture.Execution));
        Assert.Equal(fixture.Subject, fixture.Store.Subject);
        Assert.Equal(fixture.Tenant, fixture.Store.Tenant);
        var events = await fixture.Audit.GetExecutionEventsAsync(fixture.Tenant, fixture.Execution);
        Assert.NotEmpty(events);
        Assert.DoesNotContain(events, item => item.Attributes.Values.Contains("private response"));

        var denied = await CreateFixture(allow: false);
        using var deniedScope = denied.Context.Enter(denied.Scope);
        await Assert.ThrowsAsync<AuthorisationDeniedException>(async () =>
            await new GoalResponseService(denied.Context, denied.Executor, denied.Store, denied.Protector)
                .GetAsync(denied.Execution));
        Assert.Null(denied.Store.Subject);
        Assert.NotEmpty(await denied.Audit.GetExecutionEventsAsync(denied.Tenant, denied.Execution));
    }

    [Fact]
    public async Task AuditFailurePreventsResponseRead()
    {
        var fixture = await CreateFixture(allow: true);
        using var scope = fixture.Context.Enter(fixture.Scope);
        var permission = new GovernancePermission(GovernanceActions.AccessData,
            GovernanceResourceKind.ExecutionEntity, "goal.response");
        var engine = new StaticPolicyEngine([], [], [new GovernancePolicy("allow", [
            new GovernancePolicyRule("allow", permission, PolicyEffect.Allow, "Allowed")])]);
        var executor = new GovernedOperationExecutor(
            new AuthorisationService(engine, new FailingAuditSink()), fixture.Audit);
        await Assert.ThrowsAsync<AuthorisationAuditException>(async () =>
            await new GoalResponseService(fixture.Context, executor, fixture.Store, fixture.Protector)
                .GetAsync(fixture.Execution));
        Assert.Null(fixture.Store.Subject);
    }

    private static GoalResponseProtector CreateProtector(
        string keyId = "test-key",
        string? key = null,
        params (string KeyId, string Key)[] previousKeys)
    {
        var values = new Dictionary<string, string?>
        {
            ["Aegis:GoalResponses:KeyId"] = keyId,
            ["Aegis:GoalResponses:Key"] = key ?? Convert.ToBase64String(new byte[32])
        };
        for (var index = 0; index < previousKeys.Length; index++)
        {
            values[$"Aegis:GoalResponses:PreviousKeys:{index}:KeyId"] = previousKeys[index].KeyId;
            values[$"Aegis:GoalResponses:PreviousKeys:{index}:Key"] = previousKeys[index].Key;
        }

        return new GoalResponseProtector(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private static async Task<Fixture> CreateFixture(bool allow)
    {
        var tenant = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var work = Guid.NewGuid();
        const string subject = "alice";
        var identity = new ExecutionIdentity(tenant, subject, GovernanceActorKind.Human, subject);
        var permission = new GovernancePermission(GovernanceActions.AccessData,
            GovernanceResourceKind.ExecutionEntity, "goal.response");
        var grant = new ExecutionScopeGrant(identity, permissions: allow ? [permission] : [],
            resourceBoundaries: [new GovernanceResourceBoundary(GovernanceResourceKind.ExecutionEntity, "goal.response")]);
        var scope = await new ScopeManager(new IdentityAccessor(identity), new GrantResolver(grant))
            .ResolveForExecutionAsync(tenant, subject, execution);
        var context = new ExecutionScopeContext();
        var audit = new InMemoryAuditEventStore();
        var engine = new StaticPolicyEngine([], [], [new GovernancePolicy("allow", [
            new GovernancePolicyRule("allow", permission, PolicyEffect.Allow, "Allowed")])]);
        var executor = new GovernedOperationExecutor(
            new AuthorisationService(engine, new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), audit)),
            audit);
        var protector = CreateProtector();
        var response = protector.Protect(tenant, execution, work, "private response");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("private response")));
        return new Fixture(tenant, execution, subject, scope, context, executor, audit, protector,
            new ResponseStore(new StoredGoalResponse(work, execution, hash, response)));
    }

    private sealed record Fixture(Guid Tenant, Guid Execution, string Subject, ExecutionScope Scope, ExecutionScopeContext Context,
        GovernedOperationExecutor Executor, InMemoryAuditEventStore Audit, GoalResponseProtector Protector, ResponseStore Store);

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

    private sealed class ResponseStore(StoredGoalResponse response) : IGoalWorkStore
    {
        public string? Subject { get; private set; }
        public Guid Tenant { get; private set; }
        public ValueTask<StoredGoalResponse?> GetResponseAsync(Guid tenantId, Guid executionId, string subjectId, CancellationToken cancellationToken = default)
        {
            Subject = subjectId;
            Tenant = tenantId;
            return ValueTask.FromResult<StoredGoalResponse?>(response);
        }

        public ValueTask<GoalWorkItem> SubmitAsync(GoalSubmissionRecord submission, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<GoalWorkItem?> ClaimNextAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<GoalWorkItem?> GetAsync(Guid tenantId, Guid workId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> MarkDispatchStartedAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> CompleteAsync(Guid workId, Guid leaseToken, string responseSha256, ProtectedGoalResponse response, string providerId, string modelId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> FailAsync(Guid workId, Guid leaseToken, string errorCode, bool uncertain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> ReleaseBeforeDispatchAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FailingAuditSink : IAuthorisationAuditSink
    {
        public ValueTask WriteAsync(AuthorisationDecision decision, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InvalidOperationException("Audit unavailable."));
    }
}
