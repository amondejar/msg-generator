using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>
/// Scheduled jobs ("stratum job add SendDigest --every 1h"): a background task every interval, its code in
/// Jobs/&lt;Name&gt;Job.cs (yours, created once); the runner and the registration are generated (Jobs/ScheduledJobs.g.cs).
/// </summary>
public static partial class Jobs
{
    /// <summary>Shortest interval: a job isn't a busy loop.</summary>
    public static readonly TimeSpan Minimum = TimeSpan.FromSeconds(5);

    [GeneratedRegex(@"^(?:(?<d>\d+)d)?(?:(?<h>\d+)h)?(?:(?<m>\d+)m)?(?:(?<s>\d+)s)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Interval();

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,63}$")]
    private static partial Regex Pascal();

    /// <summary>"30s", "5m", "1h", "1d", "1h30m" (or a TimeSpan, "00:05:00") → the interval.</summary>
    public static TimeSpan ParseInterval(string value)
    {
        var text = (value ?? string.Empty).Trim();
        TimeSpan interval;
        var match = Interval().Match(text);
        if (text.Length > 0 && match.Success && match.Value.Length > 0)
        {
            int Part(string group) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
            interval = new TimeSpan(Part("d"), Part("h"), Part("m"), Part("s"));
        }
        else if (!TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out interval))
        {
            throw new StratumException($"Intervalo '{value}' no válido: usa 30s, 5m, 1h, 1d o combinados (1h30m).");
        }

        return interval < Minimum
            ? throw new StratumException($"Intervalo '{value}' demasiado corto: el mínimo es {Format(Minimum)}.")
            : interval;
    }

    /// <summary>The interval in the short form ("1h30m").</summary>
    public static string Format(TimeSpan interval)
    {
        var text = new StringBuilder();
        if (interval.Days > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"{interval.Days}d");
        }

        if (interval.Hours > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"{interval.Hours}h");
        }

        if (interval.Minutes > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"{interval.Minutes}m");
        }

        if (interval.Seconds > 0 || text.Length == 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"{interval.Seconds}s");
        }

        return text.ToString();
    }

    /// <summary>Adds a job (or changes the interval of one with that name).</summary>
    public static ServiceDefinition Set(ServiceDefinition current, string name, string every)
    {
        ArgumentNullException.ThrowIfNull(current);
        var job = new JobDefinition { Name = Name(name), Every = Format(ParseInterval(every)) };
        var jobs = (current.Jobs ?? []).Where(j => !j.Name.Equals(job.Name, StringComparison.OrdinalIgnoreCase)).Append(job)
            .OrderBy(j => j.Name, StringComparer.Ordinal).ToList();
        return current with { Jobs = jobs };
    }

    public static ServiceDefinition Remove(ServiceDefinition current, string name)
    {
        ArgumentNullException.ThrowIfNull(current);
        var job = Find(current, name);
        var jobs = current.Jobs!.Where(j => j != job).ToList();
        return current with { Jobs = jobs.Count == 0 ? null : jobs };
    }

    public static JobDefinition Find(ServiceDefinition current, string name)
    {
        ArgumentNullException.ThrowIfNull(current);
        return (current.Jobs ?? []).FirstOrDefault(j => j.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StratumException($"{current.Service.Name} no tiene la tarea '{name}'. Tareas: {string.Join(", ", (current.Jobs ?? []).Select(j => j.Name).DefaultIfEmpty("ninguna"))}.");
    }

    /// <summary>The broken rules of the jobs (names, intervals, repeated).</summary>
    public static IEnumerable<string> Problems(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in definition.Jobs ?? [])
        {
            if (!Pascal().IsMatch(job.Name))
            {
                yield return $"Tarea '{job.Name}': el nombre va en PascalCase (SendDigest).";
            }

            if (!seen.Add(job.Name))
            {
                yield return $"Tarea '{job.Name}' repetida.";
            }

            string? problem = null;
            try
            {
                ParseInterval(job.Every);
            }
            catch (StratumException ex)
            {
                problem = $"Tarea {job.Name}: {ex.Message}";
            }

            if (problem is not null)
            {
                yield return problem;
            }
        }
    }

    /// <summary>"services.AddScheduledJob&lt;SendDigestJob&gt;("SendDigest", TimeSpan.FromSeconds(3600));" per job.</summary>
    public static string Registrations(ServiceDefinition definition) => string.Join("\n", (definition.Jobs ?? []).Select(job =>
        $"        services.AddScheduledJob<{job.Name}Job>(\"{job.Name}\", TimeSpan.FromSeconds({ParseInterval(job.Every).TotalSeconds.ToString(CultureInfo.InvariantCulture)}));   // every {job.Every}"));

    private static string Name(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.EndsWith("Job", StringComparison.Ordinal) && trimmed.Length > 3)
        {
            trimmed = trimmed[..^3];   // "SendDigestJob" → "SendDigest" (the class adds it)
        }

        return Pascal().IsMatch(trimmed)
            ? trimmed
            : throw new StratumException($"Nombre de tarea '{name}' no válido: PascalCase, letras y números (SendDigest).");
    }
}
