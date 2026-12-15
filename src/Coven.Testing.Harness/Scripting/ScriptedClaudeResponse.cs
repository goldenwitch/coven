// SPDX-License-Identifier: BUSL-1.1

namespace Coven.Testing.Harness.Scripting;

/// <summary>
/// Base interface for scripted Claude responses used in testing.
/// </summary>
public interface IScriptedClaudeResponse
{
    /// <summary>
    /// Gets the model name to use for this response.
    /// </summary>
    string Model { get; }
}

/// <summary>
/// A complete (non-streaming) response from Claude.
/// </summary>
/// <param name="Content">The full response content.</param>
/// <param name="Model">The model name (defaults to claude-sonnet-4-20250514).</param>
public sealed record ScriptedClaudeCompleteResponse(string Content, string Model = "claude-sonnet-4-20250514") : IScriptedClaudeResponse;

/// <summary>
/// A streaming response from Claude, delivered as a sequence of chunks.
/// </summary>
/// <param name="Chunks">The response content split into chunks.</param>
/// <param name="Model">The model name (defaults to claude-sonnet-4-20250514).</param>
public sealed record ScriptedClaudeStreamingResponse(IReadOnlyList<string> Chunks, string Model = "claude-sonnet-4-20250514") : IScriptedClaudeResponse;

/// <summary>
/// A streaming response with thinking chunks followed by response chunks.
/// </summary>
/// <param name="ThinkingChunks">The thinking/reasoning content chunks.</param>
/// <param name="ResponseChunks">The response content chunks.</param>
/// <param name="Model">The model name (defaults to claude-sonnet-4-20250514).</param>
public sealed record ScriptedClaudeStreamingWithThinkingResponse(
    IReadOnlyList<string> ThinkingChunks,
    IReadOnlyList<string> ResponseChunks,
    string Model = "claude-sonnet-4-20250514") : IScriptedClaudeResponse;

/// <summary>
/// A tool_use content block in a scripted Claude turn.
/// </summary>
/// <param name="Id">The tool_use id Claude assigns to the call.</param>
/// <param name="Name">The tool name Claude asks for (need not be registered, to script hallucinated tools).</param>
/// <param name="InputJson">The tool input as a JSON object.</param>
public sealed record ScriptedClaudeToolUse(string Id, string Name, string InputJson = "{}");

/// <summary>
/// An assistant turn that asks for one or more tools (parallel tool calls when more than one).
/// The turn is played through the real request gateway, so tool routing, unknown-tool handling and
/// result collection run as in production; the next scripted response answers the tool results.
/// </summary>
/// <param name="ToolUses">The tool_use blocks, in order.</param>
/// <param name="Text">Optional text block preceding the tool calls.</param>
/// <param name="Model">The model name (defaults to claude-sonnet-4-20250514).</param>
public sealed record ScriptedClaudeToolUseResponse(
    IReadOnlyList<ScriptedClaudeToolUse> ToolUses,
    string? Text = null,
    string Model = "claude-sonnet-4-20250514") : IScriptedClaudeResponse;

/// <summary>
/// A tool_result block the gateway sent back to Claude.
/// </summary>
/// <param name="ToolUseId">The tool_use id the result answers.</param>
/// <param name="Content">The result content.</param>
/// <param name="IsError">Whether the result was marked <c>is_error</c>.</param>
public sealed record ClaudeSentToolResult(string ToolUseId, string Content, bool IsError);
