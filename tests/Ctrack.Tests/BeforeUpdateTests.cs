using Ctrack.Migrator;

namespace Ctrack.Tests;

public sealed class BeforeUpdateTests
{
    /// <summary>An update that changes the database doesn't go on without a copy, also when there is no place for one.</summary>
    [Fact]
    public async Task Without_a_place_for_the_copy_the_update_stops()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var nowhere = Path.Combine(Path.GetTempPath(), $"none-{Guid.NewGuid():N}");
        var migrations = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var copy = new BeforeUpdate(nowhere, TextWriter.Null);
            var db = (await TestDatabase.CreateAsync()).ConnectionString("super");
            // Nothing to change: nothing to copy.
            Assert.Null(await copy.MakeAsync(db, migrations));
            await File.WriteAllTextAsync(Path.Combine(migrations, "9999_new.sql"), "select 1;");
            Assert.Contains("no place for a copy", await copy.MakeAsync(db, migrations));
            Assert.False(Directory.Exists(nowhere));
        }
        finally { Directory.Delete(migrations, true); }
    }
}
