using BlueNilePds.Pds.ActorStore.Db;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: dotnet run --project src/Tools/Migration -- <actor-store-directory>");
    return 2;
}

var actorDirectory = Path.GetFullPath(args[0]);
if (!Directory.Exists(actorDirectory))
{
    Console.Error.WriteLine($"Actor store directory does not exist: {actorDirectory}");
    return 2;
}

var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
var upgraded = 0;
var current = 0;
foreach (var shard in Directory.EnumerateDirectories(actorDirectory, "*", options))
{
    foreach (var actor in Directory.EnumerateDirectories(shard, "*", options))
    {
        var path = Path.Combine(actor, "store.sqlite");
        if (!File.Exists(path))
            continue;

        try
        {
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            };
            var dbOptions = new DbContextOptionsBuilder<ActorStoreDb>()
                .UseSqlite(connection.ToString())
                .Options;
            await using var db = new ActorStoreDb(dbOptions);
            if ((await db.Database.GetPendingMigrationsAsync()).Any())
            {
                await db.Database.MigrateAsync();
                upgraded++;
                Console.WriteLine($"Upgraded {path}");
            }
            else
            {
                current++;
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Stopped at {path} after upgrading {upgraded} stores: {error.Message}");
            return 1;
        }
    }
}

Console.WriteLine($"Upgraded {upgraded} stores. Already current: {current}.");
return 0;
