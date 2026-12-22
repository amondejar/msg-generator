using System.Text.Json;
using Stratum.Core;
using Stratum.Core.Generation;

namespace Stratum.Cli;

internal static partial class Cli
{
    private static readonly JsonSerializerOptions FormJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>"stratum handler Booking.Confirmed": writes a handler of yours from a form (or its first answers).</summary>
    private static int WriteHandler(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum handler <Entidad.Evento> [--from <handler.json>] [--apply] [--force] [--path <servicio>]";
        string? name = null, from = null;
        var path = ".";
        bool apply = false, force = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path":
                    path = Value(args, ref i, args[i]);
                    break;
                case "--from":
                    from = Value(args, ref i, args[i]);
                    break;
                case "--apply":
                    apply = true;
                    break;
                case "--force":
                    force = true;
                    break;
                default:
                    name = name is null && !args[i].StartsWith('-') ? args[i] : throw new StratumException($"Argumento inesperado '{args[i]}'. {usage}");
                    break;
            }
        }

        if (name is null)
        {
            throw new StratumException(usage);
        }

        var directory = Path.GetFullPath(path);
        var definition = ServicePlanner.Load(directory);
        var subscription = CodeWriter.Event(definition, name);
        var spec = from is null ? HandlerWriter.Suggest(definition, subscription) : ReadForm<HandlerSpec>(from);
        return Written(directory, HandlerWriter.Write(directory, definition, subscription, spec), apply, force, output);
    }

    private static T ReadForm<T>(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(Path.GetFullPath(file)), FormJson) ?? throw new StratumException($"{file} está vacío.");
        }
        catch (JsonException e)
        {
            throw new StratumException($"{file} no es un JSON válido: {e.Message}");
        }
    }

    private static int Written(string directory, WrittenCode code, bool apply, bool force, TextWriter output)
    {
        if (apply && code.Replaces && !force)
        {
            throw new StratumException($"{code.Files[0].Path} ya tiene código tuyo: con --force se sustituye.");
        }

        if (apply)
        {
            CodeWriter.Save(directory, code);
        }

        foreach (var file in code.Files)
        {
            output.WriteLine($"{(apply ? "✔" : "·")} {file.Path}{(file.Previous is null ? " (nuevo)" : string.Empty)}");
            if (!apply)
            {
                output.WriteLine();
                output.WriteLine(file.Content);
            }
        }

        if (!apply)
        {
            output.WriteLine("No se ha escrito nada: repítelo con --apply.");
        }

        return 0;
    }
}
