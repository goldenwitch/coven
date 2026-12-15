// SPDX-License-Identifier: BUSL-1.1

using Coven.Core.Builder;
using Coven.Core.Covenants;
using Coven.Core.Daemonology;

namespace Coven.Agents.Claude;

/// <summary>
/// CovenServiceBuilder extension methods for Claude agents integration with declarative covenants.
/// </summary>
public static class ClaudeCovenBuilderExtensions
{
    /// <summary>
    /// Adds Claude agents integration and returns a manifest for declarative covenant configuration.
    /// </summary>
    /// <param name="coven">The coven builder.</param>
    /// <param name="config">Claude client configuration.</param>
    /// <returns>A manifest declaring what the Claude branch produces and consumes.</returns>
    public static BranchManifest UseClaudeAgents(this CovenServiceBuilder coven, ClaudeClientConfig config)
        => UseClaudeAgents(coven, config, null);

    /// <summary>
    /// Adds Claude agents integration with optional streaming or tool-calling configuration
    /// and returns a manifest for declarative covenant configuration.
    /// </summary>
    /// <param name="coven">The coven builder.</param>
    /// <param name="config">Claude client configuration.</param>
    /// <param name="configure">Optional callback to enable streaming (<see cref="ClaudeRegistration.EnableStreaming"/>) or tool calling (<see cref="ClaudeRegistration.EnableTools"/>).</param>
    /// <returns>A manifest declaring what the Claude branch produces and consumes.</returns>
    /// <remarks>
    /// <para>The Claude agents branch (non-streaming):</para>
    /// <list type="bullet">
    /// <item><description>Produces: <see cref="AgentResponse"/>, <see cref="AgentThought"/></description></item>
    /// <item><description>Consumes: <see cref="AgentPrompt"/></description></item>
    /// <item><description>Requires: <see cref="ContractDaemon"/> (Claude agent daemon)</description></item>
    /// </list>
    /// <para>When streaming is enabled, also produces:</para>
    /// <list type="bullet">
    /// <item><description><see cref="AgentAfferentChunk"/> (response chunks)</description></item>
    /// <item><description><see cref="AgentAfferentThoughtChunk"/> (thought chunks)</description></item>
    /// </list>
    /// <para>When tools are enabled (non-streaming only):</para>
    /// <list type="bullet">
    /// <item><description>Produces: <see cref="AgentToolCall"/> (one per tool_use block; <c>CorrelationId</c> is the tool_use id)</description></item>
    /// <item><description>Consumes: <see cref="AgentToolResult"/> and <see cref="AgentToolFailure"/> (sent back to Claude as tool_result; failures with <c>is_error</c>)</description></item>
    /// </list>
    /// <para>The tools offered to Claude are every <see cref="ToolDefinition"/> registered in the service collection.</para>
    /// </remarks>
    public static BranchManifest UseClaudeAgents(
        this CovenServiceBuilder coven,
        ClaudeClientConfig config,
        Action<ClaudeRegistration>? configure)
    {
        ArgumentNullException.ThrowIfNull(coven);
        ArgumentNullException.ThrowIfNull(config);

        // Capture streaming state before registration
        ClaudeRegistration registration = new();
        configure?.Invoke(registration);

        // Register Claude services using existing extension
        coven.Services.AddClaudeAgents(config, configure);

        // Build produces set based on streaming configuration
        HashSet<Type> produces = [typeof(AgentResponse), typeof(AgentThought)];
        if (registration.StreamingEnabled)
        {
            produces.Add(typeof(AgentAfferentChunk));
            produces.Add(typeof(AgentAfferentThoughtChunk));
        }
        if (registration.ToolsEnabled)
        {
            produces.Add(typeof(AgentToolCall));
        }

        // Build consumes set based on tool configuration
        HashSet<Type> consumes = [typeof(AgentPrompt)];
        if (registration.ToolsEnabled)
        {
            consumes.Add(typeof(AgentToolResult));
            consumes.Add(typeof(AgentToolFailure));
        }

        // Return manifest for covenant connection
        return new BranchManifest(
            Name: "ClaudeAgents",
            JournalEntryType: typeof(AgentEntry),
            Produces: produces,
            Consumes: consumes,
            RequiredDaemons: [typeof(ContractDaemon)]);
    }
}
