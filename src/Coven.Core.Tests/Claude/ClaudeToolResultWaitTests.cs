// SPDX-License-Identifier: BUSL-1.1

using System.Text.Json;
using Coven.Agents;
using Coven.Agents.Claude;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Coven.Core.Tests.Claude.ClaudeGatewayTestBed;

namespace Coven.Core.Tests.Claude;

/// <summary>
/// Covers how <see cref="ClaudeRequestGatewayConnection"/> waits for tool results:
/// per-call timeout, concurrent collection, and cancellation.
/// </summary>
public sealed class ClaudeToolResultWaitTests
{
    private static readonly ToolDefinition _readFile = new("read_file", "Read a file", """{"type":"object","properties":{"path":{"type":"string"}}}""");

    private static ClaudeMessagesResponse TwoReadsThenText(int requestIndex) => requestIndex == 0
        ? Response(
            ToolUseBlock("tu-a", "read_file", """{"path":"a.txt"}"""),
            ToolUseBlock("tu-b", "read_file", """{"path":"b.txt"}"""))
        : TextResponse("done");

    [Fact]
    public async Task UnansweredToolCallBecomesErrorToolResultAfterTimeout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        using ClaudeGatewayTestBed bed = new(
            TwoReadsThenText,
            [_readFile],
            config => config.ToolResultTimeout = TimeSpan.FromMilliseconds(200));
        Task covenant = bed.AnswerToolUsesAsync(
            t => t.ToolUseId == "tu-a" ? new ClaudeToolResult("filesystem", "tu-a", "a body") : null,
            cts.Token);

        await bed.SendPromptAsync("read a and b", cts.Token);
        await cts.CancelAsync();
        await covenant;

        CapturedClaudeRequest followUp = bed.Handler.Requests[1];
        Assert.Equal("a body", ToolResultFor(followUp, "tu-a").GetProperty("content").GetString());
        JsonElement timedOut = ToolResultFor(followUp, "tu-b");
        Assert.True(timedOut.GetProperty("is_error").GetBoolean());
        Assert.Contains("returned no result", timedOut.GetProperty("content").GetString(), StringComparison.Ordinal);

        // The error result is journaled so later transcripts pair every tool_use with a result.
        Assert.Contains(bed.Journal.ReadAll(), e => e is ClaudeToolResult { ToolUseId: "tu-b", IsError: true });
        Assert.Contains(bed.Journal.ReadAll(), e => e is ClaudeAfferent { Text: "done" });
    }

    [Fact]
    public async Task ParallelToolCallsAreAwaitedConcurrently()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        WaitObservingScrivener? observer = null;
        using ClaudeGatewayTestBed bed = new(
            TwoReadsThenText,
            [_readFile],
            decorateGatewayJournal: inner => observer = new WaitObservingScrivener(inner, expectedConcurrentWaits: 2));

        // Answer only once both waits are in flight, last call first. One-at-a-time collection never gets there.
        Task covenant = Task.Run(async () =>
        {
            await observer!.ToolResultWaitsRegistered.WaitAsync(cts.Token);
            await bed.Journal.WriteAsync(new ClaudeToolResult("filesystem", "tu-b", "b body"), cts.Token);
            await bed.Journal.WriteAsync(new ClaudeToolResult("filesystem", "tu-a", "a body"), cts.Token);
        }, cts.Token);

        await bed.SendPromptAsync("read a and b", cts.Token);
        await covenant;

        CapturedClaudeRequest followUp = bed.Handler.Requests[1];
        Assert.Equal("a body", ToolResultFor(followUp, "tu-a").GetProperty("content").GetString());
        Assert.Equal("b body", ToolResultFor(followUp, "tu-b").GetProperty("content").GetString());
    }

    [Fact]
    public async Task SessionCancellationIsNotReportedAsToolTimeout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        using ClaudeGatewayTestBed bed = new(TwoReadsThenText, [_readFile], config => config.ToolResultTimeout = Timeout.InfiniteTimeSpan);

        Task send = bed.SendPromptAsync("read a and b", cts.Token);
        await bed.Journal.WaitForAsync<ClaudeToolUse>(0, t => t.ToolUseId == "tu-b", cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.DoesNotContain(bed.Journal.ReadAll(), e => e is ClaudeToolResult);
        Assert.Single(bed.Handler.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void NonPositiveToolResultTimeoutIsRejected(int milliseconds)
    {
        ClaudeClientConfig config = new()
        {
            ApiKey = ApiKey,
            Model = Model,
            ToolResultTimeout = TimeSpan.FromMilliseconds(milliseconds)
        };

        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddClaudeAgents(config));
    }
}
