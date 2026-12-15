// SPDX-License-Identifier: BUSL-1.1

using System.Text.Json;
using Coven.Agents.Claude;
using Xunit;

namespace Coven.Core.Tests.Claude;

/// <summary>
/// Covers <see cref="ClaudeTranscriptBuilder"/>: journal history must replay as alternating user/assistant messages.
/// </summary>
public sealed class ClaudeTranscriptBuilderTests
{
    private static async Task<JsonElement> BuildWireMessagesAsync(IEnumerable<ClaudeEntry> history, ClaudeEfferent outgoing)
    {
        InMemoryScrivener<ClaudeEntry> journal = new();
        foreach (ClaudeEntry entry in history)
        {
            await journal.WriteAsync(entry);
        }
        long outgoingPosition = await journal.WriteAsync(outgoing);

        ClaudeTranscriptBuilder builder = new(journal, new ClaudeEntryToMessageTransmuter());
        List<ClaudeMessage> messages = await builder.BuildAsync(outgoing, outgoingPosition, historyClip: null, CancellationToken.None);

        using JsonDocument wire = JsonDocument.Parse(JsonSerializer.Serialize(messages, ClaudeRequestGatewayConnection.SerializerOptions));
        return wire.RootElement.Clone();
    }

    private static ClaudeToolUse ToolUse(string id) => new("claude", id, "read_file", """{"path":"x"}""", "msg-1", DateTimeOffset.UnixEpoch, "claude-test");

    [Fact]
    public async Task MultiToolHistoryReplaysAsAlternatingMessages()
    {
        JsonElement messages = await BuildWireMessagesAsync(
            [
                new ClaudeEfferent("user", "read a and b"),
                ToolUse("tu-a"),
                ToolUse("tu-b"),
                new ClaudeToolResult("filesystem", "tu-a", "a body"),
                new ClaudeToolResult("filesystem", "tu-b", "b missing", IsError: true),
                new ClaudeAfferent("claude", "a has a body, b is missing", "msg-2", DateTimeOffset.UnixEpoch, "claude-test"),
            ],
            new ClaudeEfferent("user", "thanks"));

        Assert.Equal(
            ["user", "assistant", "user", "assistant", "user"],
            messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));

        Assert.Equal(["tu-a", "tu-b"], messages[1].GetProperty("content").EnumerateArray().Select(b => b.GetProperty("id").GetString()));
        Assert.Equal(["tu-a", "tu-b"], messages[2].GetProperty("content").EnumerateArray().Select(b => b.GetProperty("tool_use_id").GetString()));
        Assert.True(messages[2].GetProperty("content")[1].GetProperty("is_error").GetBoolean());
        Assert.Equal("thanks", messages[4].GetProperty("content").GetString());
    }

    [Fact]
    public async Task LateDuplicateToolResultIsNotReplayed()
    {
        // The gateway answered tu-a with a timeout error; the real result arrived after the turn ended.
        JsonElement messages = await BuildWireMessagesAsync(
            [
                new ClaudeEfferent("user", "read a"),
                ToolUse("tu-a"),
                new ClaudeToolResult("claude", "tu-a", "timed out", IsError: true),
                new ClaudeAfferent("claude", "the read timed out", "msg-2", DateTimeOffset.UnixEpoch, "claude-test"),
                new ClaudeToolResult("filesystem", "tu-a", "a body"),
            ],
            new ClaudeEfferent("user", "try again"));

        Assert.Equal(
            ["user", "assistant", "user", "assistant", "user"],
            messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("timed out", messages[2].GetProperty("content")[0].GetProperty("content").GetString());
        Assert.Equal("try again", messages[4].GetProperty("content").GetString());
    }

    [Fact]
    public async Task AdjacentTextAndBlockMessagesMergeIntoOneBlockArray()
    {
        // A turn whose tool loop ended without a final answer leaves tool results directly before the next prompt.
        JsonElement messages = await BuildWireMessagesAsync(
            [
                new ClaudeEfferent("user", "read a"),
                ToolUse("tu-a"),
                new ClaudeToolResult("filesystem", "tu-a", "a body"),
            ],
            new ClaudeEfferent("user", "still there?"));

        Assert.Equal(["user", "assistant", "user"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));

        JsonElement merged = messages[2].GetProperty("content");
        Assert.Equal(["tool_result", "text"], merged.EnumerateArray().Select(b => b.GetProperty("type").GetString()));
        Assert.Equal("still there?", merged[1].GetProperty("text").GetString());
    }
}
