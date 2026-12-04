namespace Aegis.Models;

public enum ModelFamily
{
    Gpt5,
    Claude,
    Gemini,
    Llama,
    Phi,
    Other
}

public enum RoutingCriterion
{
    Cost,
    Latency,
    ContextWindow,
    ReasoningQuality,
    ToolSupport,
    CodeGenerationQuality
}

public enum ModelSelectionStatus
{
    Selected,
    NoEligibleRoute
}

internal static class ModelRoutingValidation
{
    public static bool IsAuditCode(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 128 &&
        value.All(character =>
            char.IsAsciiLetterOrDigit(character) ||
            character is '.' or '_' or '-');
}

public sealed record ModelCostQuote
{
    public decimal Amount { get; }
    public string Currency { get; }
    public string Unit { get; }

    public ModelCostQuote(decimal amount, string currency, string unit)
    {
        if (amount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Model cost must not be negative.");
        }

        if (currency is null ||
            currency.Length != 3 ||
            currency.Any(character => character is < 'A' or > 'Z'))
        {
            throw new ArgumentException("Model cost currency must be an uppercase three-letter code.", nameof(currency));
        }

        if (string.IsNullOrWhiteSpace(unit) ||
            unit.Length > 64 ||
            unit.Any(char.IsControl))
        {
            throw new ArgumentException("Model cost unit must be bounded and contain no control characters.", nameof(unit));
        }

        Amount = amount;
        Currency = currency;
        Unit = unit;
    }
}

public sealed record ModelCapability
{
    public string ProviderId { get; }
    public string ModelId { get; }
    public ModelFamily Family { get; }
    public ModelCostQuote? Cost { get; }
    public int? LatencyMilliseconds { get; }
    public long? ContextWindowTokens { get; }
    public decimal? ReasoningQuality { get; }
    public bool? SupportsTools { get; }
    public decimal? CodeGenerationQuality { get; }
    public string? EvidenceSource { get; }
    public DateTimeOffset? EvidenceObservedAt { get; }

    public ModelCapability(
        string providerId,
        string modelId,
        ModelFamily family,
        ModelCostQuote? cost = null,
        int? latencyMilliseconds = null,
        long? contextWindowTokens = null,
        decimal? reasoningQuality = null,
        bool? supportsTools = null,
        decimal? codeGenerationQuality = null,
        string? evidenceSource = null,
        DateTimeOffset? evidenceObservedAt = null)
    {
        ValidateIdentifier(providerId, nameof(providerId), 64);
        ValidateIdentifier(modelId, nameof(modelId), 191, allowSlash: true);
        if (!Enum.IsDefined(family))
        {
            throw new ArgumentOutOfRangeException(nameof(family));
        }

        if (latencyMilliseconds is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(latencyMilliseconds));
        }

        if (contextWindowTokens is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextWindowTokens));
        }

        ValidateQuality(reasoningQuality, nameof(reasoningQuality));
        ValidateQuality(codeGenerationQuality, nameof(codeGenerationQuality));
        if (evidenceSource is { Length: > 256 } || evidenceSource?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("Evidence source must be bounded and contain no control characters.", nameof(evidenceSource));
        }

        ProviderId = providerId;
        ModelId = modelId;
        Family = family;
        Cost = cost;
        LatencyMilliseconds = latencyMilliseconds;
        ContextWindowTokens = contextWindowTokens;
        ReasoningQuality = reasoningQuality;
        SupportsTools = supportsTools;
        CodeGenerationQuality = codeGenerationQuality;
        EvidenceSource = evidenceSource;
        EvidenceObservedAt = evidenceObservedAt?.ToUniversalTime();
    }

    private static void ValidateQuality(decimal? value, string parameterName)
    {
        if (value is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Quality values must be between 0 and 100.");
        }
    }

    private static void ValidateIdentifier(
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
    }
}

public sealed record ModelCostPreference
{
    public string Currency { get; }
    public string Unit { get; }
    public decimal? MaximumAmount { get; }

    public ModelCostPreference(string currency, string unit, decimal? maximumAmount = null)
    {
        _ = new ModelCostQuote(0, currency, unit);
        if (maximumAmount is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumAmount));
        }

        Currency = currency;
        Unit = unit;
        MaximumAmount = maximumAmount;
    }
}

public sealed record RoutingPolicy
{
    public string Id { get; }
    public IReadOnlyList<RoutingCriterion> RankingOrder { get; }
    public long? MinimumContextWindowTokens { get; }
    public int? MaximumLatencyMilliseconds { get; }
    public bool RequireToolSupport { get; }
    public ModelCostPreference? CostPreference { get; }

