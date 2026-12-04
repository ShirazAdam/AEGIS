using Aegis.Audit;
using Aegis.DataContext;
using Aegis.DataDiscovery;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orleans;

namespace Aegis.UnitTests;

public sealed class GovernancePlaneTests
{
    [Fact]
    public async Task StaticPolicyEngineResolvesRoleCapabilitiesAndDenyOverridesAllow()
    {
        var permission = new GovernancePermission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool);
        var capability = new CapabilityDefinition("tool.invoke", [permission]);
        var role = new GovernanceRole("operator", ["tool.invoke"]);
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(),
            roleIds: ["operator"],
            resourceBoundaries: [Boundary(GovernanceResourceKind.Tool, "tool-a")]));
        var allowRule = new GovernancePolicyRule(
            "allow-tools",
            permission,
            PolicyEffect.Allow,
            "RoleAndCapabilityPermit",
            requiredRoleIds: ["operator"],
            requiredCapabilityIds: ["tool.invoke"]);
        var denyRule = new GovernancePolicyRule(
            "deny-tool-a",
            new GovernancePermission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool, "tool-a"),
            PolicyEffect.Deny,
            "ToolUnderMaintenance");
        var engine = new StaticPolicyEngine(
            [capability],
            [role],
            [
                new GovernancePolicy("allow-policy", [allowRule]),
                new GovernancePolicy("deny-policy", [denyRule])
            ]);

        var evaluation = await engine.EvaluateAsync(new PolicyEvaluationRequest(
            new AuthorisationRequest(
                scope,
                GovernanceActions.InvokeTool,
                Resource(scope.TenantId, GovernanceResourceKind.Tool, "tool-a"))));

        Assert.Equal(PolicyEffect.Deny, evaluation.Effect);
        Assert.Equal("ToolUnderMaintenance", evaluation.ReasonCode);

        var noMatchingAllowEngine = new StaticPolicyEngine(
            [capability],
            [role],
            [
                new GovernancePolicy(
                    "unrelated-policy",
                    [
                        new GovernancePolicyRule(
                            "allow-other-action",
                            new GovernancePermission("tools.inspect", GovernanceResourceKind.Tool),
                            PolicyEffect.Allow,
                            "UnrelatedActionAllowed")
                    ])
            ]);
        var noMatchingAllow = await noMatchingAllowEngine.EvaluateAsync(new PolicyEvaluationRequest(
            new AuthorisationRequest(
                scope,
                GovernanceActions.InvokeTool,
                Resource(scope.TenantId, GovernanceResourceKind.Tool, "tool-a"))));

        Assert.Equal(PolicyEffect.Deny, noMatchingAllow.Effect);
        Assert.Equal("NoMatchingAllowPolicy", noMatchingAllow.ReasonCode);
    }

    [Fact]
    public async Task ExecutionMutationCapabilityIsRestrictedToExecutionEntitiesAndAudited()
    {
        var tenantId = Guid.NewGuid();
        var entityId = Guid.NewGuid();
        var resourceId = $"{RuntimeEntityKind.Task}:{entityId:D}";
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(tenantId),
            permissions: [Permission(GovernanceActions.ManageExecution, GovernanceResourceKind.ExecutionEntity)],
            resourceBoundaries: [Boundary(GovernanceResourceKind.ExecutionEntity, resourceId)]));
        var graph = new InMemoryExecutionGraph();
        var auditStore = new InMemoryAuditEventStore();
        var authorisation = new AuthorisationService(
            AllowPolicyEngine(GovernanceActions.ManageExecution, GovernanceResourceKind.ExecutionEntity),
            new ExecutionGraphAuthorisationAuditSink(graph, auditStore));
        var guard = new CapabilityGuard(authorisation);

        var decision = await guard.AuthoriseAsync(
            scope,
            Capability.ManageExecution,
            Resource(tenantId, GovernanceResourceKind.ExecutionEntity, resourceId));

        Assert.True(decision.IsAllowed);
        Assert.Single(await graph.GetNodesAsync(tenantId, ExecutionNodeType.PolicyDecision));
        await Assert.ThrowsAsync<ArgumentException>(() => guard.AuthoriseAsync(
            scope,
            Capability.ManageExecution,
            Resource(tenantId, GovernanceResourceKind.Tool, "reports.read")).AsTask());
    }

    [Fact]
    public async Task OrleansRuntimeAuthorizerAuditsAllowedWorkAndRejectsMissingTrustedScope()
    {
        var tenantId = Guid.NewGuid();
        var entityId = Guid.NewGuid();
        var resourceId = $"{RuntimeEntityKind.Task}:{entityId:D}";
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(tenantId),
            permissions: [Permission(GovernanceActions.ManageExecution, GovernanceResourceKind.ExecutionEntity)],
            resourceBoundaries: [Boundary(GovernanceResourceKind.ExecutionEntity, resourceId)]));
        var auditStore = new InMemoryAuditEventStore();
        var graph = new InMemoryExecutionGraph();
        var service = new AuthorisationService(
            AllowPolicyEngine(GovernanceActions.ManageExecution, GovernanceResourceKind.ExecutionEntity),
            new ExecutionGraphAuthorisationAuditSink(graph, auditStore));
        var executor = new GovernedOperationExecutor(service, auditStore);
        var authorizer = new GovernedRuntimeOperationAuthorizer(
            new FixedExecutionScopeAccessor(scope),
            executor);

        var result = await authorizer.ExecuteAsync(
            tenantId,
            scope.ExecutionId,
            RuntimeEntityKind.Task,
            entityId,
            write: true,
            _ => ValueTask.FromResult(42));

        Assert.Equal(42, result);
        var executionEvents = await auditStore.GetExecutionEventsAsync(tenantId, scope.ExecutionId);
        Assert.Collection(
            executionEvents.Where(auditEvent => auditEvent.Name == "GovernedOperation"),
            auditEvent => Assert.Equal(AuditEventPhase.Started, auditEvent.Phase),
            auditEvent => Assert.Equal(AuditEventPhase.Completed, auditEvent.Phase));

        var missingScopeAuthorizer = new GovernedRuntimeOperationAuthorizer(
            new MissingExecutionScopeAccessor(),
            executor);
        var operationCalled = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => missingScopeAuthorizer.ExecuteAsync(
            tenantId,
            scope.ExecutionId,
            RuntimeEntityKind.Task,
            entityId,
            write: true,
            _ =>
            {
                operationCalled = true;
                return ValueTask.FromResult(true);
            }).AsTask());
        Assert.False(operationCalled);
    }

    [Fact]
    public async Task AuthorisationAuditsBothPermitsAndBoundaryDenialsInTheExecutionGraph()
    {
        var tenantId = Guid.NewGuid();
        const string toolId = "tool-a";
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(tenantId),
            permissions: [Permission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool)],
            resourceBoundaries: [Boundary(GovernanceResourceKind.Tool, toolId)]));
        var graph = new InMemoryExecutionGraph();
        var invocation = ExecutionNode.Create(tenantId, ExecutionNodeType.ToolInvocation, "tool-a");
        await graph.AddNodeAsync(invocation);
        var service = new AuthorisationService(
            AllowPolicyEngine(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool),
            new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore()));
        var toolAuthorisation = new OperationAuthorisation(service);

        var allowed = await toolAuthorisation.AuthoriseAsync(scope, toolId, invocation.Id);
        var denied = await toolAuthorisation.AuthoriseAsync(scope, "tool-outside-scope", invocation.Id);
        var crossTenant = await service.AuthoriseAsync(new AuthorisationRequest(
            scope,
            GovernanceActions.InvokeTool,
            Resource(Guid.NewGuid(), GovernanceResourceKind.Tool, toolId),
            invocation.Id));

        Assert.True(allowed.IsAllowed);
        Assert.False(denied.IsAllowed);
        Assert.False(crossTenant.IsAllowed);
        Assert.Equal("TenantBoundaryDenied", crossTenant.ReasonCode);
        var policyNodes = await graph.GetNodesAsync(tenantId, ExecutionNodeType.PolicyDecision);
        Assert.Collection(policyNodes, _ => { }, _ => { }, _ => { });
        Assert.True(bool.Parse(policyNodes.Single(node =>
            node.Attributes["authorisationDecisionId"] == allowed.Id.ToString("D")).Attributes["allowed"]));
        var governed = await graph.GetRelationshipsAsync(
            tenantId,
            invocation.Id,
            ExecutionGraphDirection.Outgoing,
            ExecutionRelationshipType.GovernedBy);
        Assert.Collection(governed, _ => { }, _ => { }, _ => { });
        Assert.Equal(allowed.Id.ToString("D"), policyNodes.Single(node =>
            bool.Parse(node.Attributes["allowed"])).Attributes["authorisationDecisionId"]);
    }

    [Fact]
    public async Task GovernedExecutorChecksToolsDataAgentsModelsAndMcpBeforeCallingOperations()
    {
        var tenantId = Guid.NewGuid();
        var targets = new Dictionary<GovernanceResourceKind, string>
        {
            [GovernanceResourceKind.Tool] = "tool-a",
            [GovernanceResourceKind.DataAsset] = "asset-a",
            [GovernanceResourceKind.Agent] = "agent-a",
            [GovernanceResourceKind.Model] = "model-a",
            [GovernanceResourceKind.McpServer] = "mcp-a"
        };
        var actions = new Dictionary<GovernanceResourceKind, string>
        {
            [GovernanceResourceKind.Tool] = GovernanceActions.InvokeTool,
            [GovernanceResourceKind.DataAsset] = GovernanceActions.AccessData,
            [GovernanceResourceKind.Agent] = GovernanceActions.InvokeAgent,
            [GovernanceResourceKind.Model] = GovernanceActions.SelectModel,
            [GovernanceResourceKind.McpServer] = GovernanceActions.UseMcpServer
        };
        var permissions = actions.Select(pair => Permission(pair.Value, pair.Key)).ToArray();
        var boundaries = targets.Select(pair => Boundary(pair.Key, pair.Value)).ToArray();
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(tenantId),
            permissions: permissions,
            resourceBoundaries: boundaries));
        var engine = new StaticPolicyEngine(
            [],
            [],
            actions.Select(pair => new GovernancePolicy(
                $"policy-{pair.Key}",
                [
                    new GovernancePolicyRule(
                        $"allow-{pair.Key}",
                        Permission(pair.Value, pair.Key),
                        PolicyEffect.Allow,
                        "OperationAllowed")
                ])));
        var graph = new InMemoryExecutionGraph();
        var operationAuditStore = new InMemoryAuditEventStore();
        var executor = new GovernedOperationExecutor(
            new AuthorisationService(engine, new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore())),
            operationAuditStore);
        var calls = 0;
        ValueTask<string> Invoke(CancellationToken _) { calls++; return ValueTask.FromResult("invoked"); }

        Assert.Equal("invoked", await executor.ExecuteToolAsync(scope, targets[GovernanceResourceKind.Tool], Invoke));
        Assert.Equal("invoked", await executor.ExecuteDataAsync(
            scope,
            Resource(tenantId, GovernanceResourceKind.DataAsset, targets[GovernanceResourceKind.DataAsset]),
            Invoke));
        Assert.Equal("invoked", await executor.ExecuteAgentAsync(scope, targets[GovernanceResourceKind.Agent], Invoke));
        Assert.Equal("invoked", await executor.ExecuteModelSelectionAsync(scope, targets[GovernanceResourceKind.Model], Invoke));
        Assert.Equal("invoked", await executor.ExecuteMcpServerAsync(scope, targets[GovernanceResourceKind.McpServer], Invoke));

        await Assert.ThrowsAsync<AuthorisationDeniedException>(async () =>
            await executor.ExecuteToolAsync(scope, "tool-b", Invoke));

        Assert.Equal(5, calls);
        Assert.Equal(6, (await graph.GetNodesAsync(tenantId, ExecutionNodeType.PolicyDecision)).Count);
        var replay = await new ExecutionReplayService(operationAuditStore)
            .ReplayAsync(scope.TenantId, scope.ExecutionId);
        Assert.True(replay.IntegrityVerified);
        Assert.Equal(5, replay.Operations.Count);
        Assert.All(replay.Operations, operation => Assert.True(operation.IsComplete));
    }

    [Fact]
    public async Task CapabilityGuardRejectsAnInvalidResourceKindWithoutCallingTheOperation()
    {
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(Identity()));
        var graph = new InMemoryExecutionGraph();
        var executor = new GovernedOperationExecutor(
            new AuthorisationService(AllowPolicyEngine(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool),
                new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore())),
            new InMemoryAuditEventStore());
        var invoked = false;

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await executor.ExecuteCapabilityAsync(
                scope,
                Capability.InvokeTool,
                Resource(scope.TenantId, GovernanceResourceKind.DataAsset, "asset-a"),
                _ =>
                {
                    invoked = true;
                    return ValueTask.FromResult(true);
                }));

        Assert.False(invoked);
        Assert.Empty(await graph.GetNodesAsync(scope.TenantId, ExecutionNodeType.PolicyDecision));
    }

    [Fact]
    public async Task MissingPermissionIsAuditedAndPreventsToolExecution()
    {
        var tenantId = Guid.NewGuid();
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(tenantId),
            resourceBoundaries: [Boundary(GovernanceResourceKind.Tool, "tool-a")]));
        var graph = new InMemoryExecutionGraph();
        var executor = new GovernedOperationExecutor(
            new AuthorisationService(
                AllowPolicyEngine(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool),
                new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore())),
            new InMemoryAuditEventStore());
        var invoked = false;

        var denied = await Assert.ThrowsAsync<AuthorisationDeniedException>(async () =>
            await executor.ExecuteToolAsync(scope, "tool-a", _ =>
            {
                invoked = true;
                return ValueTask.FromResult(true);
            }));

        Assert.False(invoked);
        Assert.Equal("PermissionNotGranted", denied.Decision.ReasonCode);
        var audit = Assert.Single(await graph.GetNodesAsync(tenantId, ExecutionNodeType.PolicyDecision));
        Assert.Equal("False", audit.Attributes["allowed"]);
    }

    [Fact]
    public async Task AuditFailureBlocksAnOtherwisePermittedOperation()
    {
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(),
            permissions: [Permission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool)],
            resourceBoundaries: [Boundary(GovernanceResourceKind.Tool, "tool-a")]));
        var service = new AuthorisationService(
            AllowPolicyEngine(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool),
            new FailingAuditSink());
        var executor = new GovernedOperationExecutor(service, new InMemoryAuditEventStore());
        var invoked = false;

        await Assert.ThrowsAsync<AuthorisationAuditException>(async () =>
            await executor.ExecuteToolAsync(scope, "tool-a", _ =>
            {
                invoked = true;
                return ValueTask.FromResult(true);
            }));

        Assert.False(invoked);
    }

    [Fact]
    public async Task OperationAuditFailureBlocksTheGovernedDelegate()
    {
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(),
            permissions: [Permission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool)],
            resourceBoundaries: [Boundary(GovernanceResourceKind.Tool, "tool-a")]));
        var graph = new InMemoryExecutionGraph();
        var service = new AuthorisationService(
            AllowPolicyEngine(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool),
            new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore()));
        var executor = new GovernedOperationExecutor(service, new FailingAuditEventStore());
        var invoked = false;

        await Assert.ThrowsAsync<IOException>(async () =>
            await executor.ExecuteToolAsync(scope, "tool-a", _ =>
            {
                invoked = true;
                return ValueTask.FromResult(true);
            }));

        Assert.False(invoked);
    }

    [Fact]
    public async Task TerminalAuditFailureIsSurfacedAfterTheDelegateHasRun()
    {
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(),
            permissions: [Permission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool)],
            resourceBoundaries: [Boundary(GovernanceResourceKind.Tool, "tool-a")]));
        var graph = new InMemoryExecutionGraph();
        var eventStore = new FailingCompletionAuditEventStore();
        var service = new AuthorisationService(
            AllowPolicyEngine(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool),
            new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore()));
        var executor = new GovernedOperationExecutor(service, eventStore);
        var invoked = false;

        await Assert.ThrowsAsync<IOException>(async () =>
            await executor.ExecuteToolAsync(scope, "tool-a", _ =>
            {
                invoked = true;
                return ValueTask.FromResult(true);
            }));

        Assert.True(invoked);
        var events = await eventStore.GetExecutionEventsAsync(scope.TenantId, scope.ExecutionId);
        Assert.Equal(
            [AuditEventPhase.Started, AuditEventPhase.Failed],
            events.Select(auditEvent => auditEvent.Phase));
    }

    [Fact]
    public async Task PolicyEngineFailureIsDeniedAndAuditedWithoutInvokingOperation()
    {
        var tenantId = Guid.NewGuid();
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(tenantId),
            permissions: [Permission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool)],
            resourceBoundaries: [Boundary(GovernanceResourceKind.Tool, "tool-a")]));
        var graph = new InMemoryExecutionGraph();
        var executor = new GovernedOperationExecutor(
            new AuthorisationService(new FailingPolicyEngine(), new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore())),
            new InMemoryAuditEventStore());
        var invoked = false;

        var exception = await Assert.ThrowsAsync<AuthorisationDeniedException>(async () =>
            await executor.ExecuteToolAsync(scope, "tool-a", _ =>
            {
                invoked = true;
                return ValueTask.FromResult(true);
            }));

        Assert.False(invoked);
        Assert.Equal("PolicyEvaluationFailed", exception.Decision.ReasonCode);
        var eventNode = Assert.Single(await graph.GetNodesAsync(tenantId, ExecutionNodeType.PolicyDecision));
        Assert.Equal("False", eventNode.Attributes["allowed"]);
    }

    [Fact]
    public async Task DataContextUsesGovernanceForAssetAndFieldAuthorisation()
    {
        var tenantId = Guid.NewGuid();
        const string subjectId = "user-a";
        var source = new DataSourceReference("sql", "source-a", DataSourceKind.SqlServer);
        var assetId = Guid.NewGuid();
        var publicField = new DataField(
            tenantId,
            assetId,
            Guid.NewGuid(),
            "name",
            "nvarchar",
            DataClassification.Public,
            DataProvenance(source));
        var restrictedField = new DataField(
            tenantId,
            assetId,
            Guid.NewGuid(),
            "secret",
            "nvarchar",
            DataClassification.Confidential,
            DataProvenance(source));
        var asset = new DataAsset(
            tenantId,
            assetId,
            source,
            "Customer",
            DataClassification.Internal,
            DataDiscoveryStatus.Complete,
            DataProvenance(source),
            [publicField, restrictedField]);
        var grant = new ExecutionScopeGrant(
            Identity(tenantId, subjectId),
            permissions:
            [
                Permission(GovernanceActions.GenerateDataContext, GovernanceResourceKind.DataAsset),
                Permission(GovernanceActions.ReadDataField, GovernanceResourceKind.DataField)
            ],
            resourceBoundaries:
            [
                Boundary(GovernanceResourceKind.DataAsset, assetId.ToString("D")),
                Boundary(GovernanceResourceKind.DataField, $"{assetId:D}/{publicField.Id:D}"),
                Boundary(GovernanceResourceKind.DataField, $"{assetId:D}/{restrictedField.Id:D}"),
                Boundary(GovernanceResourceKind.Agent, "context-agent")
            ],
            maximumAgentDelegationDepth: 1,
            maximumDataClassification: DataClassification.Internal);
        var scopeManager = ScopeManagerFor(grant);
        var parentScope = await scopeManager.ResolveAsync(tenantId, subjectId);
        var delegatedScope = scopeManager.CreateAgentScope(
            parentScope,
            new AgentScopeDelegationRequest(
                "context-agent",
                permissions:
                [
                    Permission(GovernanceActions.GenerateDataContext, GovernanceResourceKind.DataAsset),
                    Permission(GovernanceActions.ReadDataField, GovernanceResourceKind.DataField)
                ],
                resourceBoundaries:
                [
                    Boundary(GovernanceResourceKind.DataAsset, assetId.ToString("D")),
                    Boundary(GovernanceResourceKind.DataField, $"{assetId:D}/{publicField.Id:D}")
                ],
                maximumDataClassification: DataClassification.Internal));
        Assert.Equal(parentScope.ExecutionId, delegatedScope.ExecutionId);
        var graph = new InMemoryExecutionGraph();
        var engine = new StaticPolicyEngine(
            [],
            [],
            [
                new GovernancePolicy(
                    "data-context",
                    [
                        new GovernancePolicyRule(
                            "asset-context",
                            Permission(GovernanceActions.GenerateDataContext, GovernanceResourceKind.DataAsset),
                            PolicyEffect.Allow,
                            "AssetContextAllowed",
                            maximumDataClassification: DataClassification.Internal),
                        new GovernancePolicyRule(
                            "field-context",
                            Permission(GovernanceActions.ReadDataField, GovernanceResourceKind.DataField),
                            PolicyEffect.Allow,
                            "FieldContextAllowed",
                            maximumDataClassification: DataClassification.Internal)
                    ])
            ]);
        var dataAuthorisation = new GovernanceDataAuthorisation(
            new FixedExecutionScopeAccessor(delegatedScope),
            new AuthorisationService(engine, new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore())),
            new InMemoryAuditEventStore());
        var catalogue = new InMemoryDataCatalogue();
        await catalogue.UpsertAsync(
            new DataAccessScope(tenantId, subjectId),
            asset);
        var provider = new MetadataDataContextProvider(catalogue, dataAuthorisation);

        var context = await provider.CreateContextAsync(new DataContextRequest(
            new DataAccessScope(tenantId, subjectId),
            [assetId]));

        Assert.Single(Assert.Single(context.Assets).Fields);
        Assert.Equal(publicField.Id, context.Assets[0].Fields[0].Id);
        Assert.Equal(1, context.OmittedFieldCount);
        Assert.False(context.IsComplete);
        Assert.Equal(GovernanceActorKind.Agent, delegatedScope.ActorKind);
        Assert.Equal(4, (await graph.GetNodesAsync(tenantId, ExecutionNodeType.PolicyDecision)).Count);
    }

    [Fact]
    public async Task DataSourceDiscoveryRequiresAndAuditsItsCapability()
    {
        var tenantId = Guid.NewGuid();
        const string subjectId = "user-a";
        var source = new DataSourceReference("sql", "source-a", DataSourceKind.SqlServer);
        var sourceResourceId =
            $"{source.Kind}:{source.ConnectorId.Length}:{source.ConnectorId}:{source.SourceId.Length}:{source.SourceId}";
        var scope = await ResolveScopeAsync(new ExecutionScopeGrant(
            Identity(tenantId, subjectId),
            permissions: [Permission(GovernanceActions.DiscoverData, GovernanceResourceKind.DataSource)],
            resourceBoundaries: [Boundary(GovernanceResourceKind.DataSource, sourceResourceId)]));
        var graph = new InMemoryExecutionGraph();
        var dataAuditStore = new InMemoryAuditEventStore();
        var dataAuthorisation = new GovernanceDataAuthorisation(
            new FixedExecutionScopeAccessor(scope),
            new AuthorisationService(
                AllowPolicyEngine(GovernanceActions.DiscoverData, GovernanceResourceKind.DataSource),
                new ExecutionGraphAuthorisationAuditSink(graph, new InMemoryAuditEventStore())),
            dataAuditStore);

        var decision = await dataAuthorisation.AuthoriseAsync(new DataAuthorisationRequest(
            new DataAccessScope(tenantId, subjectId),
            DataAccessOperation.Discover,
            sources: [source]));

        Assert.True(decision.IsAllowed);
        Assert.Contains(source, decision.AllowedSources);
        var accessEvent = Assert.Single(await dataAuditStore.GetExecutionEventsAsync(
            tenantId,
            scope.ExecutionId));
        Assert.Equal(AuditEventKind.DataAccess, accessEvent.Kind);
        Assert.Equal("True", accessEvent.Attributes["allowed"]);
        var audit = Assert.Single(await graph.GetNodesAsync(tenantId, ExecutionNodeType.PolicyDecision));
        Assert.Equal(GovernanceActions.DiscoverData, audit.Attributes["action"]);
    }

    [Fact]
    public async Task AgentScopeCannotBeExpandedBeyondParentGrantsOrAgentBoundary()
    {
        var tenantId = Guid.NewGuid();
        var dataPermission = Permission(GovernanceActions.AccessData, GovernanceResourceKind.DataAsset);
        var parentGrant = new ExecutionScopeGrant(
            Identity(tenantId),
            roleIds: ["operator"],
            capabilityIds: ["read-data"],
            permissions: [dataPermission],
            resourceBoundaries:
            [
                Boundary(GovernanceResourceKind.Agent, "agent-child"),
                Boundary(GovernanceResourceKind.DataAsset, "asset-a")
            ],
            maximumAgentDelegationDepth: 1,
            maximumDataClassification: DataClassification.Internal);
        var scopeManager = ScopeManagerFor(parentGrant);
        var parent = await scopeManager.ResolveAsync(tenantId, parentGrant.Identity.SubjectId);
        var agentIdentity = new AgentIdentity(tenantId, parent.SubjectId, "agent-child");
        var delegation = new AgentScopeDelegationRequest(
            "agent-child",
            roleIds: ["operator"],
            capabilityIds: ["read-data"],
            permissions: [dataPermission],
            resourceBoundaries: [Boundary(GovernanceResourceKind.DataAsset, "asset-a")],
            maximumDataClassification: DataClassification.Public);
        var child = scopeManager.CreateAgentScope(
            parent,
            agentIdentity,
            delegation);

        Assert.Equal(parent.Id, child.ParentScopeId);
        Assert.Equal(tenantId, child.TenantId);
        Assert.Equal(GovernanceActorKind.Agent, child.ActorKind);
        Assert.Equal(agentIdentity.AgentId, child.ActorId);
        Assert.Throws<InvalidOperationException>(() => scopeManager.CreateAgentScope(
            parent,
            new AgentIdentity(Guid.NewGuid(), parent.SubjectId, "agent-child"),
            delegation));
        Assert.Throws<InvalidOperationException>(() => scopeManager.CreateAgentScope(
            parent,
            new AgentScopeDelegationRequest(
                "agent-child",
                capabilityIds: ["admin"],
                resourceBoundaries: [Boundary(GovernanceResourceKind.DataAsset, "asset-a")])));
        Assert.Throws<InvalidOperationException>(() => scopeManager.CreateAgentScope(
            child,
            new AgentScopeDelegationRequest("agent-grandchild")));
    }

    [Fact]
    public async Task ScopeManagerDoesNotResolveCallerSuppliedSubjectAsTrustedIdentity()
    {
        var trustedIdentity = Identity(subjectId: "trusted-user");
        var grant = new ExecutionScopeGrant(trustedIdentity);
        var manager = new ScopeManager(
            new FixedIdentityAccessor(trustedIdentity),
            new FixedGrantResolver(grant));

        var scope = await manager.ResolveAsync(trustedIdentity.TenantId, "different-user");

        Assert.False(scope.IsAuthenticated);
        Assert.Equal("different-user", scope.SubjectId);
        Assert.Empty(scope.Permissions);
    }

    private static ExecutionIdentity Identity(Guid? tenantId = null, string subjectId = "user-a") =>
        new(tenantId ?? Guid.NewGuid(), subjectId, GovernanceActorKind.Human, "user-a");

    private static GovernanceResourceBoundary Boundary(GovernanceResourceKind kind, string id) => new(kind, id);

    private static GovernancePermission Permission(string action, GovernanceResourceKind kind) => new(action, kind);

    private static GovernanceResource Resource(Guid tenantId, GovernanceResourceKind kind, string id) =>
        new(tenantId, kind, id);

    private static DataMetadataProvenance DataProvenance(DataSourceReference source) =>
        new(source, DataMetadataMethod.NativeSchema, DateTimeOffset.UtcNow, 1);

    private static ScopeManager ScopeManagerFor(ExecutionScopeGrant grant) =>
        new(new FixedIdentityAccessor(grant.Identity), new FixedGrantResolver(grant));

    private static async ValueTask<ExecutionScope> ResolveScopeAsync(ExecutionScopeGrant grant) =>
        await ScopeManagerFor(grant).ResolveAsync(
            grant.Identity.TenantId,
            grant.Identity.SubjectId);

    private static StaticPolicyEngine AllowPolicyEngine(string action, GovernanceResourceKind kind) =>
        new(
            [],
            [],
            [
                new GovernancePolicy(
                    "allow-policy",
                    [
                        new GovernancePolicyRule(
                            "allow-resource",
                            Permission(action, kind),
                            PolicyEffect.Allow,
                            "PolicyAllowed")
                    ])
            ]);

    private sealed class FixedGrantResolver(ExecutionScopeGrant grant) : IExecutionScopeGrantResolver
    {
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(
            ExecutionIdentity identity,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ExecutionScopeGrant?>(
                grant.Identity == identity
                    ? grant
                    : null);
        }
    }

    private sealed class FixedIdentityAccessor(ExecutionIdentity identity) : ITrustedExecutionIdentityAccessor
    {
        public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ExecutionIdentity?>(identity);
        }
    }

    private sealed class FixedExecutionScopeAccessor(ExecutionScope scope) : ICurrentExecutionScopeAccessor
    {
        public ValueTask<ExecutionScope?> GetCurrentScopeAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ExecutionScope?>(scope);
        }
    }

    private sealed class FailingAuditSink : IAuthorisationAuditSink
    {
        public ValueTask WriteAsync(
            AuthorisationDecision decision,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Audit storage is unavailable."));
    }

    private sealed class FailingAuditEventStore : IAuditEventStore
    {
        public ValueTask<AuditEvent> AppendAsync(
            AuditEvent auditEvent,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<AuditEvent>(new IOException("Audit storage is unavailable."));

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<AuditEvent>>(Array.Empty<AuditEvent>());
    }

    private sealed class FailingCompletionAuditEventStore : IAuditEventStore
    {
        private readonly InMemoryAuditEventStore _innerStore = new();

        public ValueTask<AuditEvent> AppendAsync(
            AuditEvent auditEvent,
            CancellationToken cancellationToken = default) =>
            auditEvent.Phase == AuditEventPhase.Completed
                ? ValueTask.FromException<AuditEvent>(new IOException("Completion audit storage is unavailable."))
                : _innerStore.AppendAsync(auditEvent, cancellationToken);

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default) =>
            _innerStore.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
    }

    private sealed class FailingPolicyEngine : IPolicyEngine
    {
        public ValueTask<PolicyEvaluationResult> EvaluateAsync(
            PolicyEvaluationRequest request,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<PolicyEvaluationResult>(new InvalidOperationException("Policy store unavailable."));
    }
}
