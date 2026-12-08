namespace Aegis.Governance;

public sealed class ExecutionScopeContext : ICurrentExecutionScopeAccessor
{
    private readonly AsyncLocal<ExecutionScope?> _current = new();

    public ValueTask<ExecutionScope?> GetCurrentScopeAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_current.Value);
    }

    public IDisposable Enter(ExecutionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var previous = _current.Value;
        _current.Value = scope;
        return new ScopeLease(_current, previous);
    }

    private sealed class ScopeLease(AsyncLocal<ExecutionScope?> current, ExecutionScope? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            current.Value = previous;
            _disposed = true;
        }
    }
}
