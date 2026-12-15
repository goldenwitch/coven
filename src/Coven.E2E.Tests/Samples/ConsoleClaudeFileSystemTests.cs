// SPDX-License-Identifier: BUSL-1.1

using Coven.Agents;
using Coven.Agents.Claude;
using Coven.Agents.FileSystem;
using Coven.Chat;
using Coven.Chat.Console;
using Coven.Core.Covenants;
using Coven.FileSystem;
using Coven.FileSystem.Posix;
using Coven.Testing.Harness;
using Coven.Testing.Harness.Assertions;
using Coven.Testing.Harness.Scripting;
using Xunit;

namespace Coven.E2E.Tests.Samples;

/// <summary>
/// E2E tests for sample 02 (console + Claude + FileSystem companion + POSIX daemon).
/// Scripted tool turns run through the real Claude request gateway, so the full loop is exercised:
/// prompt → tool_use → covenant → FileRead → FileContent/FileFailure → tool_result → final response.
/// </summary>
public sealed class ConsoleClaudeFileSystemTests : IDisposable
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);
    private readonly string _root;

    public ConsoleClaudeFileSystemTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"coven-claude-fs-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    private E2ETestHost BuildHost()
    {
        return new E2ETestHostBuilder()
            .UseVirtualConsole()
            .UseVirtualClaude()
            .ConfigureCoven(coven =>
            {
                ConsoleClientConfig consoleConfig = new()
                {
                    InputSender = "console",
                    OutputSender = "BOT"
                };

                ClaudeClientConfig claudeConfig = new()
                {
                    ApiKey = "test-key",
                    Model = "claude-sonnet-4-20250514"
                };

                coven.Services.AddFileSystemCompanion();

                BranchManifest chat = coven.UseConsoleChat(consoleConfig);
                BranchManifest agents = coven.UseClaudeAgents(claudeConfig, reg => reg.EnableTools());
                BranchManifest filesystem = coven.UsePosixFileSystem(_root);

                coven.Covenant()
                    .Connect(chat)
                    .Connect(agents)
                    .Connect(filesystem)
                    .Routes(c =>
                    {
                        c.Route<ChatAfferent, AgentPrompt>(
                            (msg, ct) => Task.FromResult(new AgentPrompt(msg.Sender, msg.Text)));

                        c.Route<AgentResponse, ChatEfferent>(
                            (r, ct) => Task.FromResult(new ChatEfferent("BOT", r.Text)));

                        c.RouteFileSystemTools();

                        c.Terminal<AgentThought>();
                    });
            })
            .Build();
    }

    private void WriteFile(string relativePath, string content)
        => File.WriteAllText(Path.Combine(_root, relativePath), content);

    /// <summary>
    /// Claude asks to read a file; its content goes back as the tool_result and the final answer reaches the console.
    /// </summary>
    [Fact]
    public async Task ToolCallReadsFileAndFinalAnswerReachesConsole()
    {
        WriteFile("notes.txt", "the secret is 42");

        await using E2ETestHost host = BuildHost();
        host.Claude.EnqueueToolUseResponse(new ScriptedClaudeToolUse("tu-1", "read_file", """{"path":"notes.txt"}"""));
        host.Claude.EnqueueResponse("The notes say the secret is 42.");
        await host.StartAsync();

        await host.Console.SendInputAsync("What is in notes.txt?");
        await host.Console.WaitForOutputContainingAsync("The notes say the secret is 42.", _timeout);

        ClaudeSentToolResult result = Assert.Single(host.Claude.SentToolResults);
        Assert.Equal(new ClaudeSentToolResult("tu-1", "the secret is 42", IsError: false), result);

        IReadOnlyList<FileSystemEntry> fsEntries = await host.Journals.GetEntriesAsync<FileSystemEntry>();
        Assert.Contains(fsEntries, e => e is FileRead { CorrelationId: "tu-1", Path: "notes.txt" });
        Assert.Contains(fsEntries, e => e is FileContent { CorrelationId: "tu-1" });
    }

    /// <summary>
    /// A FileFailure from the daemon goes back to Claude as a tool_result with is_error set.
    /// </summary>
    [Fact]
    public async Task FileFailureBecomesErrorToolResult()
    {
        await using E2ETestHost host = BuildHost();
        host.Claude.EnqueueToolUseResponse(new ScriptedClaudeToolUse("tu-missing", "read_file", """{"path":"missing.txt"}"""));
        host.Claude.EnqueueResponse("That file does not exist.");
        await host.StartAsync();

        await host.Console.SendInputAsync("Read missing.txt");
        await host.Console.WaitForOutputContainingAsync("That file does not exist.", _timeout);

        ClaudeSentToolResult result = Assert.Single(host.Claude.SentToolResults);
        Assert.Equal("tu-missing", result.ToolUseId);
        Assert.True(result.IsError);
        Assert.Contains("NotFound", result.Content, StringComparison.Ordinal);
    }

    /// <summary>
    /// A hallucinated tool name gets an error tool_result straight away; nothing is routed and nothing hangs.
    /// </summary>
    [Fact]
    public async Task UnknownToolGetsErrorToolResultWithoutHanging()
    {
        await using E2ETestHost host = BuildHost();
        host.Claude.EnqueueToolUseResponse(new ScriptedClaudeToolUse("tu-write", "write_file", """{"path":"x.txt","content":"hi"}"""));
        host.Claude.EnqueueResponse("I can only read files.");
        await host.StartAsync();

        await host.Console.SendInputAsync("Write x.txt");
        await host.Console.WaitForOutputContainingAsync("I can only read files.", _timeout);

        ClaudeSentToolResult result = Assert.Single(host.Claude.SentToolResults);
        Assert.Equal("tu-write", result.ToolUseId);
        Assert.True(result.IsError);
        Assert.Contains("write_file", result.Content, StringComparison.Ordinal);

        IReadOnlyList<FileSystemEntry> fsEntries = await host.Journals.GetEntriesAsync<FileSystemEntry>();
        Assert.Empty(fsEntries);
    }

    /// <summary>
    /// Several tool_use blocks in one assistant turn are all routed and all answered in one follow-up request.
    /// </summary>
    [Fact]
    public async Task ParallelToolUsesInOneTurnAreAllAnswered()
    {
        WriteFile("a.txt", "alpha");
        WriteFile("b.txt", "beta");

        await using E2ETestHost host = BuildHost();
        host.Claude.EnqueueToolUseResponse(
            new ScriptedClaudeToolUse("tu-a", "read_file", """{"path":"a.txt"}"""),
            new ScriptedClaudeToolUse("tu-b", "read_file", """{"path":"b.txt"}"""),
            new ScriptedClaudeToolUse("tu-c", "read_file", """{"path":"c.txt"}"""));
        host.Claude.EnqueueResponse("a is alpha, b is beta, c is missing.");
        await host.StartAsync();

        await host.Console.SendInputAsync("Read a, b and c");
        await host.Console.WaitForOutputContainingAsync("a is alpha, b is beta, c is missing.", _timeout);

        IReadOnlyList<ClaudeSentToolResult> results = host.Claude.SentToolResults;
        Assert.Equal(3, results.Count);
        Assert.Contains(new ClaudeSentToolResult("tu-a", "alpha", IsError: false), results);
        Assert.Contains(new ClaudeSentToolResult("tu-b", "beta", IsError: false), results);
        Assert.Contains(results, r => r is { ToolUseId: "tu-c", IsError: true });
        Assert.Equal(0, host.Claude.PendingResponseCount);
    }
}
