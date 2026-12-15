// SPDX-License-Identifier: BUSL-1.1

using System.Text.Json;
using Coven.Agents;
using Coven.Agents.Claude;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coven.Core.Tests.Claude;

/// <summary>
/// Wires a real <see cref="ClaudeRequestGatewayConnection"/> to an in-memory journal and a scripted HTTP transport.
/// </summary>
internal sealed class ClaudeGatewayTestBed : IDisposable
{
    public const string ApiKey = "test-key";
    public const string Model = "claude-test";

    private readonly HttpClient _httpClient;

    public ClaudeGatewayTestBed(
        Func<int, ClaudeMessagesResponse> respond,
        IReadOnlyList<ToolDefinition> tools,
        Action<ClaudeClientConfig>? configure = null,
        Func<IScrivener<ClaudeEntry>, IScrivener<ClaudeEntry>>? decorateGatewayJournal = null)
    {
        Handler = new ScriptedClaudeHttpHandler(respond);
        _httpClient = new HttpClient(Handler);

        ClaudeClientConfig config = new() { ApiKey = ApiKey, Model = Model };
        configure?.Invoke(config);

        ClaudeRegistration registration = new();
        if (tools.Count > 0)
        {
            registration.EnableTools();
        }

        Gateway = new ClaudeRequestGatewayConnection(
            config,
            decorateGatewayJournal?.Invoke(Journal) ?? Journal,
            NullLogger<ClaudeRequestGatewayConnection>.Instance,
            new ClaudeTranscriptBuilder(Journal, new ClaudeEntryToMessageTransmuter()),
            new ClaudeResponseOptionsTransmuter(),
            tools,
            registration,
            _httpClient);
    }

    public ScriptedClaudeHttpHandler Handler { get; }

    public InMemoryScrivener<ClaudeEntry> Journal { get; } = new();

    public ClaudeRequestGatewayConnection Gateway { get; }

    /// <summary>Journals a user prompt and runs one gateway send for it, as the session's gateway pump does.</summary>
    public async Task SendPromptAsync(string text, CancellationToken cancellationToken)
    {
        ClaudeEfferent outgoing = new("user", text);
        long position = await Journal.WriteAsync(outgoing, cancellationToken);
        await Gateway.SendAsync(outgoing, position, cancellationToken);
    }

    /// <summary>Plays the covenant: answers journaled tool_use entries until cancelled; a null answer leaves the call unanswered.</summary>
    public async Task AnswerToolUsesAsync(Func<ClaudeToolUse, ClaudeToolResult?> answer, CancellationToken cancellationToken)
    {
        try
        {
            await foreach ((long _, ClaudeEntry entry) in Journal.TailAsync(0, cancellationToken))
            {
                if (entry is ClaudeToolUse toolUse && answer(toolUse) is ClaudeToolResult result)
                {
                    await Journal.WriteAsync(result, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // test finished
        }
    }

    public void Dispose() => _httpClient.Dispose();

    public static ClaudeMessagesResponse TextResponse(string text) => Response(TextBlock(text));

    public static ClaudeMessagesResponse Response(params ClaudeContentBlock[] blocks) => new()
    {
        Id = "msg-" + Guid.NewGuid().ToString("N"),
        Type = "message",
        Role = "assistant",
        Model = Model,
        Content = [.. blocks]
    };

    public static ClaudeContentBlock TextBlock(string text) => new() { Type = "text", Text = text };

    public static ClaudeContentBlock ToolUseBlock(string id, string name, string inputJson)
    {
        using JsonDocument input = JsonDocument.Parse(inputJson);
        return new ClaudeContentBlock { Type = "tool_use", Id = id, Name = name, Input = input.RootElement.Clone() };
    }

    /// <summary>Content blocks of the request's message at <paramref name="index"/>.</summary>
    public static JsonElement MessageContent(CapturedClaudeRequest request, int index)
        => request.Body.GetProperty("messages")[index].GetProperty("content");

    /// <summary>The tool_result block answering <paramref name="toolUseId"/> in the request's last message.</summary>
    public static JsonElement ToolResultFor(CapturedClaudeRequest request, string toolUseId)
    {
        JsonElement messages = request.Body.GetProperty("messages");
        JsonElement last = messages[messages.GetArrayLength() - 1];
        return last.GetProperty("content").EnumerateArray()
            .Single(b => b.GetProperty("type").GetString() == "tool_result"
                && b.GetProperty("tool_use_id").GetString() == toolUseId);
    }
}
