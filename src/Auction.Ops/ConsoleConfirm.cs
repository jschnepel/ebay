using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Auction.Ops;

/// <summary>
/// Answers the server's confirmation requests (ADR-0006) with a y/N prompt; only "y" or "yes" accepts. The question's
/// answer wait is held while the operator decides.
/// </summary>
internal sealed class ConsoleConfirm(TextReader input, TextWriter output, AnswerClock clock)
{
    public async ValueTask<ElicitResult> AnswerAsync(ElicitRequestParams? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The operator's time to decide is not the model's: the answer wait stops until they answer.
        clock.Hold();
        string? typed;
        try
        {
            await output.WriteAsync($"{request.Message} [y/N] ");
            await output.FlushAsync(cancellationToken);
            typed = (await input.ReadLineAsync(cancellationToken))?.Trim();
        }
        finally
        {
            clock.Release();
        }

        var yes = string.Equals(typed, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(typed, "yes", StringComparison.OrdinalIgnoreCase);
        return yes
            ? new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(true) } }
            : new ElicitResult { Action = "decline" };
    }
}
