using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Stratum.Core.Generation;

/// <summary>
/// The backups of the system on its server ("stratum deploy backups on", 1.3): a container with the system's own PostgreSQL
/// image copies every database each night and before each deployment, restores the copy in a scratch database to know that it
/// works, and keeps it in .deploy/backups. Keycloak's users go too. With <see cref="CopyTo"/>, another one (rclone) takes
/// each copy out of the server: its keys stay there, Stratum never sees them.
/// </summary>
/// <param name="KeepDays">How long they're kept (never fewer than three copies); 0: off.</param>
/// <param name="CopyTo">Where they go outside the server, as rclone writes it ("fuera:copias/tienda"); null: nowhere.</param>
public sealed partial record ServerBackups(int KeepDays, string? CopyTo = null)
{
    public const int DefaultKeepDays = 14;

    /// <summary>From the AppHost folder: the scripts (Stratum's, regenerated).</summary>
    public const string Folder = "Deploy/backups";

    public const string RcloneImage = "rclone/rclone";

    public const string RcloneTag = "1.68";

    /// <summary>To turn them off.</summary>
    public static ServerBackups Off { get; } = new(0);

    /// <summary>What the AppHost has: &lt;StratumBackups&gt;14&lt;/StratumBackups&gt; and &lt;StratumBackupsCopy&gt;.</summary>
    public static ServerBackups? Of(string root, string appHostName)
    {
        var csproj = Path.Combine(root, $"{appHostName}.AppHost", $"{appHostName}.AppHost.csproj");
        if (!File.Exists(csproj))
        {
            return null;
        }

        var text = File.ReadAllText(csproj);
        return Regex.Match(text, @"<StratumBackups>\s*(?<days>\d+)\s*</StratumBackups>") is { Success: true } days
            ? new(int.Parse(days.Groups["days"].Value, CultureInfo.InvariantCulture), Regex.Match(text, "<StratumBackupsCopy>(?<to>[^<]*)</StratumBackupsCopy>") is { Success: true } to ? to.Groups["to"].Value.Trim() : null)
            : null;
    }

    /// <summary>These, or why they can't be.</summary>
    public ServerBackups Checked()
    {
        if (KeepDays is < 1 or > 3650)
        {
            throw new StratumException("Los días que se guardan las copias: entre 1 y 3650 (--keep 14).");
        }

        if (CopyTo is { } to && !Destination().IsMatch(to))
        {
            throw new StratumException($"'{to}' no es un destino: se escribe <nombre>:<carpeta>, con el nombre que le des en rclone (p. ej. fuera:copias/padel), y sin ninguna clave.");
        }

        return this;
    }

    /// <summary>Its lines in the .csproj of the AppHost.</summary>
    internal string Properties(string indent, string newLine) =>
        $"{indent}<StratumBackups>{KeepDays.ToString(CultureInfo.InvariantCulture)}</StratumBackups>{newLine}" + (CopyTo is null ? string.Empty : $"{indent}<StratumBackupsCopy>{CopyTo}</StratumBackupsCopy>{newLine}");

    internal static IEnumerable<(string Path, string Content)> Scripts(ServerBackups backups)
    {
        yield return ($"{Folder}/backup.g.sh", Script("backup.sh"));
        if (backups.CopyTo is not null)
        {
            yield return ($"{Folder}/copy.g.sh", Script("backup-copy.sh"));
        }
    }

