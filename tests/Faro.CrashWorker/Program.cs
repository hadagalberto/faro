using System.Text.Json.Serialization;
using Faro;
using Faro.Payload;

// Child process used by the crash tests (WalDurabilityTests, CheckpointCrashWindowTests). Every
// mode ends in Environment.FailFast or an external kill, so no Dispose/finalizer can flush on the
// way out: only data the library already handed to the OS (or fsynced) survives.
//
//   <db path> <durability> <count>                  one UpsertBatch of <count> records, then crash
//   <db path> <durability> <count> single           <count> single Upsert calls, no Flush, then crash
//   <db path> <durability> <count> checkpoint-crash drop + re-create a collection, then crash right
//                                                   after the checkpoint rename, before the WAL reset
//   <db path> <durability> <start> upsert-forever   single upserts from key <start>, printing each
//                                                   acknowledged key, until the parent kills it
//   <db path> <durability> 0 hold-open              open the database, print "ready", wait for a
//                                                   line on stdin, then dispose and exit 0
//   <db path> <durability> <stage> purge-crash      checkpoint a sentinel record, delete it, then
//                                                   crash inside Purge at <stage>: 0 after the
//                                                   rename, 1 after overwriting the replaced
//                                                   checkpoint, 2 after overwriting the WAL
//   <db path> <durability> <stage> rekey-crash      checkpoint plaintext records (the sentinel in the
//                                                   checkpoint and the WAL), then crash inside
//                                                   Rekey to the worker key at <stage>: 0 after the
//                                                   rename, 1 after overwriting the replaced
//                                                   checkpoint, 2 after overwriting the WAL
//
// An optional fifth argument "encrypted" opens the database with encryption at rest, using the
// synthetic test key byte i = 0x5A ^ i (EncryptedWalTests and RekeyCrashTests reopen with it).
if (args.Length < 3)
{
    throw new ArgumentException("expected: <db path> <durability> <record count> [batch|single|checkpoint-crash|upsert-forever|hold-open|purge-crash|rekey-crash] [encrypted]");
}

string path = args[0];
var durability = (Durability)int.Parse(args[1]);
int count = int.Parse(args[2]);
string mode = args.Length > 3 ? args[3] : "batch";
using FaroEncryption? encryption = args.Length > 4 && args[4] == "encrypted"
    ? FaroEncryption.FromKey(WorkerOptions.KeyBytes())
    : null;

using var db = FaroDb.Open(path, new FaroOptions { Durability = durability, Encryption = encryption });

