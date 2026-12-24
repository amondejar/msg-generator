using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>A file of yours the undo takes away (or puts back as it was): a copy of it is kept.</summary>
/// <param name="Path">Relative to the system.</param>
/// <param name="Deleted">It didn't exist before the change; otherwise it goes back to what it was.</param>
public sealed record UndoOwnFile(string Path, bool Deleted);

/// <summary>What undoing an applied change does, before doing it. Paths are relative to the system.</summary>
/// <param name="Applied">When it was applied (more than once if its design grew).</param>
/// <param name="Services">The services the change created: they go away.</param>
/// <param name="Restored">Files that go back to what they were.</param>
/// <param name="Deleted">Files the change created, untouched since.</param>
/// <param name="Own">Files with code of yours: they need your say, and a copy is kept.</param>
/// <param name="Blocked">Why it can't be undone, in words. Empty: it can.</param>
/// <param name="Notes">What to look at afterwards (migrations, files made later).</param>
/// <param name="Regenerate">The system's own files (AppHost, solution) changed later: they are generated again.</param>
public sealed record ChangeUndoPlan(
    IReadOnlyList<DateTimeOffset> Applied,
    IReadOnlyList<string> Services,
    IReadOnlyList<string> Restored,
    IReadOnlyList<string> Deleted,
    IReadOnlyList<UndoOwnFile> Own,
    IReadOnlyList<string> Blocked,
    IReadOnlyList<string> Notes,
    bool Regenerate);

