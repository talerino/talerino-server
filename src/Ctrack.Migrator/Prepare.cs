using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using Npgsql;

namespace Ctrack.Migrator;

/// <summary>
/// "prepare": runs before everything else at every start (deploy/docker-compose.yml). Makes the passwords and keys that nobody has set,
/// once, and puts what each container needs into a volume that only that container gets. So an installation is the stack file and an
/// address, and "docker inspect" shows no secret of a container.
/// What stands in .env counts before what was made here, so servers from before go on with theirs. A key that something could have been
/// stored with is never replaced: then this stops, and with it everything else. docs/deployment.md, "Passwords and keys"
/// </summary>
public sealed class Prepare(string keys, string database, string stack, Func<string, string?> given, TextWriter say, TextWriter wrong)
{
    public const string Kept = "keys.env";
    private const string SignIn = "CTRACK_SIGNIN_KEY", Public = "CTRACK_SIGNIN_PUBLIC_KEY", BankFile = "PLUGIN_BANK_KEY";

    /// <summary>
    /// All there are. Whatever is missing on a server that has a database already stops the start. A name that is added here later needs an
    /// exception in Make like the bank plugin's: servers from before can't have it yet.
    /// </summary>
    public static readonly string[] Names =
    [
        "POSTGRES_PASSWORD", "CTRACK_OWNER_PASSWORD", "CTRACK_APP_PASSWORD", "CTRACK_WORKER_PASSWORD", "CTRACK_ADMIN_DB_PASSWORD", "CTRACK_ADMIN_IDENTITY_PASSWORD",
        "CTRACK_WORKER_CREDENTIAL_KEY", "CTRACK_FILES_KEY", SignIn, "CTRACK_PASSWORD_KEY", BankFile,
    ];

    public static Prepare FromEnvironment() => new("/keys", "/data/postgres", Path.Combine(AppContext.BaseDirectory, "stack"), Environment.GetEnvironmentVariable, Console.Out, Console.Error);

    private string BankAt => Path.Combine(keys, "all", "plugin-bank.key");
    private string KeptAt => Path.Combine(keys, "all", Kept);

    public int Run(string[] args, TextReader? input = null) => args switch
    {
        [] => Alone(Make),
        ["show-keys"] => Show(),
        ["import-plugin-key", "bank"] => Alone(() => Import((input?.ReadToEnd() ?? "").Trim())),
        _ => Unknown(),
    };

    /// <summary>Two at the same moment ("up" twice, or beside a release) would each make keys, and one of them would be lost.</summary>
    private int Alone(Func<int> work)
    {
        Directory.CreateDirectory(Path.Combine(keys, "all"));
        using var held = Hold(Path.Combine(keys, "all", ".lock"), DateTime.UtcNow.AddMinutes(1));
        return work();
    }

