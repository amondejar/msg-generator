using System.Text.Json.Nodes;
using Stratum.Core;
using Stratum.Core.Generation;
using Stratum.Studio.Assistant;
using static Stratum.Studio.Localization.I18n;

namespace Stratum.Studio.State;

/// <summary>The services as a change's design leaves them: its commands run on a copy of the system (tool spec_change_model).</summary>
public static class ChangeModel
{
    /// <summary>The simulated services (folder relative to the system, definition) and the design's commands that fail.</summary>
    public static (List<WorkspaceService> Services, List<string> Failed) Load(IStratumTools tools, string changeId)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var answer = JsonNode.Parse(tools.Call("spec_change_model", new JsonObject { ["change"] = changeId }))
                     ?? throw new StratumException(L("El modelo del cambio no se pudo calcular.", "The change's model couldn't be worked out."));
        var services = new List<WorkspaceService>();
        foreach (var (folder, node) in answer["services"]?.AsObject() ?? [])
        {
            if (node is not null)
            {
                services.Add(new WorkspaceService(folder, ServiceGenerator.Deserialize(node.ToJsonString())));
            }
        }

        var failed = (answer["failed"]?.AsArray() ?? []).Select(f => f?["command"]?.GetValue<string>() ?? string.Empty).Where(c => c.Length > 0).ToList();
        return ([.. services.OrderBy(s => s.Directory, StringComparer.Ordinal)], failed);
    }
}
