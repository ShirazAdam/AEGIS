using System.Collections.Frozen;
using System.Text.Json;
using Aegis.DataContext;

namespace Aegis.Agents;

public enum ProviderExecutionOutcome
{
    Completed,
    Rejected,
    Failed,
    Uncertain
}

public enum ProviderCostKnowledge
{
    Unknown,
    Estimated,
    Reported
}

public enum ProviderCostReporting
{
    None,
    Estimated,
    Reported,
    EstimatedOrReported
}

public sealed record ProviderUsage
{
    public long? InputTokens { get; }
    public long? OutputTokens { get; }

    public ProviderUsage(long? inputTokens = null, long? outputTokens = null)
    {
        if (inputTokens < 0 || outputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputTokens), "Token counts must not be negative.");
        }

        InputTokens = inputTokens;
        OutputTokens = outputTokens;
    }
}

public sealed record ProviderCost
{
    public ProviderCostKnowledge Knowledge { get; }
    public decimal? Amount { get; }
    public string? Currency { get; }

    public ProviderCost(
        ProviderCostKnowledge knowledge,
        decimal? amount = null,
        string? currency = null)
    {
        if (!Enum.IsDefined(knowledge))
        {
            throw new ArgumentOutOfRangeException(nameof(knowledge));
        }

        if (knowledge == ProviderCostKnowledge.Unknown)
        {
            if (amount is not null || currency is not null)
            {
                throw new ArgumentException("Unknown costs cannot include an amount or currency.");
            }
        }
        else
        {
            if (amount is null or < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(amount), "Known costs require a non-negative amount.");
            }

            if (currency is null ||
                currency.Length != 3 ||
                currency.Any(character => character is < 'A' or > 'Z'))
            {
                throw new ArgumentException("Known costs require an uppercase three-letter currency code.", nameof(currency));
            }
        }

        Knowledge = knowledge;
        Amount = amount;
        Currency = currency;
    }

    public static ProviderCost Unknown { get; } = new(ProviderCostKnowledge.Unknown);
}

public sealed record ProviderCapabilities
{
    public string ProviderId { get; }
    public IReadOnlySet<string> ModelIds { get; }
    public bool SupportsIdempotency { get; }
    public bool ReportsUsage { get; }
    public ProviderCostReporting CostReporting { get; }

    public ProviderCapabilities(
        string providerId,
        IEnumerable<string> modelIds,
        bool supportsIdempotency,
        bool reportsUsage,
        ProviderCostReporting costReporting)
    {
        ProviderValidation.Identifier(providerId, nameof(providerId), 64);
        ArgumentNullException.ThrowIfNull(modelIds);
        if (!Enum.IsDefined(costReporting))
        {
            throw new ArgumentOutOfRangeException(nameof(costReporting));
        }

        var models = modelIds
            .Select(modelId => ProviderValidation.Identifier(modelId, nameof(modelIds), 191, allowSlash: true))
            .ToHashSet(StringComparer.Ordinal);
        if (models.Count == 0)
        {
            throw new ArgumentException("A provider must advertise at least one supported model.", nameof(modelIds));
        }

        ProviderId = providerId;
        ModelIds = models.ToFrozenSet(StringComparer.Ordinal);
        SupportsIdempotency = supportsIdempotency;
        ReportsUsage = reportsUsage;
        CostReporting = costReporting;
    }

    public bool SupportsCostKnowledge(ProviderCostKnowledge knowledge) =>
        knowledge switch
        {
            ProviderCostKnowledge.Unknown => true,
            ProviderCostKnowledge.Estimated => CostReporting is
                ProviderCostReporting.Estimated or ProviderCostReporting.EstimatedOrReported,
            ProviderCostKnowledge.Reported => CostReporting is
                ProviderCostReporting.Reported or ProviderCostReporting.EstimatedOrReported,
            _ => false
        };
}

public enum ProviderTurnRole
{
    User,
    Assistant
}

public sealed record ProviderHistoryTurn(ProviderTurnRole Role, string Text)
{
    public override string ToString() => Role.ToString();
}

public sealed record ProviderExecutionRequest
{
    public Guid TenantId { get; }
    public Guid ExecutionId { get; }
    public Guid OperationId { get; }
    public string ProviderId { get; }
    public string ModelId { get; }
    public string AgentId { get; }
    public AegisAgentRole AgentRole { get; }
    public string Instructions { get; }
    public string Input { get; }
    public DataContextDocument? Context { get; }
    public IReadOnlyList<ProviderHistoryTurn> History { get; }
    public bool HistoryOmitted { get; }
    public string SystemText => HistoryOmitted
        ? Instructions + "\nOlder conversation turns were omitted to fit the history allowance."
        : Instructions;

