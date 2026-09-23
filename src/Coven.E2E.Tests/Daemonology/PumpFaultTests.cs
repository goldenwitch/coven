// SPDX-License-Identifier: BUSL-1.1

using Coven.Agents;
using Coven.Agents.Claude;
using Coven.Chat;
using Coven.Chat.Console;
using Coven.Core.Covenants;
using Coven.Core.Daemonology;
using Coven.Testing.Harness;
using Xunit;

namespace Coven.E2E.Tests.Daemonology;

/// <summary>
/// A faulted pump has to become a reported daemon failure rather than a silent stall.
/// </summary>
/// <remarks>
/// <para>
/// The hang this covers is specific. A session supervises its pumps with
/// <see cref="Task.WhenAll(Task[])"/>, but most of those pumps tail a journal and only ever
/// end on cancellation. When the gateway pump faults on an API error, <c>WhenAll</c> keeps
/// waiting on the others, the daemon never leaves <c>Running</c>, and the caller sits on a
/// turn that is already dead with nothing to tell them so.
/// </para>
/// <para>
/// <see cref="DaemonPumps.WhenAllOrFirstFault"/> is the fix and is unit tested directly; this
/// is the same guarantee observed from outside, through a real covenant.
/// </para>
/// </remarks>
public sealed class PumpFaultTests
{
    /// <summary>
    /// With no scripted response the virtual gateway throws, standing in for any API error —
    /// a rejected key, a billing failure, a model that no longer exists. The failure must
    /// reach the daemon journal promptly instead of hanging.
    /// </summary>
    [Fact]
    public async Task AFaultedGatewayPumpSurfacesAsADaemonFailure()
    {
        await using E2ETestHost host = new E2ETestHostBuilder()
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

                BranchManifest chat = coven.UseConsoleChat(consoleConfig);
                BranchManifest agents = coven.UseClaudeAgents(claudeConfig);

                coven.Covenant()
                    .Connect(chat)
                    .Connect(agents)
                    .Routes(c =>
                    {
                        c.Route<ChatAfferent, AgentPrompt>(
                            (msg, ct) => Task.FromResult(new AgentPrompt(msg.Sender, msg.Text)));

                        c.Route<AgentResponse, ChatEfferent>(
                            (r, ct) => Task.FromResult(new ChatEfferent("BOT", r.Text)));

                        c.Route<AgentThought, ChatEfferent>(
                            (t, ct) => Task.FromResult(new ChatEfferent("BOT", t.Text)));
                    });
            })
            .Build();

        // Deliberately script nothing: the gateway throws when the prompt arrives.
        await host.StartAsync();

        await host.Console.SendInputAsync("does this work?");

        DaemonEvent failure = await WaitForFailureAsync(host, TimeSpan.FromSeconds(15));

        Assert.Equal("FailureOccurred", failure.GetType().Name);
    }

    // FailureOccurred is internal to Coven.Core, so match on the event's type name.
    private static async Task<DaemonEvent> WaitForFailureAsync(E2ETestHost host, TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            IReadOnlyList<DaemonEvent> events = await host.Journals.GetEntriesAsync<DaemonEvent>();
            DaemonEvent? failure = events.FirstOrDefault(
                e => string.Equals(e.GetType().Name, "FailureOccurred", StringComparison.Ordinal));

            if (failure is not null)
            {
                return failure;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"No daemon failure was reported within {timeout}. "
            + "A faulted gateway pump is being swallowed, so callers will wait forever.");
    }
}