    public RoutingPolicy(
        string id,
        IEnumerable<RoutingCriterion> rankingOrder,
        long? minimumContextWindowTokens = null,
        int? maximumLatencyMilliseconds = null,
        bool requireToolSupport = false,
        ModelCostPreference? costPreference = null)
    {
        if (!ModelRoutingValidation.IsAuditCode(id))
        {
            throw new ArgumentException("Routing policy ID must be bounded and contain no control characters.", nameof(id));
        }

        ArgumentNullException.ThrowIfNull(rankingOrder);
        var criteria = rankingOrder.ToArray();
        if (criteria.Length != Enum.GetValues<RoutingCriterion>().Length ||
            criteria.Any(criterion => !Enum.IsDefined(criterion)) ||
            criteria.Distinct().Count() != criteria.Length)
        {
            throw new ArgumentException(
                "Ranking order must contain each routing criterion exactly once.",
                nameof(rankingOrder));
        }

        if (minimumContextWindowTokens is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumContextWindowTokens));
        }

        if (maximumLatencyMilliseconds is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumLatencyMilliseconds));
        }

        if (criteria.Contains(RoutingCriterion.Cost) && costPreference is null)
        {
            throw new ArgumentException(
                "Cost ranking requires an explicit currency and pricing unit.",
                nameof(costPreference));
        }

        Id = id;
        RankingOrder = Array.AsReadOnly(criteria);
        MinimumContextWindowTokens = minimumContextWindowTokens;
        MaximumLatencyMilliseconds = maximumLatencyMilliseconds;
        RequireToolSupport = requireToolSupport;
        CostPreference = costPreference;
    }
}

public sealed record ModelSelection
{
    public Guid SelectionId { get; }
    public string PolicyId { get; }
    public ModelSelectionStatus Status { get; }
    public string ReasonCode { get; }
    public ModelCapability? SelectedModel { get; }
    public int ConfiguredCandidateCount { get; }
    public int EligibleCandidateCount { get; }
    public int UnauthorisedCandidateCount { get; }
    public int UnavailableProviderCount { get; }
    public int UnadvertisedModelCount { get; }
    public int PolicyRejectedCandidateCount { get; }
    public IReadOnlyList<RoutingCriterion> UnavailableRankingCriteria { get; }

    public ModelSelection(
        Guid selectionId,
        string policyId,
        ModelSelectionStatus status,
        string reasonCode,
        ModelCapability? selectedModel,
        int configuredCandidateCount,
        int eligibleCandidateCount,
        int unauthorisedCandidateCount,
        int unavailableProviderCount = 0,
        int unadvertisedModelCount = 0,
        int policyRejectedCandidateCount = 0,
        IEnumerable<RoutingCriterion>? unavailableRankingCriteria = null)
    {
        if (selectionId == Guid.Empty)
        {
            throw new ArgumentException("A model selection requires an identifier.", nameof(selectionId));
        }

        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        if (configuredCandidateCount < 0 ||
            eligibleCandidateCount < 0 ||
            unauthorisedCandidateCount < 0 ||
            unavailableProviderCount < 0 ||
            unadvertisedModelCount < 0 ||
            policyRejectedCandidateCount < 0 ||
            eligibleCandidateCount > configuredCandidateCount ||
            unauthorisedCandidateCount > configuredCandidateCount ||
            unavailableProviderCount > configuredCandidateCount ||
            unadvertisedModelCount > configuredCandidateCount ||
            policyRejectedCandidateCount > configuredCandidateCount ||
            eligibleCandidateCount +
            unauthorisedCandidateCount +
            unavailableProviderCount +
            unadvertisedModelCount +
            policyRejectedCandidateCount > configuredCandidateCount)
        {
            throw new ArgumentOutOfRangeException(nameof(configuredCandidateCount));
        }

        if ((status == ModelSelectionStatus.Selected) != (selectedModel is not null))
        {
            throw new ArgumentException("Selected status and selected model must agree.", nameof(selectedModel));
        }

        if ((status == ModelSelectionStatus.Selected && eligibleCandidateCount == 0) ||
            (status == ModelSelectionStatus.NoEligibleRoute && eligibleCandidateCount != 0))
        {
            throw new ArgumentException("Status and eligible-candidate count must agree.", nameof(eligibleCandidateCount));
        }

        var unavailableCriteria = (unavailableRankingCriteria ?? []).ToArray();
        if (unavailableCriteria.Any(criterion => !Enum.IsDefined(criterion)) ||
            unavailableCriteria.Distinct().Count() != unavailableCriteria.Length)
        {
            throw new ArgumentException(
                "Unavailable ranking criteria must be unique and defined.",
                nameof(unavailableRankingCriteria));
        }

        SelectionId = selectionId;
        if (!ModelRoutingValidation.IsAuditCode(policyId) ||
            !ModelRoutingValidation.IsAuditCode(reasonCode))
        {
            throw new ArgumentException("Policy and reason identifiers must use bounded audit-code characters.");
        }

        PolicyId = policyId;
        Status = status;
        ReasonCode = reasonCode;
        SelectedModel = selectedModel;
        ConfiguredCandidateCount = configuredCandidateCount;
        EligibleCandidateCount = eligibleCandidateCount;
        UnauthorisedCandidateCount = unauthorisedCandidateCount;
        UnavailableProviderCount = unavailableProviderCount;
        UnadvertisedModelCount = unadvertisedModelCount;
        PolicyRejectedCandidateCount = policyRejectedCandidateCount;
        UnavailableRankingCriteria = Array.AsReadOnly(unavailableCriteria);
    }
}

public interface IModelRouter
{
    ValueTask<ModelSelection> SelectAsync(
        RoutingPolicy policy,
        CancellationToken cancellationToken = default);
}
