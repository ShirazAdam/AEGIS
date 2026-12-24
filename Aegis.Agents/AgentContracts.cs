using Aegis.DataContext;
using Aegis.Governance;

namespace Aegis.Agents;

public enum AegisAgentRole
{
    Conversation,
    Planner,
    Domain,
    Sme,
    Validator
}

public sealed record AgentInvocationRequest
{
    public Guid TenantId { get; }
    public Guid ExecutionId { get; }
    public Guid ConversationId { get; }
    public Guid OperationId { get; }
    public string Input { get; }
    public DataContextRequest? ContextRequest { get; }
    public LocalComputeDevice? PreferredDevice { get; init; }

    public AgentInvocationRequest(
        Guid tenantId,
        Guid executionId,
        Guid conversationId,
        string input,
        DataContextRequest? contextRequest = null,
        Guid? operationId = null)
    {
        if (tenantId == Guid.Empty || executionId == Guid.Empty || conversationId == Guid.Empty ||
            operationId == Guid.Empty)
        {
            throw new ArgumentException("Agent invocations require tenant, execution, conversation and operation identifiers.");
        }

        if (string.IsNullOrWhiteSpace(input) || input.Length > 32_768)
        {
            throw new ArgumentException("Agent input must contain between 1 and 32768 characters.", nameof(input));
        }

        TenantId = tenantId;
        ExecutionId = executionId;
        ConversationId = conversationId;
        OperationId = operationId ?? Guid.NewGuid();
        Input = input;
        ContextRequest = contextRequest;
    }
}

public sealed record AgentInvocationResult(
    string AgentId,
    AegisAgentRole Role,
    Guid ConversationId,
    string Output,
    DateTimeOffset CompletedAt);

public interface IAegisAgent
{
    string AgentId { get; }
    AegisAgentRole Role { get; }

    ValueTask<AgentInvocationResult> InvokeAsync(
        AgentInvocationRequest request,
        CancellationToken cancellationToken = default);
}

public interface IReasoningAgent : IAegisAgent
{
}

public interface ICurrentAgentIdentityAccessor
{
    ValueTask<AgentIdentity?> GetCurrentAgentIdentityAsync(
        CancellationToken cancellationToken = default);
}