    /// <summary>Its containers in AddStratumServices, on the server only.</summary>
    internal static string AppHostLines(ServerBackups backups, bool keycloak)
    {
        var sb = new StringBuilder();
        sb.Append("            // The backups (\"stratum deploy backups on\"): every night at 03:00 UTC and before each deployment, in .deploy/backups.\n")
          .Append("            // With the image of the databases themselves, so its pg_dump is always the right one. On the server:\n")
          .Append("            //   docker exec $(docker ps -qf label=com.docker.compose.service=backups) backup status | now | list | check | restore <database>\n")
          .Append("            var postgresImage = postgres!.Resource.Annotations.OfType<ContainerImageAnnotation>().Last();\n")
          .Append("            var backups = builder.AddContainer(\"backups\", postgresImage.Image, postgresImage.Tag ?? \"latest\")\n")
          .Append("                .WithImageRegistry(postgresImage.Registry)\n")
          .Append(CultureInfo.InvariantCulture, $"                .WithBindMount(\"{Folder}/backup.g.sh\", \"/stratum/backup.sh\", isReadOnly: true)\n")
          .Append("                .WithBindMount(server.Folder(\"backups\"), \"/backups\")\n")
          .Append("                .WithEntrypoint(\"bash\")\n")
          .Append("                .WithArgs(\"-c\", \"install -m 755 /stratum/backup.sh /usr/local/bin/backup && exec backup loop\")\n")
          .Append("                .WithEnvironment(\"PGHOST\", \"postgres\")\n")
          .Append("                .WithEnvironment(\"PGUSER\", \"postgres\")\n")
          .Append("                .WithEnvironment(context => context.EnvironmentVariables[\"PGPASSWORD\"] = postgres!.Resource.PasswordParameter)\n")
          .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"BACKUP_KEEP_DAYS\", \"{backups.KeepDays}\")\n");
        if (backups.CopyTo is { } to)
        {
            sb.Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"BACKUP_COPY_TO\", \"{to}\")\n");
        }

        sb.Append("                .WaitFor(postgres!);\n");
        if (keycloak)
        {
            sb.Append("            // Keycloak's users, in a file of its volume (read only).\n")
              .Append("            var keycloakData = serverKeycloak.Resource.Annotations.OfType<ContainerMountAnnotation>().Last(m => m.Target == \"/opt/keycloak/data\");\n")
              .Append("            backups.WithVolume(keycloakData.Source!, \"/keycloak\", isReadOnly: true);\n");
        }

        if (backups.CopyTo is not null)
        {
            sb.Append("            // Each copy, out of the server. The destination and its keys are configured there, once (.deploy/rclone, never in git):\n")
              .Append("            //   docker exec -it $(docker ps -qf label=com.docker.compose.service=backups-copy) rclone config\n")
              .Append(CultureInfo.InvariantCulture, $"            builder.AddContainer(\"backups-copy\", \"{RcloneImage}\", \"{RcloneTag}\")\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithBindMount(\"{Folder}/copy.g.sh\", \"/stratum/copy.sh\", isReadOnly: true)\n")
              .Append("                .WithBindMount(server.Folder(\"backups\"), \"/backups\")\n")
              .Append("                .WithBindMount(server.Folder(\"rclone\"), \"/config/rclone\")\n")
              .Append("                .WithEntrypoint(\"sh\")\n")
              .Append("                .WithArgs(\"/stratum/copy.sh\")\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"BACKUP_KEEP_DAYS\", \"{backups.KeepDays}\")\n")
              .Append(CultureInfo.InvariantCulture, $"                .WithEnvironment(\"BACKUP_COPY_TO\", \"{backups.CopyTo}\");\n");
        }

        return sb.ToString();
    }

    /// <summary>What can be done with them on the server, to copy: title, note and commands.</summary>
    public IReadOnlyList<(string Title, string Note, string Commands)> Guide(string appHostName)
    {
        const string backup = "docker exec $(docker ps -qf label=com.docker.compose.service=backups) backup";
        var folder = $"stratum/{appHostName}/app/{appHostName}.AppHost/.deploy/backups";
        var guide = new List<(string, string, string)>
        {
            ("En el servidor: ver cómo están", "Dice cuándo fue la última, si se pudo restaurar y, si algo falla, qué. «now» hace una en este momento.",
                $"{backup} status\n{backup} list\n{backup} now"),
            ("En el servidor: recuperar una base de datos", "Cambia bookings-db por la tuya. La que hay ahora no se borra: queda con otro nombre, por si acaso. Para una copia que no sea la última, añade su nombre al final. Los servicios vuelven a conectarse solos.",
                $"{backup} restore bookings-db"),
            ("En tu equipo: llevarte la última copia", "En PowerShell. Cambia SERVIDOR por su IP o su nombre. Contiene los datos de tus usuarios: guárdala en un sitio seguro. Si despliegas a mano, la carpeta es .deploy/backups de tu AppHost en el servidor.",
                $"scp -r stratum@SERVIDOR:{folder}/latest .\\copia-{appHostName.ToLowerInvariant()}"),
        };
        if (CopyTo is { } to)
        {
            var remote = to[..to.IndexOf(':', StringComparison.Ordinal)];
            guide.Insert(1, ($"En el servidor: conectar «{remote}» (una vez)",
                $"Elige «n» (nuevo), llámalo {remote} y sigue sus preguntas: Google Drive, OneDrive, S3, Backblaze, SFTP… Las claves se quedan en tu servidor; no las pegues en ningún chat. Si quieres que vayan cifradas, crea encima otro de tipo «crypt».",
                "docker exec -it $(docker ps -qf label=com.docker.compose.service=backups-copy) rclone config"));
        }

        return guide;
    }

    private static string Script(string name)
    {
        using var stream = typeof(ServerBackups).Assembly.GetManifestResourceStream($"deploy/{name}")
            ?? throw new InvalidOperationException($"deploy/{name} is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);   // bash doesn't take \r
    }

    // What goes in a C# string, a shell variable and the .csproj: nothing that means something there.
    [GeneratedRegex(@"^[A-Za-z0-9][\w-]*:[\w][\w./ -]*$|^[A-Za-z0-9][\w-]*:$")]
    private static partial Regex Destination();
}
