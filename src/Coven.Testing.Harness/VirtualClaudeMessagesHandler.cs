// SPDX-License-Identifier: BUSL-1.1

using System.Net;
using System.Text;
using System.Text.Json;
using Coven.Agents.Claude;
using Coven.Testing.Harness.Scripting;

namespace Coven.Testing.Harness;

/// <summary>
/// In-memory stand-in for the Claude Messages API used while <see cref="VirtualClaudeGateway"/> plays a tool turn
/// through the real request gateway. Each request is answered with the next scripted response, and the
/// tool_result blocks the gateway sends are reported back for assertions.
/// </summary>
internal sealed class VirtualClaudeMessagesHandler(
    Func<IScriptedClaudeResponse> nextResponse,
    Action<IReadOnlyList<ClaudeSentToolResult>> recordToolResults) : HttpMessageHandler
{
    private readonly Func<IScriptedClaudeResponse> _nextResponse = nextResponse;
    private readonly Action<IReadOnlyList<ClaudeSentToolResult>> _recordToolResults = recordToolResults;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null
            ? "{}"
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        _recordToolResults(ReadToolResults(body));

        ClaudeMessagesResponse response = ToApiResponse(_nextResponse());
        string json = JsonSerializer.Serialize(response, ClaudeRequestGatewayConnection.SerializerOptions);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static List<ClaudeSentToolResult> ReadToolResults(string requestBody)
    {
        using JsonDocument document = JsonDocument.Parse(requestBody);
        if (!document.RootElement.TryGetProperty("messages", out JsonElement messages) || messages.GetArrayLength() == 0)
        {
            return [];
        }

        JsonElement content = messages[messages.GetArrayLength() - 1].GetProperty("content");
        return content.ValueKind != JsonValueKind.Array
            ? []
            : [.. content.EnumerateArray()
                .Where(block => block.GetProperty("type").GetString() == "tool_result")
                .Select(block => new ClaudeSentToolResult(
                    block.GetProperty("tool_use_id").GetString() ?? string.Empty,
                    block.TryGetProperty("content", out JsonElement text) ? text.GetString() ?? string.Empty : string.Empty,
                    block.TryGetProperty("is_error", out JsonElement isError) && isError.GetBoolean()))];
    }

    private static ClaudeMessagesResponse ToApiResponse(IScriptedClaudeResponse scripted)
    {
        List<ClaudeContentBlock> blocks = scripted switch
        {
            ScriptedClaudeCompleteResponse complete => [new ClaudeContentBlock { Type = "text", Text = complete.Content }],
            ScriptedClaudeToolUseResponse toolUse =>
            [
                .. toolUse.Text is null ? [] : new[] { new ClaudeContentBlock { Type = "text", Text = toolUse.Text } },
                .. toolUse.ToolUses.Select(ToToolUseBlock)
            ],
            _ => throw new InvalidOperationException(
                $"{scripted.GetType().Name} cannot answer a tool turn; script a complete or tool-use response.")
        };

        return new ClaudeMessagesResponse
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = "message",
            Role = "assistant",
            Model = scripted.Model,
            Content = blocks
        };
    }

    private static ClaudeContentBlock ToToolUseBlock(ScriptedClaudeToolUse toolUse)
    {
        using JsonDocument input = JsonDocument.Parse(toolUse.InputJson);
        return new ClaudeContentBlock
        {
            Type = "tool_use",
            Id = toolUse.Id,
            Name = toolUse.Name,
            Input = input.RootElement.Clone()
        };
    }
}
