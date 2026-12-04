using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using OllamaSharp.Models.Exceptions;

namespace Auction.Ops;

/// <summary>
/// One operator's conversation with the model (ADR-0006). The model calls the MCP tools through M.E.AI function
/// invocation: at most <see cref="ChatLimits.MaxToolCalls"/> rounds per question, each printed before it runs. The
/// history keeps the system prompt and the most recent messages, starting at a question.
/// </summary>
internal sealed class ChatSession
{
    private readonly IChatClient client;
    private readonly ChatOptions options;
    private readonly ChatLimits limits;
    private readonly TextWriter output;
    private readonly AnswerClock clock;
    private readonly List<ChatMessage> history = [new(ChatRole.System, SystemPrompt.Text)];

    public ChatSession(IChatClient model, IReadOnlyList<AITool> tools, ChatLimits limits, TextWriter output, AnswerClock? clock = null)
    {
        this.clock = clock ?? new AnswerClock(TimeProvider.System);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(tools);
        this.limits = limits ?? throw new ArgumentNullException(nameof(limits));
        this.output = output ?? throw new ArgumentNullException(nameof(output));
        options = new ChatOptions { Tools = [.. tools] };
        client = new ChatClientBuilder(model)
            .UseFunctionInvocation(configure: invoking =>
            {
                invoking.MaximumIterationsPerRequest = limits.MaxToolCalls;
                invoking.MaximumConsecutiveErrorsPerRequest = 2;
                invoking.FunctionInvoker = PrintThenInvokeAsync;
            })
            .Build();
    }

    public async Task<string> AskAsync(string question, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (question.Length > limits.MaxQuestionLength)
        {
            return $"That question is too long (limit {limits.MaxQuestionLength.ToString("N0", CultureInfo.InvariantCulture)} characters).";
        }

        history.Add(new ChatMessage(ChatRole.User, question));
        Trim();
        using var timeout = clock.Start(limits.Wait, cancellationToken);
        try
        {
            var response = await client.GetResponseAsync(history, options, timeout.Token);
            history.AddRange(response.Messages);
            return response.Text;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The unanswered question leaves the history, so the next one starts clean.
            history.RemoveAt(history.Count - 1);
            return $"The model did not answer within {limits.Wait.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s.";
        }
        catch (Exception e) when (e is HttpRequestException or IOException or McpException or OllamaException)
        {
            // Ollama down or restarting, or the MCP server gone: the operator reads why and can ask again.
            history.RemoveAt(history.Count - 1);
            return $"The model or its tools failed: {e.Message}";
        }
        finally
        {
            clock.Stop();
            Trim();
        }
    }

    private async ValueTask<object?> PrintThenInvokeAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        var arguments = context.Arguments.Count == 0 ? "" : JsonSerializer.Serialize(context.Arguments.ToDictionary(), JsonSerializerOptions.Web);
        await output.WriteLineAsync($"→ {context.Function.Name}({arguments})");
        return await context.Function.InvokeAsync(context.Arguments, cancellationToken);
    }

    // Keeps the system prompt and at most MaxHistory messages after it, starting at a question so no answer or
    // tool result is left without what asked for it.
    private void Trim()
    {
        var start = Math.Max(1, history.Count - limits.MaxHistory);
        for (; start < history.Count && history[start].Role != ChatRole.User; start++)
        {
            // Skips to the first question in the window.
        }

        history.RemoveRange(1, start - 1);
    }
}
