using System.Net;

namespace Auction.UnitTests.Mcp;

/// <summary>Serves queued responses in order and records each request with its body, for the admin API client's tests.</summary>
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> responses = new();
    private readonly List<RecordedRequest> requests = [];

    public IReadOnlyList<RecordedRequest> Requests => requests;

    public ScriptedHandler Then(HttpStatusCode status, string? json = null, TimeSpan? retryAfter = null)
    {
        responses.Enqueue(() =>
        {
            var response = new HttpResponseMessage(status);
            if (json is not null)
            {
                response.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/problem+json");
            }

            if (retryAfter is { } wait)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            }

            return response;
        });
        return this;
    }

    public ScriptedHandler ThenThrow()
    {
        responses.Enqueue(() => throw new HttpRequestException("Connection refused"));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var key = request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null;
        requests.Add(new RecordedRequest(request.Method, request.RequestUri!.PathAndQuery, key, body));
        Assert.True(responses.Count > 0, $"No scripted response left for {request.Method} {request.RequestUri}");
        return responses.Dequeue()();
    }
}

internal sealed record RecordedRequest(HttpMethod Method, string Path, string? IdempotencyKey, string? Body);
