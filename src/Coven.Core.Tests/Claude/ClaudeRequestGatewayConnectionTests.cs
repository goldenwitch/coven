// SPDX-License-Identifier: BUSL-1.1

using System.Text.Json;
using Coven.Agents;
using Coven.Agents.Claude;
using Xunit;
using static Coven.Core.Tests.Claude.ClaudeGatewayTestBed;

namespace Coven.Core.Tests.Claude;

/// <summary>
/// Exercises <see cref="ClaudeRequestGatewayConnection"/> against a stubbed HTTP transport:
/// request construction, the tool round-trip loop and its guards.
/// </summary>
public sealed class ClaudeRequestGatewayConnectionTests
{
    private static readonly ToolDefinition _readFile = new("read_file", "Read a file", """{"type":"object","properties":{"path":{"type":"string"}}}""");

    [Fact]
    public async Task TextResponseIsJournaledAndRequestCarriesAuthHeaders()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        using ClaudeGatewayTestBed bed = new(_ => TextResponse("hello back"), []);

        await bed.SendPromptAsync("hello", cts.Token);

        CapturedClaudeRequest request = Assert.Single(bed.Handler.Requests);
        Assert.Equal("https://api.anthropic.com/v1/messages", request.Uri?.ToString());
        Assert.Equal(ApiKey, request.ApiKey);
        Assert.Equal(ClaudeRequestGatewayConnection.AnthropicVersion, request.AnthropicVersion);
        Assert.False(request.Body.TryGetProperty("tools", out _));
        Assert.Equal("hello", MessageContent(request, 0).GetString());

        (_, ClaudeAfferent response) = await bed.Journal.WaitForAsync<ClaudeAfferent>(0, _ => true, cts.Token);
        Assert.Equal("hello back", response.Text);
    }

    [Fact]
    public async Task ToolUseIsJournaledAndItsResultIsSentBack()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        using ClaudeGatewayTestBed bed = new(
            i => i == 0
                ? Response(ToolUseBlock("tu-1", "read_file", """{"path":"a.txt"}"""))
                : TextResponse("done"),
            [_readFile]);
        Task covenant = bed.AnswerToolUsesAsync(t => new ClaudeToolResult("filesystem", t.ToolUseId, "file body"), cts.Token);

        await bed.SendPromptAsync("read a.txt", cts.Token);
        await cts.CancelAsync();
        await covenant;

        Assert.Equal(2, bed.Handler.Requests.Count);
        Assert.Equal("read_file", bed.Handler.Requests[0].Body.GetProperty("tools")[0].GetProperty("name").GetString());

        ClaudeToolUse toolUse = Assert.Single(await ReadEntriesAsync<ClaudeToolUse>(bed));
        Assert.Equal("tu-1", toolUse.ToolUseId);
        Assert.Equal("""{"path":"a.txt"}""", toolUse.ArgumentsJson);

        JsonElement result = ToolResultFor(bed.Handler.Requests[1], "tu-1");
        Assert.Equal("file body", result.GetProperty("content").GetString());
        Assert.False(result.TryGetProperty("is_error", out _));

        ClaudeAfferent final = Assert.Single(await ReadEntriesAsync<ClaudeAfferent>(bed));
        Assert.Equal("done", final.Text);
    }

    [Fact]
    public async Task UnknownToolGetsErrorToolResultWithoutJournalRoundTrip()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        using ClaudeGatewayTestBed bed = new(
            i => i == 0
                ? Response(ToolUseBlock("tu-x", "delete_everything", "{}"))
                : TextResponse("sorry"),
            [_readFile]);

        await bed.SendPromptAsync("go", cts.Token);

        Assert.Empty(await ReadEntriesAsync<ClaudeToolUse>(bed));
        JsonElement result = ToolResultFor(bed.Handler.Requests[1], "tu-x");
        Assert.True(result.GetProperty("is_error").GetBoolean());
        Assert.Contains("delete_everything", result.GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal("sorry", Assert.Single(await ReadEntriesAsync<ClaudeAfferent>(bed)).Text);
    }

    [Fact]
    public async Task MultiBlockResponseKeepsEveryBlockAndAnswersEveryToolUse()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        using ClaudeGatewayTestBed bed = new(
            i => i == 0
                ? Response(
                    new ClaudeContentBlock { Type = "thinking", Thinking = "two files", Signature = "sig" },
                    TextBlock("Reading both."),
                    ToolUseBlock("tu-a", "read_file", """{"path":"a.txt"}"""),
                    ToolUseBlock("tu-bogus", "made_up", "{}"),
                    ToolUseBlock("tu-c", "read_file", """{"path":"c.txt"}"""))
                : TextResponse("both read"),
            [_readFile]);
        Task covenant = bed.AnswerToolUsesAsync(
            t => t.ToolUseId == "tu-c"
                ? new ClaudeToolResult("filesystem", t.ToolUseId, "c missing", IsError: true)
                : new ClaudeToolResult("filesystem", t.ToolUseId, "a body"),
            cts.Token);

        await bed.SendPromptAsync("read a and c", cts.Token);
        await cts.CancelAsync();
        await covenant;

        Assert.Equal("two files", Assert.Single(await ReadEntriesAsync<ClaudeThought>(bed)).Text);
        Assert.Equal(["tu-a", "tu-c"], (await ReadEntriesAsync<ClaudeToolUse>(bed)).Select(t => t.ToolUseId));

        CapturedClaudeRequest followUp = bed.Handler.Requests[1];
        JsonElement messages = followUp.Body.GetProperty("messages");
        Assert.Equal(["user", "assistant", "user"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(
            ["thinking", "text", "tool_use", "tool_use", "tool_use"],
            MessageContent(followUp, 1).EnumerateArray().Select(b => b.GetProperty("type").GetString()));

        Assert.Equal(3, MessageContent(followUp, 2).GetArrayLength());
        Assert.Equal("a body", ToolResultFor(followUp, "tu-a").GetProperty("content").GetString());
        Assert.True(ToolResultFor(followUp, "tu-bogus").GetProperty("is_error").GetBoolean());
        Assert.True(ToolResultFor(followUp, "tu-c").GetProperty("is_error").GetBoolean());
        Assert.Equal("both read", Assert.Single(await ReadEntriesAsync<ClaudeAfferent>(bed)).Text);
    }

    [Fact]
    public async Task ToolLoopStopsAtRoundTripGuard()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        using ClaudeGatewayTestBed bed = new(
            i => Response(ToolUseBlock($"tu-{i}", "made_up", "{}")),
            [_readFile]);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bed.SendPromptAsync("loop forever", cts.Token));

        Assert.Contains("25 round-trips", ex.Message, StringComparison.Ordinal);
        Assert.Equal(26, bed.Handler.Requests.Count);
        Assert.Empty(await ReadEntriesAsync<ClaudeAfferent>(bed));
    }

    private static async Task<List<T>> ReadEntriesAsync<T>(ClaudeGatewayTestBed bed) where T : ClaudeEntry
    {
        List<T> entries = [];
        await foreach ((long _, ClaudeEntry entry) in bed.Journal.ReadBackwardAsync(long.MaxValue))
        {
            if (entry is T match)
            {
                entries.Insert(0, match);
            }
        }
        return entries;
    }
}
