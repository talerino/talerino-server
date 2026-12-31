using System.Diagnostics;
using Npgsql;

namespace Ctrack.Migrator;

/// <summary>
/// A copy of the database on the same server, made before an update changes it, and the way back to it. Not a backup: it is lost with the
/// server, and not encrypted, like the database beside it. No service that faces the internet has the volume.
/// </summary>
public sealed class BeforeUpdate(string directory, TextWriter say)
{
    public const int Keep = 3, Days = 30;
    private const string End = ".dump";

    public static string Folder => Environment.GetEnvironmentVariable("CTRACK_UPDATES_PATH") ?? "/data/updates";

    private IEnumerable<FileInfo> Copies() => Directory.Exists(directory)
        ? new DirectoryInfo(directory).EnumerateFiles("before-*" + End).OrderByDescending(f => f.Name, StringComparer.Ordinal) : [];

    /// <summary>What was deleted in Talerino isn't kept here for ever.</summary>
    public void Tidy(DateTime now)
    {
        foreach (var old in Copies().Where((f, i) => i >= Keep || f.LastWriteTimeUtc < now.AddDays(-Days)).ToList()) old.Delete();
    }

    /// <summary>Null: made, or nothing to copy. Otherwise why not; the update must not go on then.</summary>
    public async Task<string?> MakeAsync(string connectionString, string migrations, CancellationToken ct = default)
    {
        long size;
        await using (var data = NpgsqlDataSource.Create(connectionString))
        {
            await using var there = data.CreateCommand("select to_regclass('public.schema_migrations') is not null");
            if (await there.ExecuteScalarAsync(ct) is not true) return null;
            var done = new HashSet<string>(StringComparer.Ordinal);
            await using (var list = data.CreateCommand("select name from public.schema_migrations"))
            await using (var r = await list.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) done.Add(r.GetString(0));
            if (done.Count == 0 || Directory.GetFiles(migrations, "*.sql").All(f => done.Contains(Path.GetFileName(f)))) return null;
            await using var bytes = data.CreateCommand("select pg_database_size(current_database())");
            size = (long)(await bytes.ExecuteScalarAsync(ct))!;
        }
        // Asked only now: a new database, or one that doesn't change, needs no folder.
        if (!Directory.Exists(directory)) return $"There is no place for a copy of the database ({directory}): docker-compose.yml is from another version.";
        Tidy(DateTime.UtcNow);
        foreach (var half in Directory.EnumerateFiles(directory, "*.part")) File.Delete(half);
        if (new DriveInfo(directory).AvailableFreeSpace < size) return $"There is not enough free space for a copy of the database ({size >> 20} MB).";

        var target = Path.Combine(directory, $"before-{DateTime.UtcNow:yyyyMMddTHHmmssZ}{End}");
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        if (!await RunAsync("pg_dump", b, ["-Fc", "--no-password", "-f", target + ".part", b.Database!], ct)) { File.Delete(target + ".part"); return "The copy of the database could not be made."; }
        File.Move(target + ".part", target);
        say.WriteLine($"Copied the database before the update: {Path.GetFileName(target)}");
        Tidy(DateTime.UtcNow);
        return null;
    }

    /// <summary>"undo-update": the database as it was before the newest update. In the service "backup", which has the superuser's password.</summary>
    public async Task<int> UndoAsync(string superuser, TextReader answer, TextWriter wrong, CancellationToken ct = default)
    {
        if (Copies().FirstOrDefault() is not { } copy) { wrong.WriteLine("There is no copy from before an update."); return 1; }
        var b = new NpgsqlConnectionStringBuilder(superuser) { Pooling = false };
        var name = b.Database!;
        var (fresh, before) = (name + "_undo", $"{name}_replaced_{DateTime.UtcNow:yyyyMMddHHmmss}");
        b.Database = "postgres";
        await using var data = NpgsqlDataSource.Create(b.ConnectionString);
        async Task DoAsync(string sql) { await using var cmd = data.CreateCommand(sql); await cmd.ExecuteNonQueryAsync(ct); }

        await using (var busy = data.CreateCommand("select count(*) from pg_stat_activity where datname = @n"))
        {
            busy.Parameters.AddWithValue("n", name);
            if ((long)(await busy.ExecuteScalarAsync(ct))! > 0) { wrong.WriteLine("Something still uses the database. First: docker compose stop caddy api worker admin backup"); return 1; }
        }
        say.WriteLine($"The newest copy is from {copy.LastWriteTimeUtc:yyyy-MM-dd HH:mm} UTC. Everything entered since then will be missing.");
        say.WriteLine($"The database as it is now stays, under the name {before}.");
        say.Write("Type yes to go back to the copy: ");
        if ((await answer.ReadLineAsync(ct))?.Trim().ToLowerInvariant() != "yes") { say.WriteLine("\nNothing was changed."); return 1; }

        await DoAsync($"drop database if exists \"{fresh}\"");
        await DoAsync($"create database \"{fresh}\" owner ctrack_owner");
        if (!await RunAsync("pg_restore", b, ["--exit-on-error", "--no-password", "-d", fresh, copy.FullName], ct))
        {
            await DoAsync($"drop database \"{fresh}\"");
            wrong.WriteLine("The copy could not be put back. Nothing was changed.");
            return 1;
        }
        // Who may connect isn't in a dump (deploy/postgres/init-roles.sh).
        await DoAsync($"revoke all on database \"{fresh}\" from public");
        await DoAsync($"grant connect on database \"{fresh}\" to ctrack_app, ctrack_worker, ctrack_admin");
        await DoAsync($"grant create on database \"{fresh}\" to ctrack_owner");
        // Both names or none: broken off in between, there would be no database under the name that everything looks for.
        await DoAsync($"begin; alter database \"{name}\" rename to \"{before}\"; alter database \"{fresh}\" rename to \"{name}\"; commit");
        say.WriteLine($"\nDone. Now start the version from before: put its docker-compose.yml back, or CTRACK_VERSION=<its number> into .env, then docker compose up -d");
        say.WriteLine($"When everything is well, delete the other one: docker compose exec postgres dropdb -U postgres {before}");
        return 0;
    }

    /// <summary>PostgreSQL's own program. The password goes along in the environment, never in the arguments.</summary>
    private async Task<bool> RunAsync(string program, NpgsqlConnectionStringBuilder b, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(program, args) { RedirectStandardError = true };
        (start.Environment["PGHOST"], start.Environment["PGPORT"], start.Environment["PGUSER"], start.Environment["PGPASSWORD"]) = (b.Host, b.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), b.Username, b.Password);
        using var p = Process.Start(start)!;
        var said = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        // Its messages can quote a row, so only that it failed is said.
        if (p.ExitCode != 0) say.WriteLine($"{program} ended with code {p.ExitCode}, after {said.Split('\n').Length - 1} lines of messages.");
        return p.ExitCode == 0;
    }
}
