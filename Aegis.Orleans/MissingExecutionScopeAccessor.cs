using Aegis.Governance;

namespace Aegis.Orleans;

public sealed class MissingExecutionScopeAccessor : ICurrentExecutionScopeAccessor
{
    public ValueTask<ExecutionScope?> GetCurrentScopeAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<ExecutionScope?>(null);
    }
}