switch (mode)
{
    case "batch":
    {
        FaroDbCollection<WorkerDoc> docs = db.GetOrCreateCollection("docs", WorkerOptions.Create());
        var items = new List<(int Key, float[] Vector, WorkerDoc Payload)>(count);
        for (int i = 0; i < count; i++)
        {
            items.Add((i, WorkerOptions.Vector(i), WorkerOptions.Doc(i)));
        }

        docs.UpsertBatch(items);
        break;
    }

    case "single":
    {
        FaroDbCollection<WorkerDoc> docs = db.GetOrCreateCollection("docs", WorkerOptions.Create());
        for (int i = 0; i < count; i++)
        {
            docs.Upsert(i, WorkerOptions.Vector(i), WorkerOptions.Doc(i));
        }

        break;
    }

    case "checkpoint-crash":
    {
        // Improvement item 4 scenario: a collection is dropped and re-created, so replaying the
        // stale log on top of the new checkpoint would create it twice.
        FaroDbCollection<WorkerDoc> first = db.GetOrCreateCollection("x", WorkerOptions.Create());
        first.Upsert(1, WorkerOptions.Vector(1), WorkerOptions.Doc(1));
        first.Upsert(2, WorkerOptions.Vector(2), WorkerOptions.Doc(2));
        db.DeleteCollection("x");
        FaroDbCollection<WorkerDoc> second = db.GetOrCreateCollection("x", WorkerOptions.Create());
        second.Upsert(1, WorkerOptions.Vector(11), WorkerOptions.Doc(11));
        db.Flush();
        FaroDb.TestHooks.AfterCheckpointRename = () => Environment.FailFast("faro-crash-after-checkpoint-rename");
        db.Checkpoint();
        throw new InvalidOperationException("the checkpoint hook did not fire");
    }

    case "upsert-forever":
    {
        FaroDbCollection<WorkerDoc> docs = db.GetOrCreateCollection("docs", WorkerOptions.Create());
        for (int i = count; ; i++)
        {
            docs.Upsert(i, WorkerOptions.Vector(i), WorkerOptions.Doc(i));
            Console.Out.WriteLine(i);
            Console.Out.Flush();
        }
    }

    case "purge-crash":
    {
        // Secure delete (docs/design/secure-delete.md): the sentinel sits in the checkpoint that
        // Purge replaces and in the WAL it overwrites when the process dies.
        FaroDbCollection<string, WorkerDoc> docs = db.GetOrCreateCollection<string, WorkerDoc>("docs", WorkerOptions.Create());
        for (int i = 0; i < 8; i++)
        {
            docs.Upsert($"live-{i}", WorkerOptions.Vector(i), WorkerOptions.Doc(i));
        }

        docs.Upsert(WorkerOptions.SentinelKey, WorkerOptions.SentinelVector(), WorkerOptions.SentinelDoc());
        db.Checkpoint();
        docs.Upsert(WorkerOptions.SentinelKey, WorkerOptions.SentinelVector(), WorkerOptions.SentinelDoc());
        docs.Delete(WorkerOptions.SentinelKey);
        db.Flush();
        switch (count)
        {
            case 0:
                FaroDb.TestHooks.AfterCheckpointRename = () => Environment.FailFast("faro-crash-purge-stage-0");
                break;
            case 1:
                FaroDb.TestHooks.AfterReplacedCheckpointOverwrite = _ => Environment.FailFast("faro-crash-purge-stage-1");
                break;
            default:
                FaroDb.TestHooks.AfterWalOverwrite = _ => Environment.FailFast("faro-crash-purge-stage-2");
                break;
        }

        db.Purge();
        throw new InvalidOperationException("the purge hook did not fire");
    }

    case "rekey-crash":
    {
        // Encryption at rest (docs/design/encryption-at-rest.md, "Key change"): a plaintext
        // database is rekeyed to the worker key and the process dies part-way.
        FaroDbCollection<string, WorkerDoc> docs = db.GetOrCreateCollection<string, WorkerDoc>("docs", WorkerOptions.Create());
        for (int i = 0; i < 8; i++)
        {
            docs.Upsert($"live-{i}", WorkerOptions.Vector(i), WorkerOptions.Doc(i));
        }

        docs.Upsert(WorkerOptions.SentinelKey, WorkerOptions.SentinelVector(), WorkerOptions.SentinelDoc());
        db.Checkpoint();
        docs.Upsert("wal-only", WorkerOptions.Vector(9), WorkerOptions.SentinelDoc());
        db.Flush();
        switch (count)
        {
            case 0:
                FaroDb.TestHooks.AfterCheckpointRename = () => Environment.FailFast("faro-crash-rekey-stage-0");
                break;
            case 1:
                FaroDb.TestHooks.AfterReplacedCheckpointOverwrite = _ => Environment.FailFast("faro-crash-rekey-stage-1");
                break;
            default:
                FaroDb.TestHooks.AfterWalOverwrite = _ => Environment.FailFast("faro-crash-rekey-stage-2");
                break;
        }

        // Never disposed: the process dies inside Rekey.
        db.Rekey(FaroEncryption.FromKey(WorkerOptions.KeyBytes()));
        throw new InvalidOperationException("the rekey hook did not fire");
    }

    case "hold-open":
    {
        // Improvement item 12c: a second process must not be able to open the same database.
        Console.Out.WriteLine("ready");
        Console.Out.Flush();
        Console.In.ReadLine();
        return 0;
    }

    default:
        throw new ArgumentException($"unknown mode '{mode}'");
}

Environment.FailFast("faro-crash-probe");
return 1;

internal static class WorkerOptions
{
    internal static CollectionOptions<WorkerDoc> Create() => new()
    {
        Dimensions = 16,
        Distance = Distance.DotProduct,
        Index = new HnswOptions { M = 8, EfConstruction = 64, EfSearch = 32, Seed = 0x5EED },
        Serializer = new SourceGenPayloadSerializer<WorkerDoc>(WorkerContext.Default.WorkerDoc),
        Schema = new PayloadSchema<WorkerDoc>()
            .Keyword("tenant", d => d.Tenant)
            .Numeric("year", d => d.Year)
            .Bool("active", d => d.Active)
            .Tags("tags", d => d.Tags)
            .FullText("text", d => d.Text),
        DefaultEfSearch = 32,
    };

    internal static float[] Vector(int i)
    {
        var vector = new float[16];
        vector[i % 16] = 1f;
        return vector;
    }

    internal static WorkerDoc Doc(int i) => new() { Tenant = "acme", Year = 2020 + i, Text = "gato" };

    internal const string SentinelKey = "worker-key-sentinel-9e4d";

    /// <summary>A synthetic test key (byte i = 0x5A ^ i), never real key material.</summary>
    internal static byte[] KeyBytes() => Enumerable.Range(0, 32).Select(i => (byte)(0x5A ^ i)).ToArray();

    internal const string SentinelTenant = "worker-tenant-sentinel-0b6f";

    internal static float[] SentinelVector() => Enumerable.Range(0, 16).Select(i => 31337.5f + i).ToArray();

    internal static WorkerDoc SentinelDoc() => new() { Tenant = SentinelTenant, Year = 1999, Text = "gato" };
}

internal sealed class WorkerDoc
{
    public string Tenant { get; set; } = string.Empty;
    public int Year { get; set; }
    public bool Active { get; set; }
    public string[] Tags { get; set; } = [];
    public string Text { get; set; } = string.Empty;
}

[JsonSerializable(typeof(WorkerDoc))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class WorkerContext : JsonSerializerContext
{
}