    public ProviderExecutionRequest(
        Guid tenantId,
        Guid executionId,
        Guid operationId,
        string providerId,
        string modelId,
        string agentId,
        AegisAgentRole agentRole,
        string instructions,
        string input,
        DataContextDocument? context = null,
        IEnumerable<ProviderHistoryTurn>? history = null,
        bool historyOmitted = false)
    {
        if (tenantId == Guid.Empty || executionId == Guid.Empty || operationId == Guid.Empty)
        {
            throw new ArgumentException("Provider requests require tenant, execution and operation identifiers.");
        }

        ProviderValidation.Identifier(providerId, nameof(providerId), 64);
        ProviderValidation.Identifier(modelId, nameof(modelId), 191, allowSlash: true);
        ProviderValidation.Identifier(agentId, nameof(agentId), 256);
        if (!Enum.IsDefined(agentRole))
        {
            throw new ArgumentOutOfRangeException(nameof(agentRole));
        }

        if (string.IsNullOrWhiteSpace(instructions) || instructions.Length > 16_384)
        {
            throw new ArgumentException("Provider instructions must contain between 1 and 16384 characters.", nameof(instructions));
        }

        if (string.IsNullOrWhiteSpace(input) || input.Length > 1_048_576)
        {
            throw new ArgumentException("Provider input must contain between 1 and 1048576 characters.", nameof(input));
        }

        if (context is not null &&
            JsonSerializer.SerializeToUtf8Bytes(context).Length > 1_048_576)
        {
            throw new ArgumentException("Provider context metadata exceeds the supported size.", nameof(context));
        }

        TenantId = tenantId;
        ExecutionId = executionId;
        OperationId = operationId;
        ProviderId = providerId;
        ModelId = modelId;
        AgentId = agentId;
        AgentRole = agentRole;
        Instructions = instructions;
        Input = input;
        Context = context;
        History = (history ?? []).ToArray().AsReadOnly();
        if (History.Any(turn => turn?.Text is null || !Enum.IsDefined(turn.Role)))
        {
            throw new ArgumentException("History requires text and a user or assistant role.", nameof(history));
        }

        HistoryOmitted = historyOmitted;
    }

    public override string ToString() => $"Provider request {OperationId:D}";
}

public sealed record ProviderExecutionResponse
{
    public Guid OperationId { get; }
    public string ProviderId { get; }
    public string? ProviderRequestId { get; }
    public ProviderExecutionOutcome Outcome { get; }
    public string? Output { get; }
    public string? ErrorCode { get; }
    public string? StopReason { get; }
    public ProviderUsage? Usage { get; }
    public ProviderCost Cost { get; }

    public ProviderExecutionResponse(
        Guid operationId,
        string providerId,
        ProviderExecutionOutcome outcome,
        ProviderCost cost,
        string? output = null,
        string? errorCode = null,
        ProviderUsage? usage = null,
        string? providerRequestId = null,
        string? stopReason = null)
    {
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An operation identifier is required.", nameof(operationId));
        }

        ProviderValidation.Identifier(providerId, nameof(providerId), 64);
        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        ArgumentNullException.ThrowIfNull(cost);
        if (outcome == ProviderExecutionOutcome.Completed)
        {
            if (output is null || errorCode is not null)
            {
                throw new ArgumentException("Completed responses require output and cannot include an error code.");
            }

            if (output.Length > 4_194_304)
            {
                throw new ArgumentException("Provider output exceeds the supported size.", nameof(output));
            }
        }
        else if (output is not null || errorCode is null)
        {
            throw new ArgumentException("Non-completed responses require an error code and cannot include output.");
        }

        if (errorCode is not null)
        {
            ProviderValidation.Identifier(errorCode, nameof(errorCode), 128);
        }

        if (stopReason is not null)
        {
            ProviderValidation.Identifier(stopReason, nameof(stopReason), 128);
        }

        if (providerRequestId is { Length: > 256 } || providerRequestId?.Any(char.IsControl) == true)
        {
            throw new ArgumentException(
                "Provider request identifiers must be bounded and contain no control characters.",
                nameof(providerRequestId));
        }

        OperationId = operationId;
        ProviderId = providerId;
        ProviderRequestId = providerRequestId;
        Outcome = outcome;
        Output = output;
        ErrorCode = errorCode;
        StopReason = stopReason;
        Usage = usage;
        Cost = cost;
    }
}

public interface IExecutionProvider
{
    string ProviderId { get; }
    ProviderCapabilities Capabilities { get; }

    ValueTask<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request,
        CancellationToken cancellationToken = default);
}

internal static class ProviderValidation
{
    public static string Identifier(
        string value,
        string parameterName,
        int maximumLength,
        bool allowSlash = false)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > maximumLength ||
            value.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '.' or '_' or '-' or ':' ||
                  allowSlash && character == '/')))
        {
            throw new ArgumentException("The identifier is invalid or exceeds its supported length.", parameterName);
        }

        return value;
    }
}
