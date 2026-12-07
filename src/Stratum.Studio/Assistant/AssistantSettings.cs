using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;

namespace Stratum.Studio.Assistant;

/// <summary>
/// The assistant's settings, per person (not per system: nothing of this goes to git): who answers (Claude with an API
/// key, or GitHub Copilot with the person's subscription through the Copilot CLI), each one's model and the Claude API
/// key. The key comes from ANTHROPIC_API_KEY when it's set; if not, the one saved from the Studio, encrypted with
/// ASP.NET's data protection (on Windows its keys are protected with DPAPI, tied to your Windows account).
/// </summary>
public sealed class AssistantSettings(IDataProtectionProvider protection)
{
    public const string DefaultModel = "claude-sonnet-5-5";

    public const string Claude = "claude";

    public const string Copilot = "copilot";

    /// <summary>Copilot chooses the model for each request.</summary>
    public const string DefaultCopilotModel = "auto";

    /// <summary>The models offered (any other can be typed).</summary>
    public static IReadOnlyList<(string Id, string Name)> Models { get; } =
    [
        ("claude-sonnet-5-5", "Claude Sonnet 5.5"),
        ("claude-opus-5-5", "Claude Opus 5.5"),
        ("claude-haiku-5-5", "Claude Haiku 5.5"),
        ("claude-fable-5-2", "Claude Fable 5.2"),
    ];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IDataProtector protector = protection.CreateProtector("Stratum.Studio.Assistant.ApiKey");
    private readonly Lock gate = new();

    /// <summary>~/.stratum (STRATUM_HOME in the tests).</summary>
    public static string Home =>
        Environment.GetEnvironmentVariable("STRATUM_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".stratum");

    private static string FilePath => Path.Combine(Home, "assistant.json");

    /// <summary>Who answers: <see cref="Claude"/> (default) or <see cref="Copilot"/>.</summary>
    public string Provider
    {
        get
        {
            lock (gate)
            {
                return (string?)Read()["provider"] == Copilot ? Copilot : Claude;
            }
        }
    }

    /// <summary>The model with Copilot (one of those its CLI lists for the person's plan).</summary>
    public string CopilotModel
    {
        get
        {
            lock (gate)
            {
                return (string?)Read()["copilotModel"] is { Length: > 0 } model ? model : DefaultCopilotModel;
            }
        }
    }

    /// <summary>The model with Claude.</summary>
    public string Model
    {
        get
        {
            lock (gate)
            {
                return (string?)Read()["model"] is { Length: > 0 } model ? model : DefaultModel;
            }
        }
    }

    /// <summary>The key and where it comes from ("env", "saved"), or null when there's none.</summary>
    public (string Key, string Source)? ApiKey()
    {
        if (Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 } fromEnvironment)
        {
            return (fromEnvironment.Trim(), "env");
        }

        lock (gate)
        {
            if ((string?)Read()["apiKey"] is not { Length: > 0 } saved)
            {
                return null;
            }

            try
            {
                return (protector.Unprotect(saved), "saved");
            }
            catch (CryptographicException)
            {
                return null;   // saved with keys that are gone (another account or machine): ask for it again
            }
        }
    }

    /// <summary>
    /// Saves who answers, the model (of that one: <paramref name="provider"/>, or the current one) and, when given, the
    /// key (empty: forgets the saved one).
    /// </summary>
    public void Save(string? apiKey, string? model, string? provider = null)
    {
        lock (gate)
        {
            var settings = Read();
            var copilot = (provider ?? (string?)settings["provider"]) == Copilot;
            if (provider is not null)
            {
                settings["provider"] = copilot ? Copilot : Claude;
            }

            if (model is not null)
            {
                if (copilot)
                {
                    settings["copilotModel"] = string.IsNullOrWhiteSpace(model) ? DefaultCopilotModel : model.Trim();
                }
                else
                {
                    settings["model"] = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
                }
            }

            if (apiKey is not null)
            {
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    settings.Remove("apiKey");
                }
                else
                {
                    settings["apiKey"] = protector.Protect(apiKey.Trim());
                }
            }

            Directory.CreateDirectory(Home);
            File.WriteAllText(FilePath, settings.ToJsonString(Json));
        }
    }

    private static JsonObject Read()
    {
        try
        {
            return File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject settings ? settings : [];
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
