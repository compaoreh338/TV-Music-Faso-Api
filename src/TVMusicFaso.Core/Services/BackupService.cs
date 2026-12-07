using System.Diagnostics;
using Npgsql;

namespace TVMusicFaso.Core.Services;

public sealed class BackupService
{
    public const int RetentionCount = 14;

    /// <summary>Base sauvegardée quand aucune chaîne de connexion n'est fournie.</summary>
    public const string DefaultConnectionString =
        "Host=localhost;Port=5432;Database=tvmusicfaso;Username=tvmusic;Password=tvmusic";

    private readonly string _connectionString;

    /// <param name="connectionString">Base PostgreSQL à sauvegarder ; vide = <see cref="DefaultConnectionString"/>.</param>
    public BackupService(string? connectionString = null)
    {
        _connectionString = string.IsNullOrWhiteSpace(connectionString) ? DefaultConnectionString : connectionString;
    }

    /// <summary>
    /// Sauvegarde SQL : pg_dump de PostgreSQL installé sur ce poste (service Windows, Homebrew…),
    /// sinon pg_dump du conteneur Docker tvmusicfaso-postgres.
    /// </summary>
    public string BackupNow()
    {
        Directory.CreateDirectory(AppPaths.BackupDirectory);
        var destination = Path.Combine(
            AppPaths.BackupDirectory,
            $"tvmusicfaso-{DateTime.Now:yyyyMMdd-HHmmss}.sql");

        var localDump = ExternalTool.Find("pg_dump", null, PostgresBinFolders().ToArray());
        var start = localDump is not null ? LocalDump(localDump) : DockerDump();

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Impossible de lancer {Path.GetFileName(start.FileName)} pour la sauvegarde.");
        var error = process.StandardError.ReadToEndAsync();
        var sql = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(sql))
        {
            throw new InvalidOperationException(
                (localDump is not null
                    ? $"Sauvegarde PostgreSQL impossible avec {localDump}.\n"
                    : "Sauvegarde PostgreSQL impossible : pg_dump introuvable sur ce poste et conteneur Docker tvmusicfaso-postgres absent.\n")
                + error.GetAwaiter().GetResult());
        }

        File.WriteAllText(destination, sql);
        Prune();
        return destination;
    }

    public string? LastBackupPath =>
        Directory.EnumerateFiles(AppPaths.BackupDirectory, "tvmusicfaso-*.sql")
            .Concat(Directory.EnumerateFiles(AppPaths.BackupDirectory, "mediatheque-*.db"))
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .FirstOrDefault();

    public string BackupIfDue(TimeSpan maxAge)
    {
        var last = LastBackupPath;
        if (last is not null && DateTime.Now - File.GetCreationTime(last) < maxAge)
        {
            return last;
        }

        try
        {
            return BackupNow();
        }
        catch (Exception)
        {
            return last ?? string.Empty;
        }
    }

    /// <summary>Dossiers « bin » des PostgreSQL installés, version la plus récente d'abord.</summary>
    internal static IEnumerable<string> PostgresBinFolders()
    {
        if (!OperatingSystem.IsWindows())
        {
            yield return "/opt/homebrew/opt/postgresql@16/bin";
            yield return "/usr/local/opt/postgresql@16/bin";
            yield break;
        }

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL");
        if (!Directory.Exists(root))
        {
            yield break;
        }

        foreach (var version in Directory.EnumerateDirectories(root)
                     .Select(path => (Path: path, Number: int.TryParse(Path.GetFileName(path), out var number) ? number : 0))
                     .OrderByDescending(item => item.Number))
        {
            yield return Path.Combine(version.Path, "bin");
        }
    }

    private ProcessStartInfo LocalDump(string pgDump)
    {
        var connection = new NpgsqlConnectionStringBuilder(_connectionString);
        var start = NewStart(pgDump);
        start.ArgumentList.Add("--host");
        start.ArgumentList.Add(string.IsNullOrWhiteSpace(connection.Host) ? "localhost" : connection.Host);
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--username");
        start.ArgumentList.Add(connection.Username ?? "tvmusic");
        start.ArgumentList.Add("--no-password");
        start.ArgumentList.Add(connection.Database ?? "tvmusicfaso");
        // Mot de passe par variable d'environnement : il n'apparaît pas dans la liste des processus.
        start.Environment["PGPASSWORD"] = connection.Password ?? string.Empty;
        start.Environment["PGCLIENTENCODING"] = "UTF8";
        return start;
    }

    private static ProcessStartInfo DockerDump()
    {
        var start = NewStart("docker");
        foreach (var argument in new[] { "exec", "tvmusicfaso-postgres", "pg_dump", "-U", "tvmusic", "tvmusicfaso" })
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static ProcessStartInfo NewStart(string program) => new(program)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
        StandardOutputEncoding = System.Text.Encoding.UTF8
    };

    private static void Prune()
    {
        var files = Directory.EnumerateFiles(AppPaths.BackupDirectory, "tvmusicfaso-*.sql")
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .Skip(RetentionCount)
            .ToList();
        foreach (var file in files)
        {
            File.Delete(file);
        }
    }
}
