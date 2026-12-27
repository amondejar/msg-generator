using System.Text.Json.Nodes;
using Stratum.Studio.Assistant;

namespace Stratum.Cli.Mcp;

/// <summary>The MCP's tools for the Studio's assistant: the same definitions and the same code, run in the Studio.</summary>
internal sealed class McpStudioTools(string root, string? packageSource) : IStratumTools
{
    private readonly McpTools tools = new(root, packageSource);
    private readonly Lock gate = new();

    public string Instructions => McpServer.Instructions;

    public IReadOnlyList<AssistantTool> Tools { get; } = [.. McpTools.Definitions().OfType<JsonObject>().Select(Definition)];

    /// <summary>One at a time: the tools run the CLI's commands, which aren't meant to run in parallel.</summary>
    public string Call(string name, JsonObject arguments)
    {
        lock (gate)
        {
            var outcome = tools.Call(name, arguments);
            return outcome.Structured is null ? outcome.Text : outcome.Text + "\n\n" + outcome.Structured.ToJsonString();
        }
    }

    private static AssistantTool Definition(JsonObject tool)
    {
        var annotations = tool["annotations"] as JsonObject;
        var schema = (JsonObject)tool["inputSchema"]!.DeepClone();
        schema.Remove("additionalProperties");
        return new AssistantTool(
            (string)tool["name"]!,
            (string?)tool["title"] ?? (string)tool["name"]!,
            ((string?)tool["description"] ?? string.Empty).Replace(McpTools.PlanNote, string.Empty, StringComparison.Ordinal).Trim(),
            schema,
            (annotations?["readOnlyHint"]?.GetValue<bool>() ?? false) || tool["_meta"]?["stratum/note"]?.GetValue<bool>() == true,
            annotations?["destructiveHint"]?.GetValue<bool>() ?? false);
    }
}