/// <summary>
/// Undoing an applied change (0.96). Applying one keeps how the files it touches were, in ~/.stratum/undo (this computer
/// only: nothing goes to git). Undoing puts them back, if nothing was built on top; your code is never lost: what you
/// wrote goes to a folder inside the change first. The databases aren't touched.
/// </summary>
public static partial class ChangeUndo
{
    private const string ManifestName = "manifest.json";
    private const string SystemName = "system.txt";

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", ".idea", "node_modules", "TestResults", "dist",
    };

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed record Touched(string Path, bool Existed, string? After);

    private sealed record Manifest(string Change, DateTimeOffset At, ChangeStatus Status, IReadOnlyList<string> Services, IReadOnlyList<Touched> Files, IReadOnlyList<string> Known);

    private sealed record Kept(string File, Manifest Manifest);

    /// <summary>The system before applying a change.</summary>
    public sealed class Before
    {
        internal Before(IReadOnlyDictionary<string, byte[]> files, IReadOnlyList<string> services)
        {
            Files = files;
            Services = services;
        }

        internal IReadOnlyDictionary<string, byte[]> Files { get; }

        internal IReadOnlyList<string> Services { get; }
    }

    /// <summary>Reads the system as it is, to keep it if the change touches it (<see cref="Keep"/>).</summary>
    public static Before Read(string root) => new(Scan(Path.GetFullPath(root)), Folders(root));

    /// <summary>Keeps what the change has just changed. Nothing if it changed nothing.</summary>
    public static bool Keep(SpecChange change, Before before)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(before);
        var now = Scan(Path.GetFullPath(change.Root));
        var touched = before.Files.Keys.Union(now.Keys, StringComparer.Ordinal)
            .Where(p => !before.Files.TryGetValue(p, out var old) || !now.TryGetValue(p, out var current) || !old.AsSpan().SequenceEqual(current))
            .Order(StringComparer.Ordinal)
            .Select(p => new Touched(p, before.Files.ContainsKey(p), now.TryGetValue(p, out var current) ? Hash(current) : null))
            .ToList();
        if (touched.Count == 0)
        {
            return false;
        }

        var at = DateTimeOffset.Now;
        var created = Folders(change.Root).Except(before.Services, StringComparer.OrdinalIgnoreCase).ToList();
        var manifest = new Manifest(change.Id, at, change.Status, created, touched, [.. now.Keys.Order(StringComparer.Ordinal)]);
        var folder = FolderOf(change.Root, change.Id);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, at.UtcDateTime.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + ".zip");
        using (var zip = ZipFile.Open(file + ".tmp", ZipArchiveMode.Create))
        {
            Write(zip, ManifestName, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
            foreach (var t in touched.Where(t => t.Existed))
            {
                Write(zip, "files/" + t.Path, before.Files[t.Path]);
            }
        }

        File.Move(file + ".tmp", file);
        CleanUp(Path.GetDirectoryName(folder)!, change.Root);
        return true;

        static void Write(ZipArchive zip, string name, byte[] content)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(content);
        }
    }

    // Notes down which system the folder is of, and forgets the ones of systems that no longer exist (after a month: it may be on a disk that isn't connected).
    private static void CleanUp(string own, string root)
    {
        try
        {
            File.WriteAllText(Path.Combine(own, SystemName), Path.GetFullPath(root));
            foreach (var other in Directory.EnumerateDirectories(Path.GetDirectoryName(own)!).ToList())
            {
                var note = Path.Combine(other, SystemName);
                if (File.Exists(note) && File.GetLastWriteTimeUtc(note) < DateTime.UtcNow.AddDays(-30) && !Directory.Exists(File.ReadAllText(note)))
                {
                    Directory.Delete(other, recursive: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It's tidied up another time.
        }
    }

    /// <summary>Whether this computer has what it takes to undo the change.</summary>
    public static bool Exists(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var folder = FolderOf(change.Root, change.Id);
        return !change.Archived && Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.zip").Any();
    }

    /// <summary>A file as it was before the change was applied (the last time it touched it), if this computer keeps it.</summary>
    internal static string? Previous(SpecChange change, string path)
    {
        var folder = FolderOf(change.Root, change.Id);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.zip").OrderDescending(StringComparer.Ordinal))
            {
                using var zip = ZipFile.OpenRead(file);
                if (zip.GetEntry("files/" + path) is { } entry)
                {
                    using var reader = new StreamReader(entry.Open());
                    return reader.ReadToEnd();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Not known, then.
        }

        return null;
    }

    /// <summary>Forgets it (the change is archived).</summary>
    public static void Forget(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        try
        {
            var folder = FolderOf(change.Root, change.Id);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left there: it's only space in ~/.stratum.
        }
    }

    /// <summary>What undoing the change does. Writes nothing.</summary>
    public static ChangeUndoPlan Plan(SpecChange change) => Work(change).Plan;

    /// <summary>
    /// Undoes the change: its files as they were. With code of yours in the way it needs <paramref name="keepOwn"/>: that
    /// code goes to the change's folder first. The caller generates the AppHost again if the plan says so.
    /// </summary>
    /// <returns>What it did, and the folder with the copies of your code (relative to the system), if any.</returns>
    public static (ChangeUndoPlan Plan, string? Copies) Undo(SpecChange change, bool keepOwn)
    {
        ArgumentNullException.ThrowIfNull(change);
        var work = Work(change);
        var plan = work.Plan;
        if (plan.Blocked.Count > 0)
        {
            throw new StratumException($"{change.Id} no se puede deshacer: {string.Join(" ", plan.Blocked)}");
        }

        if (plan.Own.Count > 0 && !keepOwn)
        {
            throw new StratumException($"{change.Id} tiene {plan.Own.Count} archivo(s) con código tuyo: {string.Join(", ", plan.Own.Select(o => o.Path))}. Para deshacerlo guardando una copia en la carpeta del cambio: --force.");
        }

        var root = Path.GetFullPath(change.Root);
        string? copies = null;
        if (plan.Own.Count > 0)
        {
            // Every copy first: if one fails, nothing has been taken away.
            copies = $"{change.RelativeFolder}/codigo-guardado-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            foreach (var own in plan.Own)
            {
                var target = Path.Combine(root, copies, own.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(root, own.Path), target);
            }
        }

        // The model goes last: if something fails halfway (a file in use), the change still reads as applied and it can be tried again.
        foreach (var (path, content) in work.Writes.OrderBy(w => IsModel(w.Key)).ThenBy(w => w.Key, StringComparer.Ordinal))
        {
            var full = Path.Combine(root, path);
            if (content is null)
            {
                File.Delete(full);
                RemoveEmpty(Path.GetDirectoryName(full)!, root);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, content);
            }
        }

        var notes = plan.Notes.ToList();
        foreach (var service in plan.Services)
        {
            var folder = Path.Combine(root, service);
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);   // only bin, obj and the like are left
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"La carpeta {service} no se ha podido borrar del todo (la está usando otro programa): bórrala tú.");
            }
        }

        RemoveTasks(change);
        SpecChanges.SetStatus(change, work.Status);
        Forget(change);
        return (plan with { Notes = notes }, copies);
    }

    // ---------- What to do with each file

    private sealed record Job(ChangeUndoPlan Plan, IReadOnlyDictionary<string, byte[]?> Writes, ChangeStatus Status);

    private static Job Work(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Archived)
        {
            throw new StratumException($"{change.Id} está archivado: sus requisitos ya son la spec viva. Para volver atrás, haz un cambio nuevo.");
        }

        var root = Path.GetFullPath(change.Root);
        var records = Records(root, change.Id);
        if (records.Count == 0)
        {
            throw new StratumException($"No hay nada guardado para deshacer {change.Id}: no se ha aplicado, se aplicó antes de la 0.96 o en otro equipo. Para volver atrás, usa git.");
        }

        var now = Scan(root);
        var services = records.SelectMany(r => r.Manifest.Services).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var folders = Folders(root).Union(services, StringComparer.OrdinalIgnoreCase).ToList();
        var writes = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        List<string> restored = [], deleted = [], blocked = [], notes = [];
        var own = new List<UndoOwnFile>();
        var regenerate = false;

        foreach (var path in records.SelectMany(r => r.Manifest.Files).Select(f => f.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var mine = records.Select(r => (r.File, Entry: r.Manifest.Files.FirstOrDefault(f => f.Path == path))).Where(r => r.Entry is not null).ToList();
            var before = mine[0].Entry!.Existed ? Content(mine[0].File, path) : null;
            var current = now.GetValueOrDefault(path);
            if (before is null ? current is null : current is not null && Hash(current) == Hash(before))
            {
                continue;   // it is already as it was
            }

            // As the change left it: since the last time it was applied, and between one time and the next.
            var untouched = (current is null ? null : Hash(current)) == mine[^1].Entry!.After
                && mine.Zip(mine.Skip(1)).All(p => p.First.Entry!.After == (p.Second.Entry!.Existed ? Hash(Content(p.Second.File, path)) : null));
            var service = ServiceOf(path, folders);
            if (!untouched)
            {
                if (IsModel(path))
                {
                    var others = Later(root, change.Id, records[0].Manifest.At, path);
                    blocked.Add($"El modelo de {service ?? path} ha cambiado después de aplicarlo{(others.Count > 0 ? $" (con {string.Join(", ", others)}: deshaz antes {(others.Count == 1 ? "ese cambio" : "esos cambios")}, del último al primero)" : " (en el Studio o con un comando)")}, y deshacerlo borraría también eso.");
                    continue;
                }

                if (service is null)
                {
                    regenerate = true;   // the AppHost, the gateway, the solution: generated from the services there are
                    continue;
                }

                if (current is not null && !path.EndsWith(".g.cs", StringComparison.Ordinal))
                {
                    own.Add(new UndoOwnFile(path, before is null));
                    writes[path] = before;
                    continue;
                }
            }

            if (before is null)
            {
                deleted.Add(path);
            }
            else
            {
                restored.Add(path);
            }

            writes[path] = before;
        }

        // What came later: in a service the change created, everything goes with it; in the others, only this change's tests.
        var known = records[^1].Manifest.Known.ToHashSet(StringComparer.Ordinal);
        var tests = $"/Changes/{change.Id.Replace("-", string.Empty, StringComparison.Ordinal)}Tests.cs";
        List<string> later = [], migrations = [];
        var touched = records.SelectMany(r => r.Manifest.Files).Select(f => ServiceOf(f.Path, folders)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in now.Keys.Where(p => !known.Contains(p) && !writes.ContainsKey(p)).Order(StringComparer.Ordinal))
        {
            var service = ServiceOf(path, folders);
            if (service is null || !touched.Contains(service))
            {
                continue;
            }

            if (services.Contains(service, StringComparer.OrdinalIgnoreCase) || path.EndsWith(tests, StringComparison.OrdinalIgnoreCase))
            {
                writes[path] = null;
                if (path.EndsWith(".g.cs", StringComparison.Ordinal))
                {
                    deleted.Add(path);
                }
                else
                {
                    own.Add(new UndoOwnFile(path, true));
                }
            }
            else if (path.Contains("/Migrations/", StringComparison.Ordinal))
            {
                if (!migrations.Contains(service))
                {
                    migrations.Add(service);
                }
            }
            else if (path.EndsWith(".cs", StringComparison.Ordinal) && !path.EndsWith(".g.cs", StringComparison.Ordinal))
            {
                later.Add(path);
            }
        }

        foreach (var service in migrations)
        {
            notes.Add($"{service} tiene migraciones creadas después de aplicarlo: no se tocan. Crea una nueva al terminar (Datos y migraciones) y deshará en la base de datos lo que añadieron.");
        }

        if (later.Count > 0)
        {
            notes.Add($"Archivos que creaste después y se quedan; si usan algo de este cambio, dejarán de compilar: {string.Join(", ", later)}.");
        }

        if (services.Count > 0)
        {
            notes.Add($"La base de datos de {string.Join(", ", services)}, si ya se creó, se queda como está.");
        }

        blocked.AddRange(Dependents(root, now, writes, services));
        var status = change.Holes.Count > 0 ? ChangeStatus.Draft : records[0].Manifest.Status;
        return new Job(new ChangeUndoPlan([.. records.Select(r => r.Manifest.At)], services, restored, deleted, own, blocked, notes, regenerate), writes, status);
    }

    // The services that stay and listen to (or copy) something that goes away: undoing would leave them deaf.
    private static IEnumerable<string> Dependents(string root, IReadOnlyDictionary<string, byte[]> now, Dictionary<string, byte[]?> writes, List<string> gone)
    {
        var current = new List<ServiceDefinition>();
        var after = new List<ServiceDefinition>();
        foreach (var folder in Folders(root))
        {
            var path = folder + "/" + ServiceGenerator.DefinitionFileName;
            if (!now.TryGetValue(path, out var text))
            {
                continue;
            }

            current.Add(ServiceGenerator.Deserialize(Encoding.UTF8.GetString(text).TrimStart('\uFEFF')));
            if (!gone.Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                after.Add(writes.TryGetValue(path, out var old) && old is not null ? ServiceGenerator.Deserialize(Encoding.UTF8.GetString(old).TrimStart('\uFEFF')) : current[^1]);
            }
        }

        var lost = current.SelectMany(Published).Except(after.SelectMany(Published), StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var service in after)
        {
            var uses = (service.Subscriptions ?? []).Where(s => lost.Contains($"{s.Service}.{s.EventClass}")).Select(s => $"{s.Service}.{s.EventClass}").Distinct(StringComparer.Ordinal).ToList();
            if (uses.Count > 0)
            {
                yield return $"{service.Service.Name} escucha {string.Join(", ", uses)}, y eso desaparecería: deshaz antes el cambio que lo conectó.";
            }
        }

        static IEnumerable<string> Published(ServiceDefinition definition) => definition.Entities.SelectMany(e =>
            Subscription.Events.Where(e.PublishesEvent).Select(v => $"{definition.Service.Name}.{e.Name}{v}")
                .Concat((e.Operations ?? []).Where(o => o.Publishes).Select(o => $"{definition.Service.Name}.{o.Event}")));
    }

    // Other changes applied later that touched the same file.
    private static List<string> Later(string root, string id, DateTimeOffset since, string path)
    {
        var folder = Path.GetDirectoryName(FolderOf(root, id))!;
        return !Directory.Exists(folder) ? [] :
        [
            .. Directory.EnumerateDirectories(folder).Select(d => Path.GetFileName(d)!)
                .Where(other => !other.Equals(id, StringComparison.OrdinalIgnoreCase)
                                && Records(root, other).Any(r => r.Manifest.At > since && r.Manifest.Files.Any(f => f.Path == path)))
                .Order(StringComparer.Ordinal),
        ];
    }

    // The tasks «Del plan» whose file is gone.
    private static void RemoveTasks(SpecChange change)
    {
        var file = Path.Combine(change.Folder, "tareas.md");
        if (!File.Exists(file))
        {
            return;
        }

        var text = File.ReadAllText(file);
        var gone = change.Tasks.Where(t => t.Path is not null && !File.Exists(Path.Combine(change.Root, t.Path))).Select(t => $"`{t.Path}`").ToList();
        var inPlan = false;
        var kept = text.Split('\n').Where(line =>
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inPlan = line.StartsWith("## Del plan", StringComparison.Ordinal);
            }

            return !(inPlan && TaskLine().IsMatch(line) && gone.Any(g => line.Contains(g, StringComparison.Ordinal)));
        });
        var result = string.Join('\n', kept);
        if (result != text)
        {
            File.WriteAllText(file, result);
        }
    }

    // ---------- Files

    private static Dictionary<string, byte[]> Scan(string root)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (Directory.Exists(root))
        {
            Walk(root);
        }

        return files;

        void Walk(string folder)
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                files[Path.GetRelativePath(root, file).Replace('\\', '/')] = File.ReadAllBytes(file);
            }

            foreach (var directory in Directory.EnumerateDirectories(folder))
            {
                // The changes' own folders aren't the system's code: undoing leaves them.
                if (!SkippedFolders.Contains(Path.GetFileName(directory))
                    && Path.GetRelativePath(root, directory).Replace('\\', '/') is not (SpecChanges.Folder or SpecChanges.LivingSpecFolder))
                {
                    Walk(directory);
                }
            }
        }
    }

    private static List<Kept> Records(string root, string id)
    {
        var folder = FolderOf(root, id);
        var records = new List<Kept>();
        foreach (var file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.zip").Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            using var zip = ZipFile.OpenRead(file);
            using var stream = (zip.GetEntry(ManifestName) ?? throw new StratumException($"El archivo para deshacer {id} está incompleto: {file}")).Open();
            records.Add(new Kept(file, JsonSerializer.Deserialize<Manifest>(stream, Json) ?? throw new StratumException($"El archivo para deshacer {id} está incompleto: {file}")));
        }

        return records;
    }

    private static byte[] Content(string file, string path)
    {
        using var zip = ZipFile.OpenRead(file);
        using var stream = (zip.GetEntry("files/" + path) ?? throw new StratumException($"Falta {path} en {file}.")).Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static bool IsModel(string path) => Path.GetFileName(path) == ServiceGenerator.DefinitionFileName;

    private static List<string> Folders(string root) => [.. SpecChanges.Services(root).Select(s => s.RelativeDirectory.Replace('\\', '/'))];

    // The folder of the service a file is in: one there is, or one the change created.
    private static string? ServiceOf(string path, List<string> folders) =>
        folders.FirstOrDefault(f => path.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase));

    private static void RemoveEmpty(string folder, string root)
    {
        while (folder.Length > root.Length && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
            folder = Path.GetDirectoryName(folder)!;
        }
    }

    // Line endings don't count: git and the editors change them on their own.
    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content.Where((b, i) => b != '\r' || i + 1 >= content.Length || content[i + 1] != '\n').ToArray()));

    // ~/.stratum/undo/<system>-<hash of its path>/<CAM-NN>
    private static string FolderOf(string root, string id)
    {
        var full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var key = OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        var home = Environment.GetEnvironmentVariable("STRATUM_HOME") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".stratum");
        return Path.Combine(home, "undo", $"{Path.GetFileName(full)}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8]}", id);
    }

    [GeneratedRegex(@"^\s*[-*]\s+\[[ xX]\]\s")]
    private static partial Regex TaskLine();
}
