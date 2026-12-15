// SPDX-License-Identifier: BUSL-1.1

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Coven.Core;
using Coven.Transmutation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Coven.Agents.Claude;

/// <summary>
/// Request/response (non-streaming) gateway to the Claude Messages API, including the tool-call loop.
/// </summary>
/// <remarks>
/// The HTTP transport is injected as a keyed <see cref="HttpClient"/> (<see cref="HttpClientKey"/>) so the
/// gateway's own logic can be exercised against a stubbed handler. Authentication and versioning headers
/// are applied per request, so the injected client needs no pre-configuration.
/// </remarks>
internal sealed class ClaudeRequestGatewayConnection(
    ClaudeClientConfig configuration,
    [FromKeyedServices("Coven.InternalClaudeScrivener")] IScrivener<ClaudeEntry> journal,
    ILogger<ClaudeRequestGatewayConnection> logger,
    IClaudeTranscriptBuilder transcriptBuilder,
    ITransmuter<ClaudeClientConfig, ClaudeRequestOptions> responseOptionsTransmuter,
    IEnumerable<ToolDefinition> tools,
    ClaudeRegistration registration,
    [FromKeyedServices(ClaudeRequestGatewayConnection.HttpClientKey)] HttpClient httpClient) : IClaudeGatewayConnection
{
    /// <summary>DI key of the <see cref="HttpClient"/> used to call the Messages API.</summary>
    internal const string HttpClientKey = "Coven.InternalClaudeHttpClient";

    internal const string AnthropicVersion = "2023-06-01";

    internal static JsonSerializerOptions SerializerOptions { get; } = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly ClaudeClientConfig _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly IScrivener<ClaudeEntry> _journal = journal ?? throw new ArgumentNullException(nameof(journal));
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly IClaudeTranscriptBuilder _transcriptBuilder = transcriptBuilder ?? throw new ArgumentNullException(nameof(transcriptBuilder));
    private readonly ITransmuter<ClaudeClientConfig, ClaudeRequestOptions> _responseOptionsTransmuter = responseOptionsTransmuter ?? throw new ArgumentNullException(nameof(responseOptionsTransmuter));
    private readonly List<ClaudeToolDefinition> _tools = registration.ToolsEnabled ? BuildToolDefinitions(tools) : [];
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    public Task ConnectAsync()
    {
        ClaudeLog.Connected(_logger);
        return Task.CompletedTask;
    }

    public async Task SendAsync(ClaudeEfferent outgoing, long outgoingPosition, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        List<ClaudeMessage> messages = await _transcriptBuilder.BuildAsync(outgoing, outgoingPosition, _configuration.HistoryClip, cancellationToken).ConfigureAwait(false);
        ClaudeLog.OutboundSendStart(_logger, messages.Count);

        ClaudeRequestOptions options = await _responseOptionsTransmuter.Transmute(_configuration, cancellationToken).ConfigureAwait(false);

        // Tool call loop: send, handle tool_use, wait for results, repeat
        const int maxToolRoundTrips = 25;
        int toolRoundTrips = 0;
        while (true)
        {
            ClaudeMessagesResponse messagesResponse = await SendRequestAsync(messages, options, cancellationToken).ConfigureAwait(false);

            string messageId = messagesResponse.Id ?? Guid.NewGuid().ToString("N");
            string model = messagesResponse.Model ?? _configuration.Model;
            DateTimeOffset timestamp = DateTimeOffset.UtcNow;

            // Extract thinking content if present
            string? thinkingText = ExtractThinkingText(messagesResponse);
            if (!string.IsNullOrEmpty(thinkingText))
            {
                ClaudeThought thought = new(
                    Sender: "claude",
                    Text: thinkingText,
                    MessageId: messageId,
                    Timestamp: timestamp,
                    Model: model);
                await _journal.WriteAsync(thought, cancellationToken).ConfigureAwait(false);
            }

            // Check for tool use
            List<ClaudeContentBlock> toolUseBlocks = ExtractToolUseBlocks(messagesResponse);
            if (toolUseBlocks.Count > 0)
            {
                // Write tool use entries to journal (session pump will route via covenant).
                // Unregistered tool names get an immediate error tool_result instead of a
                // journal round-trip — nothing downstream routes them, and waiting would hang.
                long? firstToolUsePos = null;
                List<ClaudeToolUse> pendingToolUses = [];
                List<ClaudeContentBlock> toolResultBlocks = [];
                foreach (ClaudeContentBlock block in toolUseBlocks)
                {
                    string toolUseId = block.Id ?? throw new InvalidOperationException("Claude returned a tool_use block without an id.");
                    string toolName = block.Name ?? throw new InvalidOperationException("Claude returned a tool_use block without a name.");
                    if (!_tools.Any(t => string.Equals(t.Name, toolName, StringComparison.Ordinal)))
                    {
                        ClaudeLog.UnknownToolRequested(_logger, toolName, toolUseId);
                        toolResultBlocks.Add(new ClaudeContentBlock
                        {
                            Type = "tool_result",
                            ToolUseId = toolUseId,
                            Content = $"Unknown tool '{toolName}'. Only the provided tools may be used.",
                            IsError = true
                        });
                        continue;
                    }

                    string argumentsJson = block.Input.HasValue
                        ? block.Input.Value.GetRawText()
                        : "{}";
                    ClaudeToolUse toolUseEntry = new(
                        Sender: "claude",
                        ToolUseId: toolUseId,
                        ToolName: toolName,
                        ArgumentsJson: argumentsJson,
                        MessageId: messageId,
                        Timestamp: timestamp,
                        Model: model);
                    long pos = await _journal.WriteAsync(toolUseEntry, cancellationToken).ConfigureAwait(false);
                    firstToolUsePos ??= pos;
                    pendingToolUses.Add(toolUseEntry);
                }

                // Append assistant message with tool_use content to conversation
                List<ClaudeContentBlock> assistantContent = [.. messagesResponse.Content!];
                messages.Add(new ClaudeMessage { Role = "assistant", Content = ClaudeMessageContent.FromBlocks(assistantContent) });

                // Wait for all tool results (routed back via covenant → session pump) concurrently,
                // so each call's timeout runs from the same moment and results are taken as they arrive.
                ClaudeToolResult[] results = firstToolUsePos is long afterPosition
                    ? await Task.WhenAll(pendingToolUses.Select(
                        toolUse => WaitForToolResultAsync(afterPosition - 1, toolUse, cancellationToken))).ConfigureAwait(false)
                    : [];
                foreach (ClaudeToolResult result in results)
                {
                    toolResultBlocks.Add(new ClaudeContentBlock
                    {
                        Type = "tool_result",
                        ToolUseId = result.ToolUseId,
                        Content = result.Result,
                        IsError = result.IsError ? true : null
                    });
                }

                // Append tool results as user message
                messages.Add(new ClaudeMessage { Role = "user", Content = ClaudeMessageContent.FromBlocks(toolResultBlocks) });

                // Continue loop — send again with tool results
                if (++toolRoundTrips > maxToolRoundTrips)
                {
                    throw new InvalidOperationException(
                        $"Claude tool call loop exceeded {maxToolRoundTrips} round-trips. Terminating to prevent infinite loop.");
                }
                continue;
            }

            // No tool calls — write final response
            string textContent = ExtractTextContent(messagesResponse);
            ClaudeAfferent afferent = new(
                Sender: "claude",
                Text: textContent,
                MessageId: messageId,
                Timestamp: timestamp,
                Model: model);
            await _journal.WriteAsync(afferent, cancellationToken).ConfigureAwait(false);

            ClaudeLog.OutboundSendSucceeded(_logger);
            return;
        }
    }

    /// <summary>
    /// Waits for the result of one tool call. If none arrives within <see cref="ClaudeClientConfig.ToolResultTimeout"/>,
    /// journals an error result instead, so the model can react and the transcript stays well-formed.
    /// </summary>
    private async Task<ClaudeToolResult> WaitForToolResultAsync(long afterPosition, ClaudeToolUse toolUse, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_configuration.ToolResultTimeout);
        try
        {
            (_, ClaudeToolResult result) = await _journal.WaitForAsync<ClaudeToolResult>(
                afterPosition,
                r => r.ToolUseId == toolUse.ToolUseId,
                timeout.Token).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ClaudeLog.ToolResultTimedOut(_logger, toolUse.ToolName, toolUse.ToolUseId, _configuration.ToolResultTimeout);
            ClaudeToolResult timedOut = new(
                Sender: "claude",
                ToolUseId: toolUse.ToolUseId,
                Result: $"Tool '{toolUse.ToolName}' returned no result within {_configuration.ToolResultTimeout}.",
                IsError: true);
            await _journal.WriteAsync(timedOut, cancellationToken).ConfigureAwait(false);
            return timedOut;
        }
    }

    /// <summary>Creates the default transport registered under <see cref="HttpClientKey"/>.</summary>
    internal static HttpClient CreateDefaultHttpClient() => new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    private async Task<ClaudeMessagesResponse> SendRequestAsync(
        List<ClaudeMessage> messages,
        ClaudeRequestOptions options,
        CancellationToken cancellationToken)
    {
        ClaudeMessagesRequest request = new()
        {
            Model = _configuration.Model,
            Messages = messages,
            MaxTokens = options.MaxTokens ?? 4096,
            System = options.System,
            Temperature = options.Temperature,
            TopP = options.TopP,
            TopK = options.TopK,
            StopSequences = options.StopSequences,
            Thinking = options.Thinking,
            Tools = _tools.Count > 0 ? _tools : null
        };

        string path = BuildPath();
        using HttpRequestMessage httpRequest = new(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(request, SerializerOptions), Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("x-api-key", _configuration.ApiKey);
        httpRequest.Headers.Add("anthropic-version", AnthropicVersion);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using HttpResponseMessage response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        string responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ClaudeMessagesResponse>(responseBody, SerializerOptions)
            ?? throw new InvalidOperationException("Failed to deserialize Claude response.");
    }

    private string BuildPath()
    {
        string baseUrl = _configuration.Endpoint?.ToString()?.TrimEnd('/') ?? "https://api.anthropic.com";
        return $"{baseUrl}/v1/messages";
    }

    /// <summary>
    /// Converts registered tool definitions to Claude's wire format. The Messages API requires an
    /// <c>input_schema</c> for every tool, so a tool without one advertises an empty object schema.
    /// A schema that is not valid JSON fails fast, naming the tool.
    /// </summary>
    internal static List<ClaudeToolDefinition> BuildToolDefinitions(IEnumerable<ToolDefinition> tools)
    {
        List<ClaudeToolDefinition> definitions = [];
        foreach (ToolDefinition tool in tools)
        {
            JsonElement inputSchema;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(tool.InputSchema ?? EmptyObjectSchema);
                inputSchema = doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Tool '{tool.Name}' has an InputSchema that is not valid JSON.", ex);
            }
            definitions.Add(new ClaudeToolDefinition
            {
                Name = tool.Name,
                Description = tool.Description,
                InputSchema = inputSchema
            });
        }
        return definitions;
    }

    private const string EmptyObjectSchema = """{"type":"object","properties":{}}""";

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            string errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(
                $"Claude API error {(int)response.StatusCode} {response.ReasonPhrase}: {errorBody}",
                null,
                response.StatusCode);
        }
    }

    private static List<ClaudeContentBlock> ExtractToolUseBlocks(ClaudeMessagesResponse response) =>
        response.Content is null
            ? []
            : [.. response.Content.Where(b => string.Equals(b.Type, "tool_use", StringComparison.OrdinalIgnoreCase))];

    private static string? ExtractThinkingText(ClaudeMessagesResponse response)
    {
        if (response.Content is null)
        {
            return null;
        }

        StringBuilder sb = new();
        foreach (ClaudeContentBlock block in response.Content)
        {
            if (string.Equals(block.Type, "thinking", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(block.Thinking))
            {
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }
                sb.Append(block.Thinking);
            }
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static string ExtractTextContent(ClaudeMessagesResponse response)
    {
        if (response.Content is null)
        {
            return string.Empty;
        }

        StringBuilder sb = new();
        foreach (ClaudeContentBlock block in response.Content)
        {
            if (string.Equals(block.Type, "text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(block.Text))
            {
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }
                sb.Append(block.Text);
            }
        }
        return sb.ToString();
    }
}
