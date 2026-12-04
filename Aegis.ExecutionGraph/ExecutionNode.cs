using System.Collections.ObjectModel;

namespace Aegis.ExecutionGraph;

public enum ExecutionNodeType
{
    Goal = 0,
    Task = 1,
    Agent = 2,
    Model = 3,
    Provider = 4,
    Fact = 5,
    Source = 6,
    Evidence = 7,
    Decision = 8,
    Validation = 9,
    ToolInvocation = 10,
    DataAsset = 11,
    PolicyDecision = 12,
    Artifact = 13
}

public sealed record ExecutionNode
{
    public Guid TenantId { get; }
    public Guid Id { get; }
    public ExecutionNodeType Type { get; }
    public string Name { get; }
    public DateTimeOffset CreatedAt { get; }
    public IReadOnlyDictionary<string, string> Attributes { get; }

    public ExecutionNode(
        Guid tenantId,
        Guid id,
        ExecutionNodeType type,
        string name,
        DateTimeOffset createdAt,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        ExecutionGraphValidator.ValidateTenantId(tenantId);

        if (id == Guid.Empty)
        {
            throw new ArgumentException("A node must have a non-empty identifier.", nameof(id));
        }

        if (!Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown node type.");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A node must have a name.", nameof(name));
        }

        TenantId = tenantId;
        Id = id;
        Type = type;
        Name = name;
        CreatedAt = createdAt;
        Attributes = ExecutionMetadata.Snapshot(attributes);
    }

    public static ExecutionNode Create(
        Guid tenantId,
        ExecutionNodeType type,
        string name,
        IReadOnlyDictionary<string, string>? attributes = null) =>
        new(tenantId, Guid.NewGuid(), type, name, DateTimeOffset.UtcNow, attributes);
}

internal static class ExecutionMetadata
{
    public static IReadOnlyDictionary<string, string> Snapshot(
        IReadOnlyDictionary<string, string>? attributes)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        if (attributes is not null)
        {
            foreach (var (key, value) in attributes)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new ArgumentException("Attribute names must not be empty.", nameof(attributes));
                }

                if (value is null)
                {
                    throw new ArgumentException("Attribute values must not be null.", nameof(attributes));
                }

                copy.Add(key, value);
            }
        }

        return new ReadOnlyDictionary<string, string>(copy);
    }
}
