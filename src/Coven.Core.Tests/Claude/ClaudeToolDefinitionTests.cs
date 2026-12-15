// SPDX-License-Identifier: BUSL-1.1

using System.Text.Json;
using Coven.Agents;
using Coven.Agents.Claude;
using Xunit;

namespace Coven.Core.Tests.Claude;

/// <summary>
/// Covers <see cref="ClaudeRequestGatewayConnection.BuildToolDefinitions"/>: how registered tools reach the wire.
/// </summary>
public sealed class ClaudeToolDefinitionTests
{
    [Fact]
    public void SchemaIsParsedAndSerializedAsSnakeCaseInputSchema()
    {
        ToolDefinition tool = new("read_file", "Read a file", """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");

        ClaudeToolDefinition definition = Assert.Single(ClaudeRequestGatewayConnection.BuildToolDefinitions([tool]));
        using JsonDocument wire = JsonDocument.Parse(JsonSerializer.Serialize(definition, ClaudeRequestGatewayConnection.SerializerOptions));

        Assert.Equal("read_file", wire.RootElement.GetProperty("name").GetString());
        Assert.Equal("Read a file", wire.RootElement.GetProperty("description").GetString());
        JsonElement schema = wire.RootElement.GetProperty("input_schema");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("path", schema.GetProperty("required")[0].GetString());
    }

    [Fact]
    public void MissingSchemaAdvertisesEmptyObjectSchema()
    {
        ClaudeToolDefinition definition = Assert.Single(ClaudeRequestGatewayConnection.BuildToolDefinitions([new ToolDefinition("ping")]));
        using JsonDocument wire = JsonDocument.Parse(JsonSerializer.Serialize(definition, ClaudeRequestGatewayConnection.SerializerOptions));

        Assert.False(wire.RootElement.TryGetProperty("description", out _));
        JsonElement schema = wire.RootElement.GetProperty("input_schema");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Empty(schema.GetProperty("properties").EnumerateObject());
    }

    [Fact]
    public void InvalidSchemaFailsFastNamingTheTool()
    {
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
            () => ClaudeRequestGatewayConnection.BuildToolDefinitions([new ToolDefinition("broken", InputSchema: "{ not json")]));

        Assert.Contains("'broken'", ex.Message, StringComparison.Ordinal);
        Assert.IsType<JsonException>(ex.InnerException, exactMatch: false);
    }
}
