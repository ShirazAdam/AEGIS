using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Governance;
using Aegis.Orleans;
using Aegis.Orchestration;
using Orleans.Runtime;

namespace Aegis.Api;

public sealed record ExecutionScopeTicket(
    Guid TenantId,
    string SubjectId,
    Guid ExecutionId,
    DateTimeOffset ExpiresAt);

public sealed class ExecutionScopeTicketService
{
    public const string RequestContextKey = "Aegis.ExecutionScopeTicket";
    private readonly byte[] _signingKey;

    public ExecutionScopeTicketService(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var configuredKey = configuration["Aegis:Internal:ScopeTicketSigningKey"];
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            throw new InvalidOperationException(
                "Configure Aegis:Internal:ScopeTicketSigningKey with a shared base64-encoded key of at least 256 bits.");
        }

        try
        {
            _signingKey = Convert.FromBase64String(configuredKey);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "The internal scope ticket signing key must be base64 encoded.",
                exception);
        }

        if (_signingKey.Length < 32)
        {
            throw new InvalidOperationException("The internal scope ticket signing key must contain at least 256 bits.");
        }
    }

    public string Create(ExecutionScope scope, DateTimeOffset? expiresAt = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!scope.IsAuthenticated)
        {
            throw new InvalidOperationException("Unauthenticated scopes cannot be propagated to Orleans.");
        }

        var expiry = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(1);
        if (expiry <= DateTimeOffset.UtcNow || expiry > DateTimeOffset.UtcNow.AddMinutes(2))
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAt), "Scope tickets may expire no more than two minutes ahead.");
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(new ExecutionScopeTicket(
            scope.TenantId,
            scope.SubjectId,
            scope.ExecutionId,
            expiry));
        var signature = HMACSHA256.HashData(_signingKey, payload);
        return $"{Convert.ToBase64String(payload)}.{Convert.ToBase64String(signature)}";
    }

    public bool TryValidate(string? value, out ExecutionScopeTicket? ticket)
    {
        ticket = null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2_048)
        {
            return false;
        }

        var parts = value.Split('.');
        if (parts.Length != 2)
        {
            return false;
        }

        try
        {
            var payload = Convert.FromBase64String(parts[0]);
            var signature = Convert.FromBase64String(parts[1]);
            var expected = HMACSHA256.HashData(_signingKey, payload);
            if (!CryptographicOperations.FixedTimeEquals(signature, expected))
            {
                return false;
            }

            ticket = JsonSerializer.Deserialize<ExecutionScopeTicket>(payload);
            return ticket is not null &&
                   ticket.TenantId != Guid.Empty &&
                   ticket.ExecutionId != Guid.Empty &&
                   !string.IsNullOrWhiteSpace(ticket.SubjectId) &&
                   ticket.SubjectId.Length <= 256 &&
                   ticket.ExpiresAt > DateTimeOffset.UtcNow &&
                   ticket.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed class RequestCurrentExecutionScopeAccessor : ICurrentExecutionScopeAccessor
{
    private readonly ExecutionScopeContext _scopeContext;
    private readonly ExecutionScopeTicketService _ticketService;
    private readonly ExecutionIdentityAccessor _identityAccessor;
    private readonly IScopeManager _scopeManager;

    public RequestCurrentExecutionScopeAccessor(
        ExecutionScopeContext scopeContext,
        ExecutionScopeTicketService ticketService,
        ExecutionIdentityAccessor identityAccessor,
        IScopeManager scopeManager)
    {
        _scopeContext = scopeContext ?? throw new ArgumentNullException(nameof(scopeContext));
        _ticketService = ticketService ?? throw new ArgumentNullException(nameof(ticketService));
        _identityAccessor = identityAccessor ?? throw new ArgumentNullException(nameof(identityAccessor));
        _scopeManager = scopeManager ?? throw new ArgumentNullException(nameof(scopeManager));
    }

    public async ValueTask<ExecutionScope?> GetCurrentScopeAsync(
        CancellationToken cancellationToken = default)
    {
        var current = await _scopeContext.GetCurrentScopeAsync(cancellationToken);
        if (current is not null)
        {
            return current;
        }

        if (RequestContext.Get(ExecutionScopeTicketService.RequestContextKey) is not string encoded ||
            !_ticketService.TryValidate(encoded, out var ticket) ||
            ticket is null)
        {
            return null;
        }

        var identity = new ExecutionIdentity(
            ticket.TenantId,
            ticket.SubjectId,
            GovernanceActorKind.Human,
            ticket.SubjectId);
        using var identityLease = _identityAccessor.Enter(identity);
        return await _scopeManager.ResolveForExecutionAsync(
            ticket.TenantId,
            ticket.SubjectId,
            ticket.ExecutionId,
            cancellationToken);
    }
}
