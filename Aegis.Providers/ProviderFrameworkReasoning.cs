using Aegis.Agents;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Aegis.Providers;

public sealed class ProviderFrameworkReasoning(ProviderBackedAgentFactory agents)
{
    private readonly ProviderBackedAgentFactory _agents = agents ?? throw new ArgumentNullException(nameof(agents));

    public async ValueTask<AgentInvocationResult> InvokeAsync(
        ProviderBackedAgentOptions options,
        AgentInvocationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContextRequest is not null)
        {
            throw new InvalidOperationException("Projected context is not supported by this single-turn reasoning path.");
        }

        var governedAgent = _agents.Create(options);
        using var chatClient = new SingleTurnProviderChatClient(governedAgent, request);
        var frameworkAgent = new ChatClientAgent(chatClient, options.Instructions, options.AgentId);
        var result = await frameworkAgent.RunAsync(request.Input, cancellationToken: cancellationToken);
        return new AgentInvocationResult(
            options.AgentId, options.Role, request.ConversationId,
            result.Text ?? throw new InvalidOperationException("Agent Framework returned no text."),
            DateTimeOffset.UtcNow);
    }

    private sealed class SingleTurnProviderChatClient(IReasoningAgent agent, AgentInvocationRequest request) : IChatClient
    {
        private int _called;

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _called, 1) != 0)
            {
                throw new InvalidOperationException("A goal operation permits only one model invocation.");
            }

            var snapshot = messages.ToArray();
            var userMessages = snapshot.Where(message => message.Role == ChatRole.User).ToArray();
            if (userMessages.Length != 1 || !StringComparer.Ordinal.Equals(userMessages[0].Text, request.Input) ||
                snapshot.Any(message =>
                    (message.Role != ChatRole.User && message.Role != ChatRole.System) ||
                    message.Contents.Any(content => content is not TextContent)) ||
                options?.Tools is { Count: > 0 })
            {
                throw new InvalidOperationException("The reasoning request is not a supported single-turn text request.");
            }

            var result = await agent.InvokeAsync(request, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, result.Output));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Streaming is not supported for goal reasoning.");

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
