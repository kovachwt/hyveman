using System.Diagnostics;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Hyveman.Application;
using Hyveman.Domain;
using Hyveman.Infrastructure.Sqlite;
using Xunit;

namespace Hyveman.Tests.Infrastructure;

/// <summary>Backup disk-safety (API.md §9.5): a full data volume stops ingest
/// and alerting, so the backup job must never fill it, never keep truncated
/// snapshots in place of good ones, and must still run (and prune) when other
/// maintenance steps fail.</summary>
public class BackupSafetyTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2024-08-07T10:00:00Z"); // a Wednesday
    private readonly string _dir;
    private readonly string _backupDir;
    private readonly SqliteDb _db;

    public BackupSafetyTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hyveman-bkp-" + Guid.NewGuid().ToString("n")[..10]);
        _backupDir = Path.Combine(_dir, "backup");
        Directory.CreateDirectory(_dir);
        _db = new SqliteDb(Path.Combine(_dir, "test.db"));
        _db.Migrate();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Probe whose free space shrinks as the backup directory fills:
    /// free = capacity − bytes currently in the backup directory.</summary>
    private sealed class BudgetProbe(Func<long> capacity, string backupDir) : IDiskSpaceProbe
    {
        public DiskSpaceInfo? Probe(string path)
        {
            var used = Directory.Exists(backupDir)
                ? Directory.GetFiles(backupDir).Sum(f => new FileInfo(f).Length)
                : 0;
            return new DiskSpaceInfo(capacity() + 1, Math.Max(0, capacity() - used));
        }
    }

    private sealed class FixedProbe(long free) : IDiskSpaceProbe
    {
        public DiskSpaceInfo? Probe(string path) => new(free * 10, free);
    }

    private BackupStore Store(IDiskSpaceProbe? probe = null)
        => new(_db, _backupDir, probe ?? new FixedProbe(long.MaxValue / 16));

    private string PathFor(DateTimeOffset t) => Path.Combine(_backupDir, $"hyveman-{t:yyyyMMdd-HHmmss}.db");

    /// <summary>What a failed VACUUM INTO leaves behind: a header with page
    /// count 0 (or a short file) plus a rollback journal.</summary>
    private string WriteTruncated(DateTimeOffset t)
    {
        Directory.CreateDirectory(_backupDir);
        var path = PathFor(t);
        var bytes = new byte[8192];
        "SQLite format 3\0"u8.CopyTo(bytes);
        bytes[16] = 0x10; // page size 4096, page count (offset 28) left at 0
        File.WriteAllBytes(path, bytes);
        File.WriteAllBytes(path + "-journal", new byte[1024]);
        return path;
    }

    private async Task SeedRowAsync()
    {
        using var conn = _db.Open();
        await conn.ExecuteAsync("INSERT INTO sources(id, kind, name, created_at) VALUES ('src_1','windows-agent','HOST01','2024-01-01T00:00:00.0000000Z')");
    }

    [Fact]
    public async Task CreateSnapshot_FailedVacuum_LeavesNoPartialFile()
    {
        await SeedRowAsync();
        var store = Store();
        // A directory where the target's rollback journal must go makes
        // VACUUM INTO fail after it has already created the target file —
        // the same leftover a SQLITE_FULL failure produces.
        Directory.CreateDirectory(PathFor(Now) + "-journal");

        var result = await store.CreateSnapshotAsync(Now, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("SQLite Error", result.Error); // failed inside VACUUM INTO, not refused up front
        Assert.False(File.Exists(PathFor(Now)));
    }

    [Fact]
    public async Task CreateSnapshot_DoesNotBlockConcurrentWrites()
    {
        // Regression: the app's pooled connections share one SQLite cache,
        // whose table-level locks made the snapshot's long read block every
        // ingest write until it finished (≈10 min on a 13 GB database; agents
        // timed out and were reported silent).
        using (var conn = _db.Open())
        {
            await conn.ExecuteAsync("CREATE TABLE bulk(b BLOB)");
            using var tx = conn.BeginTransaction();
            for (var i = 0; i < 400; i++) // ~100 MB, so the snapshot takes a moment
                await conn.ExecuteAsync("INSERT INTO bulk(b) VALUES (randomblob(262144))", transaction: tx);
            tx.Commit();
        }
        await SeedRowAsync(); // sources is copied before bulk, so it is read-locked by the time we write

        var snapshot = Task.Run(() => Store().CreateSnapshotAsync(Now, CancellationToken.None));
        var sw = Stopwatch.StartNew();
        while (!snapshot.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(30)
               && !(File.Exists(PathFor(Now)) && new FileInfo(PathFor(Now)).Length > 1 << 20))
            await Task.Delay(1);
        Assert.False(snapshot.IsCompleted, "snapshot finished before the write could be attempted; grow the test DB");

        var writeStart = sw.Elapsed;
        using (var conn = _db.Open())
            await conn.ExecuteAsync("UPDATE sources SET name = 'HOST01-renamed' WHERE id = 'src_1'");
        var writeEnd = sw.Elapsed;
        Assert.True((await snapshot).Ok);
        var snapshotEnd = sw.Elapsed;

        // Blocked, the write returns only when the snapshot's read ends
        // (writeEnd ≈ snapshotEnd); unblocked, it returns at once while most
        // of the snapshot is still to run. Proportional, so load-tolerant.
        Assert.True(snapshotEnd - writeEnd > (snapshotEnd - writeStart) / 2,
            $"write took {(writeEnd - writeStart).TotalMilliseconds:0} ms and finished " +
            $"{(snapshotEnd - writeEnd).TotalMilliseconds:0} ms before the snapshot: it waited for the snapshot");
    }

    [Fact]
    public async Task CreateSnapshot_InsufficientSpace_RefusesWithoutWriting()
    {
        var store = Store(new FixedProbe(free: 4096));

        var result = await store.CreateSnapshotAsync(Now, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("insufficient disk space", result.Error);
        Assert.Empty(Directory.GetFiles(_backupDir));
    }

    [Fact]
    public async Task CreateSnapshot_ExistingTarget_IsLeftUntouched()
    {
        Directory.CreateDirectory(_backupDir);
        File.WriteAllText(PathFor(Now), "not ours");

        var result = await Store().CreateSnapshotAsync(Now, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("not ours", File.ReadAllText(PathFor(Now)));
    }

    [Fact]
    public async Task Prune_TruncatedSnapshot_NeverDisplacesAGoodOne()
    {
        // Regression: the ladder kept the newest *file* per slot, so a
        // truncated snapshot from a failed run evicted the good one before it.
        // Jul 29 (good) and Jul 30 (truncated) share ISO week 31, which is in
        // the weekly window (7–35 days back).
        var store = Store();
        var good = (await store.CreateSnapshotAsync(Now.AddDays(-9), CancellationToken.None)).Path;
        var truncated = WriteTruncated(Now.AddDays(-8));
        var orphanJournal = PathFor(Now.AddDays(-20)) + "-journal";
        File.WriteAllBytes(orphanJournal, new byte[1024]);

        await store.PruneAsync(Now, CancellationToken.None);

        Assert.True(File.Exists(good));
        Assert.False(File.Exists(truncated));
        Assert.False(File.Exists(truncated + "-journal"));
        Assert.False(File.Exists(orphanJournal));
    }

    [Fact]
    public async Task Prune_KeepsAtMostTwelveMonthlySnapshots()
    {
        var store = Store();
        for (var m = 2; m <= 15; m++)
            await store.CreateSnapshotAsync(Now.AddMonths(-m), CancellationToken.None);

        await store.PruneAsync(Now, CancellationToken.None);

        var remaining = await store.ListAsync(CancellationToken.None);
        Assert.Equal(12, remaining.Count);
        Assert.DoesNotContain(remaining, b => b.Time < Now.AddMonths(-13));
    }

    [Fact]
    public async Task Prune_LowSpace_DropsOldestUntilNextSnapshotFits_KeepsNewest()
    {
        long capacity = long.MaxValue / 16;
        var store = Store(new BudgetProbe(() => capacity, _backupDir));
        var d1 = (await store.CreateSnapshotAsync(Now.AddDays(-1), CancellationToken.None)).Path;
        var d2 = (await store.CreateSnapshotAsync(Now.AddDays(-2), CancellationToken.None)).Path;
        var d3 = (await store.CreateSnapshotAsync(Now.AddDays(-3), CancellationToken.None)).Path;
        // Fold the WAL into the DB so the live size (and thus the need) is
        // stable for the rest of the test.
        using (var conn = _db.Open())
            await conn.ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE)");
        var size = new FileInfo(d1).Length;
        // Trim target = the next snapshot's need plus one more margin
        // (max(1 GiB, 10 %) — 1 GiB for a test-sized DB).
        var target = store.RequiredSnapshotBytes() + (1L << 30);

        // Enough room only once one of the three is gone.
        capacity = target + 2 * size + size / 2;
        await store.PruneAsync(Now, CancellationToken.None);
        Assert.False(File.Exists(d3)); // oldest went first
        Assert.True(File.Exists(d2));
        Assert.True(File.Exists(d1));

        // Never enough room: everything but the newest complete snapshot goes.
        capacity = 0;
        await store.PruneAsync(Now, CancellationToken.None);
        Assert.False(File.Exists(d2));
        Assert.True(File.Exists(d1));
    }

    [Fact]
    public async Task MaintenanceTick_FailingRetention_StillRunsBackup()
    {
        // Regression: retention threw on a full volume and the whole tick
        // aborted, so backup+prune (the step that frees space) never ran.
        using (var conn = _db.Open())
            await conn.ExecuteAsync("DROP TABLE metrics"); // metric purge now throws
        var activity = new BackupActivity();
        var job = new MaintenanceJob(new EventStore(_db), new HealthStore(_db), Store(), new SessionStore(_db),
            new CeremonyStore(_db), new MaintenanceWindowStore(_db), new SettingsStore(_db),
            new SystemClock(), activity, NullLogger<MaintenanceJob>.Instance);

        var backupRan = await job.RunTickAsync(Now, backupDue: true, CancellationToken.None);

        Assert.True(backupRan);
        Assert.True(File.Exists(PathFor(Now)));
        Assert.False(activity.InProgress); // released after the run
    }

    [Fact]
    public void SystemDiskSpaceProbe_ReadsANestedDirectory()
    {
        var space = new SystemDiskSpaceProbe().Probe(_dir);

        Assert.NotNull(space);
        Assert.True(space!.TotalBytes > 0);
        Assert.InRange(space.FreeBytes, 0, space.TotalBytes);
    }

    [Fact]
    public async Task MigrationV9_SeedsServerDiskRule_RoutedLikeAgentSilent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hyveman-mig9-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "test.db");
        try
        {
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                foreach (var (_, sql) in Migrations.All.Where(m => m.Version <= 8))
                    await conn.ExecuteAsync(sql);
                await conn.ExecuteAsync("CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL)");
                for (var v = 1; v <= 8; v++)
                    await conn.ExecuteAsync("INSERT INTO schema_migrations(version, applied_at) VALUES (@v, @t)",
                        new { v, t = "2024-01-01T00:00:00.0000000Z" });
                await conn.ExecuteAsync("""
                    INSERT INTO notification_channels(id, name, kind, enabled, created, updated_at)
                    VALUES ('ch_tg', 'tg', 'telegram', 1, '2024-01-01T00:00:00Z', '2024-01-01T00:00:00Z');
                    INSERT INTO rule_channels(rule_id, channel_id) VALUES ('rul_seed_agent_silent', 'ch_tg');
                    """);
            }

            var db = new SqliteDb(dbPath);
            db.Migrate();
            var rules = new RuleStore(db);
            var rule = await rules.GetAsync("rul_seed_server_disk", CancellationToken.None);
            Assert.NotNull(rule);
            Assert.Equal(RuleTypes.ServerDisk, rule!.Type);
            Assert.True(rule.Enabled);
            Assert.Equal(10, RuleMatch.ParseServerDisk(rule.MatchJson)!.MinFreePct);
            Assert.Equal(new[] { "ch_tg" }, await rules.GetChannelIdsAsync("rul_seed_server_disk", CancellationToken.None));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
