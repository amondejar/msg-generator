using Stratum.Core;
using Stratum.Core.Generation;

namespace Stratum.Cli;

/// <summary>"stratum rules": the rules of the architecture (stratum.rules.json) and what breaks them.</summary>
internal static class RulesCommand
{
    public const string Usage = """
        Uso: stratum rules [--path <sistema>]                      las reglas y lo que las rompe (código 1 si algo las rompe)
             stratum rules init                                    las recomendadas: sin círculos, sin usar código de otro, capas
             stratum rules add cycles | isolation | layers
             stratum rules add only <servicio> <de quién puede depender, separados por comas | none>
             stratum rules add never <servicio | all> <de quién no>
             stratum rules add forbid <paquete o namespace, …> [--service <servicio>]
             stratum rules add private <dato, …> [--service <servicio>]    no sale en ningún evento
                 [--because "<por qué>"] [--warning]               avisa, pero no para nada
             stratum rules allow <regla> <servicio> --because "<por qué>"  una excepción, con su motivo
             stratum rules remove <regla>
        """;

    public static int Run(string[] args, TextWriter output)
    {
        var path = ".";
        string? because = null;
        var services = new List<string>();
        var warning = false;
        var words = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new StratumException($"Falta el valor de {args[i - 1]}.");
            switch (args[i])
            {
                case "--path": path = Next(); break;
                case "--because": because = Next(); break;
                case "--service": services.AddRange(Split(Next())); break;
                case "--warning": warning = true; break;
                case "-h" or "--help": output.WriteLine(Usage); return 0;
                default:
                    words.Add(args[i].StartsWith('-') ? throw new StratumException($"Argumento inesperado '{args[i]}'.\n{Usage}") : args[i]);
                    break;
            }
        }

        var root = ArchitectureRules.SystemOf(path);
        if (SpecChanges.Services(root).Count == 0)
        {
            throw new StratumException($"No hay servicios de Stratum en '{root}'.");
        }

        switch (words)
        {
            case [] or ["check"]:
                return Print(root, output);

            case ["init"]:
                if (ArchitectureRules.Exist(root))
                {
                    throw new StratumException($"El sistema ya tiene {ArchitectureRules.FileName}. Añade las que quieras con stratum rules add.");
                }

                ArchitectureRules.Save(root, ArchitectureRules.Recommended);
                output.WriteLine($"✔ {ArchitectureRules.FileName}, con las reglas recomendadas:");
                return Print(root, output);

            case ["add", var kind, ..]:
                var rule = ArchitectureRules.Add(root, Parse(kind, words[2..], services) with { Because = because, Warning = warning });
                output.WriteLine($"✔ {rule.Id} · {ArchitectureRules.Describe(rule).Es}");
                PrintViolations(output, [.. ArchitectureRules.Check(root).Where(v => v.Rule.Id == rule.Id)]);
                return 0;

            case ["allow", var id, var service]:
                var allowed = ArchitectureRules.Allow(root, id, service, because ?? string.Empty);
                output.WriteLine($"✔ {allowed.Id} · {ArchitectureRules.Describe(allowed).Es}, menos {service}: {because}");
                return 0;

            case ["remove", var id]:
                output.WriteLine($"✔ Quitada: {ArchitectureRules.Describe(ArchitectureRules.Remove(root, id)).Es}");
                return 0;

            default:
                throw new StratumException(Usage);
        }
    }

    private static int Print(string root, TextWriter output)
    {
        var rules = ArchitectureRules.Load(root);
        if (rules.Count == 0)
        {
            output.WriteLine("El sistema no tiene reglas de arquitectura. Empieza con las recomendadas: stratum rules init");
            return 0;
        }

        var violations = ArchitectureRules.Check(root);
        foreach (var rule in rules)
        {
            var mine = violations.Where(v => v.Rule.Id == rule.Id).ToList();
            output.WriteLine($"{(mine.Count == 0 ? "✔" : rule.Warning ? "·" : "✕")} {rule.Id} · {ArchitectureRules.Describe(rule).Es}{(rule.Warning ? " (avisa)" : string.Empty)}");
            foreach (var exception in rule.Except ?? [])
            {
                output.WriteLine($"      menos {exception.Service}: {exception.Because}");
            }

            PrintViolations(output, mine);
            if (mine.Count > 0 && rule.Because is { } why)
            {
                output.WriteLine($"      por qué: {why}");
            }
        }

        return violations.Any(v => !v.Rule.Warning) ? 1 : 0;
    }

    public static void PrintViolations(TextWriter output, IReadOnlyList<RuleViolation> violations, string indent = "    ")
    {
        foreach (var violation in violations)
        {
            output.WriteLine($"{indent}{(violation.Rule.Warning ? "·" : "✕")} {Say(violation)}");
        }
    }

    public static string Say(RuleViolation violation) =>
        $"{(violation.Service is null ? string.Empty : violation.Service + ": ")}{violation.Es}{(violation.File is null ? string.Empty : $"  ({violation.File}:{violation.Line})")}";

    private static ArchitectureRule Parse(string kind, IReadOnlyList<string> rest, List<string> services) => (kind, rest) switch
    {
        (RuleKinds.Cycles or RuleKinds.Isolation or RuleKinds.Layers, []) => new() { Kind = kind, Services = services },
        (RuleKinds.Only, [var service, var on]) => new() { Kind = kind, Services = Split(service), Targets = on is "none" or "nadie" ? [] : Split(on) },
        (RuleKinds.Never, [var service, var on]) => new() { Kind = kind, Services = service is "all" or "todos" ? null : Split(service), Targets = Split(on) },
        (RuleKinds.Forbid or RuleKinds.Private, [var what]) => new() { Kind = kind, Services = services, Targets = Split(what) },
        _ => throw new StratumException(Usage),
    };

    private static List<string> Split(string text) => [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}