    private static FileStream Hold(string path, DateTime until)
    {
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(200); }
        }
    }

    private int Unknown()
    {
        wrong.WriteLine("Use: prepare   or: prepare show-keys   or: prepare import-plugin-key bank < file");
        return 2;
    }

    private Dictionary<string, string> Read()
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(KeptAt)) return found;
        foreach (var line in File.ReadAllLines(KeptAt))
            if (line.IndexOf('=') is > 0 and var at && at < line.Length - 1) found[line[..at]] = line[(at + 1)..];
        return found;
    }

    private int Make()
    {
        var kept = Read();
        var first = !File.Exists(KeptAt);
        // PostgreSQL's own first start leaves this file. Whatever was stored so far was stored with the passwords and keys of then.
        // Listed and not only asked for: when it can't be looked at, that is an error and not "nothing there".
        bool used;
        try { used = Directory.EnumerateFileSystemEntries(database).Any(e => Path.GetFileName(e) == "PG_VERSION"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { wrong.WriteLine($"The database's folder can't be looked at ({e.GetType().Name}). Nothing was changed."); return 1; }
        var now = new Dictionary<string, string>(StringComparer.Ordinal);
        var made = new List<string>();
        var missing = new List<string>();
        foreach (var name in Names)
        {
            var value = Given(name) ?? kept.GetValueOrDefault(name) ?? (name == BankFile && File.Exists(BankAt) ? File.ReadAllText(BankAt).Trim() : null);
            if (value is null)
            {
                // What is kept here was once complete, so one that is gone was lost, and something may be stored with it.
                // The bank plugin's came later than .env: servers from before have none, or one in a file (start-stack.sh brings it).
                if (used && !(first && name == BankFile)) { missing.Add(name); continue; }
                value = New(name);
                made.Add(name);
            }
            if (value.Any(char.IsControl)) { wrong.WriteLine($"{name} holds a line break or another character that can't be typed."); return 1; }
            now[name] = value;
        }
        if (missing.Count > 0)
        {
            wrong.WriteLine($"There is a database already, but its passwords and keys are not all here: {string.Join(", ", missing)}.");
            wrong.WriteLine("Put them into .env, from your password manager or a backup. New ones could not open what is stored. Nothing was changed.");
            return 1;
        }
        if (PublicHalf(now[SignIn], out var half) || Given(Public) is { } other && (half = other) != "") now[Public] = half!;
        else wrong.WriteLine($"{SignIn} is not a key as it is made here; secrets of sign-in methods can't be stored in the console.");

        if (Names.Any(n => kept.GetValueOrDefault(n) != now[n]))
        {
            if (!first)
            {
                // Each one stays: after two changes in a row the first is still the one that opens what is stored.
                var before = $"{KeptAt}.before-{DateTime.UtcNow:yyyyMMddTHHmmssfffffff}";
                File.Copy(KeptAt, before);
                if (Names.Where(n => kept.TryGetValue(n, out var old) && old != now[n]).ToList() is { Count: > 0 } changed)
                    say.WriteLine($"Taken from .env in place of what was kept: {string.Join(", ", changed)}. The ones of before are beside it, in {Path.GetFileName(before)}.");
            }
            Write(KeptAt, string.Concat(Names.Select(n => $"{n}={now[n]}\n")), secret: true);
        }
        Deal(now);
        if (made.Count > 0)
        {
            say.WriteLine(made.Count == Names.Length ? "Passwords and keys were made for this installation." : $"Made: {string.Join(", ", made)}.");
            say.WriteLine("Keep a copy of them in your password manager: docker compose run --rm prepare show-keys");
        }
        return 0;
    }

    private string? Given(string name) => given(name)?.Trim() is { Length: > 0 } v ? v : null;

    private static string New(string name)
    {
        if (name != SignIn) return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var pair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(pair.ExportPkcs8PrivateKey());
    }

    private static bool PublicHalf(string key, [NotNullWhen(true)] out string? half)
    {
        half = null;
        try
        {
            using var pair = ECDiffieHellman.Create();
            pair.ImportPkcs8PrivateKey(Convert.FromBase64String(key), out _);
            half = Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo());
            return true;
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return false; }
    }

    /// <summary>To each container what it needs and nothing else. The volumes are mounted only there, so the files can be readable for its user.</summary>
    private void Deal(Dictionary<string, string> k)
    {
        static string Db(string database, string user, string password, int? pool = null)
        {
            var b = new NpgsqlConnectionStringBuilder { Host = "postgres", Database = database, Username = user, Password = password };
            if (pool is { } most) b.MaxPoolSize = most;
            return b.ConnectionString;
        }
        void Env(string part, params (string Name, string? Value)[] values) =>
            Write(Path.Combine(keys, part, "env"), string.Concat(values.Where(v => v.Value is not null).Select(v => $"{v.Name}={v.Value}\n")));

        Env("postgres", [.. Names[1..6].Select(n => (n, (string?)k[n]))]);
        Write(Path.Combine(keys, "postgres", "postgres-password"), k["POSTGRES_PASSWORD"]);
        Write(Path.Combine(keys, "postgres", "10-roles.sh"), File.ReadAllText(Path.Combine(stack, "init-roles.sh")), run: true);

        Env("migrator", ("CTRACK_MIGRATOR_CS", Db("ctrack", "ctrack_owner", k["CTRACK_OWNER_PASSWORD"])));
        // Each connection costs memory, and the others need some of the database's 100.
        Env("api", ("ConnectionStrings__App", Db("ctrack", "ctrack_app", k["CTRACK_APP_PASSWORD"], 20)), ("Auth__SignInKey", k[SignIn]), ("Auth__PasswordKey", k["CTRACK_PASSWORD_KEY"]), ("Files__Key", k["CTRACK_FILES_KEY"]));
        Env("worker", ("ConnectionStrings__Worker", Db("ctrack", "ctrack_worker", k["CTRACK_WORKER_PASSWORD"])), ("Worker__CredentialKey", k["CTRACK_WORKER_CREDENTIAL_KEY"]));
        // The last three go into the encrypted copy, so that it can be restored.
        Env("backup", ("CTRACK_BACKUP_CS", Db("ctrack", "postgres", k["POSTGRES_PASSWORD"])), ("CTRACK_FILES_KEY", k["CTRACK_FILES_KEY"]), (SignIn, k[SignIn]), ("CTRACK_PASSWORD_KEY", k["CTRACK_PASSWORD_KEY"]));
        // The console seals secrets with the public half and can't open one. It learns that there is a key, never which.
        Env("admin", ("ConnectionStrings__AdminIdentity", Db("ctrack_admin", "ctrack_admin_identity", k["CTRACK_ADMIN_IDENTITY_PASSWORD"])), ("ConnectionStrings__AppDirectory", Db("ctrack", "ctrack_admin", k["CTRACK_ADMIN_DB_PASSWORD"])),
            ("SignIn__PublicKey", k.GetValueOrDefault(Public)), ("SignIn__PasswordKeySet", "true"), ("Files__KeySet", "true"));
        Write(Path.Combine(keys, "plugin-bank", "plugin_bank_key"), k[BankFile] + "\n");
        Write(Path.Combine(keys, "caddy", "Caddyfile"), File.ReadAllText(Path.Combine(stack, "Caddyfile")).Replace("{$CTRACK_CADDY_OPTION}", CaddyOption(Given("CTRACK_DOMAIN") ?? "localhost", Given("CTRACK_CADDY_OPTION")), StringComparison.Ordinal));
    }

    /// <summary>What Caddy has to know when no public certificate is possible for this address. Empty: it gets one.</summary>
    public static string CaddyOption(string address, string? set)
    {
        if (set is not null) return set;
        if (IPAddress.TryParse(address, out _)) return "default_sni " + address;
        string[] home = [".local", ".lan", ".home", ".internal", ".localhost", ".localdomain", ".home.arpa", ".fritz.box"];
        return !address.Contains('.') || home.Any(h => address.EndsWith(h, StringComparison.OrdinalIgnoreCase)) ? "local_certs" : "";
    }

    /// <summary>Whole or not at all, and only when it changes: Caddy looks at its file.</summary>
    private static void Write(string path, string text, bool secret = false, bool run = false)
    {
        var mode = secret ? UnixFileMode.UserRead | UnixFileMode.UserWrite
            : UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead | (run ? UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : 0);
        if (File.Exists(path) && File.ReadAllText(path) == text && (OperatingSystem.IsWindows() || File.GetUnixFileMode(path) == mode)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var half = path + ".new";
        File.Delete(half);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var w = new StreamWriter(half, options)) w.Write(text);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(half, mode);
        File.Move(half, path, overwrite: true);
    }

    private int Show()
    {
        var kept = Read();
        if (kept.Count == 0) { wrong.WriteLine("Nothing is kept here yet: docker compose up -d"); return 1; }
        // As .env takes them: in another installation, or after a loss, these lines bring everything back.
        foreach (var name in Names) if (kept.TryGetValue(name, out var v)) say.WriteLine($"{name}={(v.Any(c => c is '$' or '#' or '\'' or '"' or ' ' or '\\') ? $"'{v.Replace("'", "\\'")}'" : v)}");
        return 0;
    }

    /// <summary>From secrets/plugin-bank.key, where servers up to build 120 have it. The file counts: what the plugin has stored was stored with it.</summary>
    private int Import(string key)
    {
        var bytes = new byte[key.Length];
        if (!Convert.TryFromBase64String(key, bytes, out var length) || length != 32) { wrong.WriteLine("That is not the key of a plugin."); return 1; }
        var kept = Read();
        if (kept.GetValueOrDefault(BankFile) == key) return 0;
        // Before the first "prepare": its own file, so that the rest isn't taken for complete.
        kept[BankFile] = key;
        if (kept.Count > 1) Write(KeptAt, string.Concat(kept.Select(x => $"{x.Key}={x.Value}\n")), secret: true);
        else Write(BankAt, key, secret: true);
        Write(Path.Combine(keys, "plugin-bank", "plugin_bank_key"), key + "\n");
        say.WriteLine("The key of the bank plugin was taken over.");
        return 0;
    }
}
