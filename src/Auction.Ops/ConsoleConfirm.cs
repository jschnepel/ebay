using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Auction.Ops;

/// <summary>Answers the server's confirmation requests (ADR-0006) with a y/N prompt; only "y" or "yes" accepts.</summary>
internal sealed class ConsoleConfirm(TextReader input, TextWriter output)
{
    public async ValueTask<ElicitResult> AnswerAsync(ElicitRequestParams? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        await output.WriteAsync($"{request.Message} [y/N] ");
        await output.FlushAsync(cancellationToken);
        var typed = (await input.ReadLineAsync(cancellationToken))?.Trim();
        var yes = string.Equals(typed, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(typed, "yes", StringComparison.OrdinalIgnoreCase);
        return yes
            ? new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(true) } }
            : new ElicitResult { Action = "decline" };
    }
}
