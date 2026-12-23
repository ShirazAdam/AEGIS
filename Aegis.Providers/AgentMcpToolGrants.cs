using Aegis.Agents;

namespace Aegis.Providers;

/// <summary>
/// Operator approval of one registered MCP tool for exactly one agent and role. The mapping names a
/// registered server and tool; it carries no endpoint or credential.
/// </summary>
public sealed record AgentMcpToolGrant
{
    public AgentMcpToolGrant(string agentId, AegisAgentRole role, AgentFrameworkMcpToolMapping mapping)
    {
        if (string.IsNullOrWhiteSpace(agentId) || agentId.Length > 128 ||
            agentId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException("Agent identifiers must be bounded and use letters, digits, '.', '_' or '-'.", nameof(agentId));
        }

        if (!Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(nameof(role));
        }

        AgentId = agentId;
        Role = role;
        Mapping = mapping ?? throw new ArgumentNullException(nameof(mapping));
    }

    public string AgentId { get; }
    public AegisAgentRole Role { get; }
    public AgentFrameworkMcpToolMapping Mapping { get; }
}

/// <summary>
/// Decides which approved MCP tool mappings an agent receives. Consumers depend only on this abstraction,
/// so changing which server or tools an agent may use is a configuration change, and a different policy
/// can be substituted without editing the agent factory. Mappings are necessary but not sufficient: every
/// call is still authorised against the execution scope's agent, server and tool grants.
/// </summary>
public interface IAgentMcpToolGrantPolicy
{
    IReadOnlyList<AgentFrameworkMcpToolMapping> GetMappings(string agentId, AegisAgentRole role);
}

/// <summary>A fixed grant list matched on exact agent identifier and role.</summary>
public sealed class StaticAgentMcpToolGrantPolicy : IAgentMcpToolGrantPolicy
{
    private readonly IReadOnlyList<AgentMcpToolGrant> _grants;

    public StaticAgentMcpToolGrantPolicy(IEnumerable<AgentMcpToolGrant> grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var list = grants.ToArray();
        if (list.Any(grant => grant is null))
        {
            throw new ArgumentException("Grants cannot contain null entries.", nameof(grants));
        }

        if (list.Select(grant => (grant.AgentId, grant.Mapping.ServerId, grant.Mapping.ToolId)).Distinct().Count() != list.Length ||
            list.Select(grant => (grant.AgentId, grant.Mapping.FunctionName.ToUpperInvariant())).Distinct().Count() != list.Length)
        {
            throw new ArgumentException("Each MCP tool and function name may be granted only once per agent.", nameof(grants));
        }

        if (list.GroupBy(grant => grant.AgentId, StringComparer.Ordinal).Any(group => group.Select(grant => grant.Role).Distinct().Count() > 1))
        {
            throw new ArgumentException("An agent's MCP grants must all name the same role.", nameof(grants));
        }

        _grants = list;
    }

    public IReadOnlyList<AgentMcpToolGrant> Grants => _grants;

    public IReadOnlyList<AgentFrameworkMcpToolMapping> GetMappings(string agentId, AegisAgentRole role) =>
        _grants
            .Where(grant => StringComparer.Ordinal.Equals(grant.AgentId, agentId) && grant.Role == role)
            .Select(grant => grant.Mapping)
            .ToArray();
}
