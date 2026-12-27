using System.Xml;
using System.Xml.Linq;

namespace Stratum.Core.Generation;

/// <summary>A test that failed, and why.</summary>
/// <param name="Service">The service it belongs to ("Bookings"), or null if its name doesn't say.</param>
public sealed record TestFailure(string? Service, string Name, string Reason);

/// <summary>
/// The reports "dotnet test" leaves (.trx, one per test project). The console can't be read for this (1.2): with the tests
/// of several services at once, the line after "Failed X" is often another service's.
/// </summary>
public static class TestReports
{
    /// <summary>A folder of its own for the reports of a run. <see cref="Collect"/> deletes it.</summary>
    public static string NewFolder() => Path.Combine(Path.GetTempPath(), "stratum-tests-" + Guid.NewGuid().ToString("N"));

    public static IReadOnlyList<string> Arguments(string folder) => ["--logger", "trx", "--results-directory", folder];

    /// <summary>The tests that failed, by service and name; null if there is no report (it didn't build). The folder goes away.</summary>
    public static IReadOnlyList<TestFailure>? Collect(string folder)
    {
        try
        {
            var reports = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.trx", SearchOption.AllDirectories).ToList() : [];
            if (reports.Count == 0)
            {
                return null;
            }

            return [.. reports.SelectMany(Failures).Distinct().OrderBy(f => f.Service, StringComparer.Ordinal).ThenBy(f => f.Name, StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;   // a report cut halfway: the console still says which ones
        }
        finally
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a temporary folder left behind: harmless
            }
        }
    }

    /// <summary>
    /// The reason in one line: "Assert.Equal() Failure: Values differ · Expected: Created · Actual: UnprocessableEntity", or
    /// the first line of an exception.
    /// </summary>
    public static string Reason(string? message)
    {
        var lines = (message ?? string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0)
        {
            return string.Empty;
        }

        var shown = new List<string> { lines[0] };
        shown.AddRange(lines.Skip(1).Where(l => l.StartsWith("Expected", StringComparison.Ordinal) || l.StartsWith("Actual", StringComparison.Ordinal)).Take(2)
            .Select(l => string.Join(' ', l.Split(' ', StringSplitOptions.RemoveEmptyEntries))));
        var text = string.Join(" · ", shown);
        return text.Length <= 300 ? text : text[..299] + "…";
    }

    private static IEnumerable<TestFailure> Failures(string report) =>
        XDocument.Load(report).Descendants().Where(e => e.Name.LocalName == "UnitTestResult"
                && string.Equals((string?)e.Attribute("outcome"), "Failed", StringComparison.OrdinalIgnoreCase))
            .Select(e =>
            {
                var name = (string?)e.Attribute("testName") ?? string.Empty;
                var tests = name.IndexOf(".Api.Tests.", StringComparison.Ordinal);
                return new TestFailure(tests > 0 ? name[..tests] : null, name, Reason(e.Descendants().FirstOrDefault(x => x.Name.LocalName == "Message")?.Value));
            });
}
