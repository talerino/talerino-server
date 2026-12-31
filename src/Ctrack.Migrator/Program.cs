using System.Runtime.InteropServices;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Migrator;
using Ctrack.Versions;

// Before everything else: passwords, keys and the web server's settings. In the service "prepare".
if (args is ["prepare", ..]) return Prepare.FromEnvironment().Run(args[1..], Console.In);

if (args is ["backup"])
{
    var super = Environment.GetEnvironmentVariable("CTRACK_BACKUP_CS") ?? throw new InvalidOperationException("Set CTRACK_BACKUP_CS to the superuser's connection string");
    using var stop = new CancellationTokenSource();
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
    var backup = new SystemBackup(super, Environment.GetEnvironmentVariable("BACKUP_AGE_RECIPIENT") ?? "",
        Environment.GetEnvironmentVariable("CTRACK_BACKUP_PATH") ?? "/data/backups", Console.Out, Environment.GetEnvironmentVariable("CTRACK_FILES_PATH"));
    try { await backup.RunAsync(stop.Token); }
    catch (OperationCanceledException) { }
    return 0;
}

// Back to the database from before the newest update. In the service "backup".
if (args is ["undo-update"])
    return await new BeforeUpdate(BeforeUpdate.Folder, Console.Out).UndoAsync(Environment.GetEnvironmentVariable("CTRACK_BACKUP_CS") ?? throw new InvalidOperationException("Set CTRACK_BACKUP_CS to the superuser's connection string"), Console.In, Console.Error);

// After the nightly backup: could this server's documents be opened again with what it has? In the service "backup", which sees both.
if (args is ["check-files"])
{
    var bad = await new SystemBackup(Environment.GetEnvironmentVariable("CTRACK_BACKUP_CS") ?? throw new InvalidOperationException("Set CTRACK_BACKUP_CS to the superuser's connection string"),
        "", "", Console.Out, Environment.GetEnvironmentVariable("CTRACK_FILES_PATH")).MissingAsync(default);
    if (bad > 0) Console.Error.WriteLine($"{bad} documents have no file on the disk, are damaged or were stored with another CTRACK_FILES_KEY. This backup can't bring them back.");
    return bad > 0 ? 1 : 0;
}

// For deploy/restore-check.sh: opens every document of a backup from beginning to end. The key and what the database knows come in on stdin.
if (args is ["check-files", var folder]) return await FileCheck.RunAsync(folder, Console.In, Console.Out, Console.Error);

// What deploy/backup.sh puts beside the parts of the nightly backup.
if (args is ["manifest"])
{
    await using var data = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("CTRACK_MIGRATOR_CS") ?? throw new InvalidOperationException("Set CTRACK_MIGRATOR_CS"));
    Console.WriteLine(CopyManifest.Of("server", await Migrations.NewestAsync(data, default)).ToJson());
    return 0;
}

// Before a restore: can this server take that copy? Its manifest comes in on stdin (docs/operations.md).
if (args is ["check-copy"])
{
    CopyManifest manifest;
    try { manifest = CopyManifest.Parse(await Console.In.ReadToEndAsync()); }
    catch (JsonException) { Console.Error.WriteLine("That is not the manifest.json of a Talerino copy."); return 2; }
    Console.WriteLine($"The copy was made on {manifest.MadeAt:yyyy-MM-dd HH:mm} UTC by server {Build.Name(manifest.ServerBuild)}. This server is {Build.Name(Build.Text)}.");
    if (manifest.Problem(Schema.Newest, Compatibility.Current.Copies.Format) is { } problem) { Console.WriteLine(problem); return 1; }
    Console.WriteLine("This server can take it.");
    return 0;
}

var connectionString = Environment.GetEnvironmentVariable("CTRACK_MIGRATOR_CS")
    ?? throw new InvalidOperationException("Set CTRACK_MIGRATOR_CS to the schema owner's connection string");
if (SignInLinks.Knows(args)) return await SignInLinks.RunAsync(connectionString, Environment.GetEnvironmentVariable("CTRACK_DOMAIN"), args, Console.Out, Console.Error, Console.In);
var directory = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "migrations");

Console.WriteLine($"Talerino server, {Build.Name(Build.Text)}");
if (await new BeforeUpdate(BeforeUpdate.Folder, Console.Out).MakeAsync(connectionString, directory) is { } noCopy)
{
    if (Environment.GetEnvironmentVariable("CTRACK_COPY_BEFORE_UPDATE") != "false")
    {
        Console.Error.WriteLine($"{noCopy} The update was not started and nothing was changed.");
        Console.Error.WriteLine("Make that possible, or put the version from before back. To update without a copy: CTRACK_COPY_BEFORE_UPDATE=false in .env");
        return 1;
    }
    Console.WriteLine($"{noCopy} Going on without, as CTRACK_COPY_BEFORE_UPDATE says.");
}
await Migrations.ApplyAsync(connectionString, directory, Console.Out);
return 0;
