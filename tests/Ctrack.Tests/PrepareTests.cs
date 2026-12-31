using System.Diagnostics;
using System.Security.Cryptography;
using Ctrack.Core;
using Ctrack.Migrator;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>"prepare": passwords and keys are made once and never replaced (deploy/docker-compose.yml). With real containers: deploy/two-files.test.sh.</summary>
public sealed class PrepareTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ctrack-prepare-").FullName;
    private readonly Dictionary<string, string> _env = [];
    private string _said = "";

    public PrepareTests() { Directory.CreateDirectory(Path.Combine(_root, "db")); }
    public void Dispose() => Directory.Delete(_root, true);

    private int Run(params string[] args) => Run(null, args);
    private int Run(string? input, string[] args)
    {
        var said = new StringWriter();
        var code = new Prepare(Path.Combine(_root, "keys"), Path.Combine(_root, "db"), Path.Combine(AppContext.BaseDirectory, "stack"), _env.GetValueOrDefault, said, said).Run(args, input is null ? null : new StringReader(input));
        _said = said.ToString();
        return code;
    }

    private string At(string file) => File.ReadAllText(Path.Combine(_root, "keys", file));
    private Dictionary<string, string> Env(string part) => File.ReadAllLines(Path.Combine(_root, "keys", part, "env")).Select(l => l.Split('=', 2)).ToDictionary(l => l[0], l => l[1]);
    private void Used() => File.WriteAllText(Path.Combine(_root, "db", "PG_VERSION"), "17");
    private string Password(string part, string name) => new NpgsqlConnectionStringBuilder(Env(part)[name]).Password!;

    [Fact]
    public void A_new_installation_gets_everything_once()
    {
        Assert.Equal(0, Run());
        Assert.Contains("show-keys", _said);
        var kept = At("all/keys.env");
        Assert.DoesNotContain(kept.Split('\n', StringSplitOptions.RemoveEmptyEntries), l => _said.Contains(l.Split('=', 2)[1]));
        Assert.Equal(Prepare.Names.Length, kept.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2)[1]).Distinct().Count());
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_root, "keys", "all", "keys.env")));
        Used();
        Assert.Equal(0, Run());
        Assert.Equal("", _said);
        Assert.Equal(kept, At("all/keys.env"));

        // The halves fit: what the console seals, the API opens.
        using var mine = SealedBox.ReadPrivate(Env("api")["Auth__SignInKey"]);
        Assert.Equal("x", SealedBox.Open(mine, SealedBox.Seal(Env("admin")["SignIn__PublicKey"], "x", "p"), "p"));
        Assert.Equal(32, Convert.FromBase64String(Env("api")["Files__Key"]).Length);
        Assert.Equal(32, Convert.FromBase64String(At("plugin-bank/plugin_bank_key").Trim()).Length);
        // Everybody signs in to the database with the password that the first start gives this role.
        var roles = Env("postgres");
        Assert.Equal(roles["CTRACK_APP_PASSWORD"], Password("api", "ConnectionStrings__App"));
        Assert.Equal(roles["CTRACK_OWNER_PASSWORD"], Password("migrator", "CTRACK_MIGRATOR_CS"));
        Assert.Equal(roles["CTRACK_WORKER_PASSWORD"], Password("worker", "ConnectionStrings__Worker"));
        Assert.Equal(roles["CTRACK_ADMIN_DB_PASSWORD"], Password("admin", "ConnectionStrings__AppDirectory"));
        Assert.Equal(roles["CTRACK_ADMIN_IDENTITY_PASSWORD"], Password("admin", "ConnectionStrings__AdminIdentity"));
        Assert.Equal(At("postgres/postgres-password"), Password("backup", "CTRACK_BACKUP_CS"));
    }

    [Fact]
    public void Nobody_gets_what_belongs_to_another()
    {
        Run();
        var kept = At("all/keys.env").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2)).ToDictionary(l => l[0], l => l[1]);
        string[] Has(string part) => [.. kept.Where(k => k.Key != "CTRACK_SIGNIN_PUBLIC_KEY" && Directory.GetFiles(Path.Combine(_root, "keys", part)).Any(f => File.ReadAllText(f).Contains(k.Value))).Select(k => k.Key).Order(StringComparer.Ordinal)];
        Assert.Equal(["CTRACK_APP_PASSWORD", "CTRACK_FILES_KEY", "CTRACK_PASSWORD_KEY", "CTRACK_SIGNIN_KEY"], Has("api"));
        Assert.Equal(["CTRACK_WORKER_CREDENTIAL_KEY", "CTRACK_WORKER_PASSWORD"], Has("worker"));
        Assert.Equal(["CTRACK_ADMIN_DB_PASSWORD", "CTRACK_ADMIN_IDENTITY_PASSWORD"], Has("admin"));
        Assert.Equal(["CTRACK_OWNER_PASSWORD"], Has("migrator"));
        Assert.Equal(["CTRACK_FILES_KEY", "CTRACK_PASSWORD_KEY", "CTRACK_SIGNIN_KEY", "POSTGRES_PASSWORD"], Has("backup"));
        Assert.Equal(["PLUGIN_BANK_KEY"], Has("plugin-bank"));
        Assert.Empty(Has("caddy"));
    }

    [Fact]
    public void A_database_without_its_keys_stops_everything()
    {
        Used();
        Assert.Equal(1, Run());
        Assert.Contains("There is a database already", _said);
        Assert.False(Directory.Exists(Path.Combine(_root, "keys", "api")));
        // Also when only one is missing.
        foreach (var name in Prepare.Names.Where(n => n is not ("CTRACK_FILES_KEY" or "PLUGIN_BANK_KEY"))) _env[name] = "given";
        Assert.Equal(1, Run());
        Assert.Contains("not all here: CTRACK_FILES_KEY.", _said);
        // Nor when the folder can't be looked at.
        Directory.Delete(Path.Combine(_root, "db"), true);
        Assert.Equal(1, Run());
        Assert.Contains("can't be looked at", _said);
    }

    /// <summary>What is kept may be damaged: a line gone, a value gone, the file emptied or cut off. Then nothing is made anew and nothing is changed.</summary>
    [Fact]
    public void Kept_keys_that_are_not_whole_stop_everything()
    {
        Run();
        Used();
        var file = Path.Combine(_root, "keys", "all", "keys.env");
        var whole = File.ReadAllText(file);
        var api = At("api/env");
        void Broken(string text, string says)
        {
            File.WriteAllText(file, text);
            Assert.Equal(1, Run());
            Assert.Contains(says, _said);
            Assert.Equal(text, File.ReadAllText(file));
            Assert.Equal(api, At("api/env"));
        }
        foreach (var name in Prepare.Names)
        {
            var line = whole.Split('\n').Single(l => l.StartsWith(name + "=", StringComparison.Ordinal));
            Broken(whole.Replace(line + "\n", "", StringComparison.Ordinal), name);
            Broken(whole.Replace(line, name + "=", StringComparison.Ordinal), name);
        }
        Broken("", "There is a database already");
        Broken(whole[..(whole.Length / 2)], "There is a database already");
        File.WriteAllText(file, whole);
        Assert.Equal(0, Run());
    }

    [Fact]
    public async Task Two_at_the_same_moment_make_one_set_of_keys()
    {
        var both = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
        {
            var said = new StringWriter();
            var code = new Prepare(Path.Combine(_root, "keys"), Path.Combine(_root, "db"), Path.Combine(AppContext.BaseDirectory, "stack"), _ => null, said, said).Run([]);
            return (code, Made: said.ToString().Contains("were made", StringComparison.Ordinal));
        }));
        var all = await Task.WhenAll(both);
        Assert.All(all, x => Assert.Equal(0, x.code));
        Assert.Single(all, x => x.Made);
    }

    [Fact]
    public void A_server_from_before_goes_on_with_what_stands_in_its_env()
    {
        Used();
        foreach (var name in Prepare.Names.Where(n => n != "PLUGIN_BANK_KEY")) _env[name] = $"{name} with $ = ; ' \" and spaces";
        var bank = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Assert.Equal(0, Run(bank + "\n", ["import-plugin-key", "bank"]));
        Assert.Equal(0, Run());
        Assert.Equal(_env["CTRACK_APP_PASSWORD"], Password("api", "ConnectionStrings__App"));
        Assert.Equal(_env["CTRACK_FILES_KEY"], Env("api")["Files__Key"]);
        Assert.Equal(bank, At("plugin-bank/plugin_bank_key").Trim());
        // They can be taken out of .env afterwards, and one that is changed there counts.
        var before = _env["CTRACK_OWNER_PASSWORD"];
        _env.Clear();
        Assert.Equal(0, Run());
        Assert.Equal(before, Password("migrator", "CTRACK_MIGRATOR_CS"));
        _env["CTRACK_OWNER_PASSWORD"] = "another";
        Assert.Equal(0, Run());
        Assert.Equal("another", Password("migrator", "CTRACK_MIGRATOR_CS"));
        Assert.Contains("Taken from .env in place of what was kept: CTRACK_OWNER_PASSWORD.", _said);
        Assert.DoesNotContain("another", _said);
        // After another change the first is still there.
        _env["CTRACK_OWNER_PASSWORD"] = "a third";
        Assert.Equal(0, Run());
        Assert.Contains(Directory.GetFiles(Path.Combine(_root, "keys", "all"), "keys.env.before-*"), f => File.ReadAllText(f).Contains(before, StringComparison.Ordinal));
        // The file of the plugin counts, whenever it comes; anything else is refused.
        var other = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Assert.Equal(0, Run(other, ["import-plugin-key", "bank"]));
        Assert.Equal(0, Run());
        Assert.Equal(other, At("plugin-bank/plugin_bank_key").Trim());
        Assert.Equal(1, Run("short", ["import-plugin-key", "bank"]));
    }

    [Fact]
    public void What_is_shown_brings_an_installation_back()
    {
        Assert.Equal(1, Run("show-keys"));
        Run();
        var kept = At("all/keys.env");
        Assert.Equal(0, Run("show-keys"));
        foreach (var line in _said.Split('\n', StringSplitOptions.RemoveEmptyEntries)) _env[line.Split('=', 2)[0]] = line.Split('=', 2)[1].TrimEnd('\r');
        Directory.Delete(Path.Combine(_root, "keys"), true);
        Used();
        Assert.Equal(0, Run());
        Assert.Equal(kept, At("all/keys.env"));
        Assert.Equal(2, Run("something"));
    }

    [Theory]
    [InlineData("budget.example.com", null, "")]
    [InlineData("localhost", null, "local_certs")]
    [InlineData("nas", null, "local_certs")]
    [InlineData("nas.fritz.box", null, "local_certs")]
    [InlineData("192.168.1.10", null, "default_sni 192.168.1.10")]
    [InlineData("192.168.1.10", "local_certs", "local_certs")]
    public void The_address_decides_about_the_certificate(string address, string? set, string expected)
    {
        Assert.Equal(expected, Prepare.CaddyOption(address, set));
        (_env["CTRACK_DOMAIN"], _env["CTRACK_CADDY_OPTION"]) = (address, set ?? "");
        Run();
        Assert.DoesNotContain("CTRACK_CADDY_OPTION}", At("caddy/Caddyfile"));
        Assert.Contains("\n\t" + expected + "\n", At("caddy/Caddyfile").ReplaceLineEndings("\n"));
    }

    /// <summary>The start of every container, with a stand-in for .NET that says what it was given.</summary>
    [Fact]
    public async Task A_container_starts_with_its_own_keys()
    {
        if (OperatingSystem.IsWindows()) return;
        _env["CTRACK_APP_PASSWORD"] = "a$(touch x) `b` \\n 'c' \"d\";e=f";
        Run();
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "app", "api"));
        File.WriteAllText(Path.Combine(bin, "dotnet"), "#!/bin/sh\nprintf '%s\\n' \"$1\" \"$ConnectionStrings__App\" \"$Files__Key\"\n");
        File.SetUnixFileMode(Path.Combine(bin, "dotnet"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var script = Path.Combine(TestDatabase.FindMigrations(), "..", "..", "deploy", "talerino.sh");
        var start = new ProcessStartInfo("sh", [script, "api"]) { RedirectStandardOutput = true, WorkingDirectory = _root };
        (start.Environment["PATH"], start.Environment["TALERINO_APP"], start.Environment["TALERINO_KEYS"], start.Environment["Files__Key"]) = ($"{bin}:{Environment.GetEnvironmentVariable("PATH")}", Path.Combine(_root, "app"), Path.Combine(_root, "keys", "api"), "from the stack file");
        using var p = Process.Start(start)!;
        var lines = (await p.StandardOutput.ReadToEndAsync()).Split('\n');
        Assert.Equal("Ctrack.Api.dll", lines[0]);
        Assert.Equal(_env["CTRACK_APP_PASSWORD"], new NpgsqlConnectionStringBuilder(lines[1]).Password);
        Assert.Equal("from the stack file", lines[2]);
        Assert.False(File.Exists(Path.Combine(_root, "app", "api", "x")));
    }
}
