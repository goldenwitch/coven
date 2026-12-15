// SPDX-License-Identifier: BUSL-1.1

using System.Net;
using System.Text;
using System.Text.Json;
using Coven.Agents.Claude;

namespace Coven.Core.Tests.Claude;

/// <summary>
/// A Messages API request as the stubbed transport received it.
/// </summary>
internal sealed record CapturedClaudeRequest(Uri? Uri, string ApiKey, string AnthropicVersion, JsonElement Body);

/// <summary>
/// Stub transport for <see cref="ClaudeRequestGatewayConnection"/>: records every request and answers
/// with the response the test scripts for that request's zero-based index.
/// </summary>
internal sealed class ScriptedClaudeHttpHandler(Func<int, ClaudeMessagesResponse> respond) : HttpMessageHandler
{
    private readonly Func<int, ClaudeMessagesResponse> _respond = respond;
    private readonly List<CapturedClaudeRequest> _requests = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<CapturedClaudeRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null
            ? "{}"
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using JsonDocument document = JsonDocument.Parse(body);

        CapturedClaudeRequest captured = new(
            request.RequestUri,
            string.Join(",", request.Headers.TryGetValues("x-api-key", out IEnumerable<string>? keys) ? keys : []),
            string.Join(",", request.Headers.TryGetValues("anthropic-version", out IEnumerable<string>? versions) ? versions : []),
            document.RootElement.Clone());

        int index;
        lock (_lock)
        {
            _requests.Add(captured);
            index = _requests.Count - 1;
        }

        string json = JsonSerializer.Serialize(_respond(index), ClaudeRequestGatewayConnection.SerializerOptions);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
