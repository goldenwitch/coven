// SPDX-License-Identifier: BUSL-1.1

using System.Text.Json;
using Coven.Agents.Claude;
using Xunit;

namespace Coven.Core.Tests.Claude;

/// <summary>
/// Covers <see cref="ClaudeMessageContentConverter"/>: message content must be a bare string or a bare block array on the wire.
/// </summary>
public sealed class ClaudeMessageContentConverterTests
{
    private static string Serialize(ClaudeMessage message)
        => JsonSerializer.Serialize(message, ClaudeRequestGatewayConnection.SerializerOptions);

    private static ClaudeMessage Deserialize(string json)
        => JsonSerializer.Deserialize<ClaudeMessage>(json, ClaudeRequestGatewayConnection.SerializerOptions)!;

    [Fact]
    public void TextContentRoundTripsAsBareString()
    {
        const string json = """{"role":"user","content":"hello"}""";

        Assert.Equal(json, Serialize(new ClaudeMessage { Role = "user", Content = ClaudeMessageContent.FromText("hello") }));

        ClaudeMessageContent.Text text = Assert.IsType<ClaudeMessageContent.Text>(Deserialize(json).Content);
        Assert.Equal("hello", text.Value);
    }

    [Fact]
    public void ToolBlocksRoundTripAsSnakeCaseArrayWithNullsOmitted()
    {
        using JsonDocument input = JsonDocument.Parse("""{"path":"a.txt"}""");
        ClaudeMessage assistant = new()
        {
            Role = "assistant",
            Content = ClaudeMessageContent.FromBlocks(
            [
                new ClaudeContentBlock { Type = "tool_use", Id = "tu-1", Name = "read_file", Input = input.RootElement.Clone() }
            ])
        };
        ClaudeMessage user = new()
        {
            Role = "user",
            Content = ClaudeMessageContent.FromBlocks(
            [
                new ClaudeContentBlock { Type = "tool_result", ToolUseId = "tu-1", Content = "missing", IsError = true },
                new ClaudeContentBlock { Type = "tool_result", ToolUseId = "tu-2", Content = "ok" }
            ])
        };

        const string assistantJson = """{"role":"assistant","content":[{"type":"tool_use","id":"tu-1","name":"read_file","input":{"path":"a.txt"}}]}""";
        const string userJson = """{"role":"user","content":[{"type":"tool_result","tool_use_id":"tu-1","content":"missing","is_error":true},{"type":"tool_result","tool_use_id":"tu-2","content":"ok"}]}""";
        Assert.Equal(assistantJson, Serialize(assistant));
        Assert.Equal(userJson, Serialize(user));

        ClaudeContentBlock toolUse = Assert.Single(Assert.IsType<ClaudeMessageContent.Blocks>(Deserialize(assistantJson).Content).Items);
        Assert.Equal("read_file", toolUse.Name);
        Assert.Equal("a.txt", toolUse.Input!.Value.GetProperty("path").GetString());

        List<ClaudeContentBlock> results = Assert.IsType<ClaudeMessageContent.Blocks>(Deserialize(userJson).Content).Items;
        Assert.Equal(["tu-1", "tu-2"], results.Select(r => r.ToolUseId));
        Assert.Equal([true, null], results.Select(r => r.IsError));
    }

    [Fact]
    public void NonStringNonArrayContentIsRejected()
    {
        Assert.Throws<JsonException>(() => Deserialize("""{"role":"user","content":42}"""));
    }
}
