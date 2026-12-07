using System.Buffers.Binary;
using System.Globalization;
using Dapper;
using Hyveman.Application;
using Hyveman.Domain;

namespace Hyveman.Infrastructure.Sqlite;

/// <summary>VACUUM INTO hot snapshots + the 7 daily / 4 weekly / 12 monthly
/// retention ladder (API.md §9.5, DESIGN §9). Snapshots contain the existing
/// encrypted credential blobs; they are not re-encrypted in the MVP.
///
/// Disk-safety rules (a full data volume stops ingest and alerting
/// entirely, so the backup job must never be what fills it):
/// - a snapshot is only started when the volume has RequiredSnapshotBytes
///   free, and a snapshot that fails mid-write is deleted;
/// - only complete snapshots (valid SQLite header whose page count matches
///   the file length) occupy ladder slots — truncated files are deleted and
///   can never displace a good snapshot;
/// - after the ladder, the oldest complete snapshots are deleted until the
///   next snapshot fits with one extra margin to spare (headroom for the
///   day's growth, so the disk monitor — which alerts below
///   RequiredSnapshotBytes — stays quiet in normal operation); the newest
///   complete snapshot is always kept.</summary>
public sealed class BackupStore(SqliteDb db, string backupDirectory, IDiskSpaceProbe? disk = null) : IBackupStore
{
    private readonly IDiskSpaceProbe _disk = disk ?? new SystemDiskSpaceProbe();

    /// <summary>Headroom on top of the live DB size: covers a day of
    /// database growth and everything else on the volume.</summary>
    internal const long MinMarginBytes = 1L << 30; // 1 GiB
    internal const double MarginFraction = 0.10;

    public async Task<BackupResult> CreateSnapshotAsync(DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(backupDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BackupResult(false, "", 0, ex.Message);
        }
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(backupDirectory, $"hyveman-{stamp}.db");
        // Never touch a pre-existing file at the target path (VACUUM INTO
        // refuses a non-empty target, and the cleanup below must only ever
        // delete what this attempt created).
        if (File.Exists(path))
            return new BackupResult(false, "", 0, $"snapshot target already exists: {path}");

        var need = RequiredSnapshotBytes();
        if (_disk.Probe(backupDirectory) is { } space && space.FreeBytes < need)
            return new BackupResult(false, "", 0,
                $"insufficient disk space for a snapshot: {FormatBytes(space.FreeBytes)} free, {FormatBytes(need)} needed");

        try
        {
            // VACUUM INTO does not accept bound parameters; the path is fully
            // under our control (data dir + timestamp), so escaping is enough.
            var escaped = path.Replace("'", "''");
            // Private connection: on the shared-cache pool this minutes-long
            // read would block every ingest write until it finished.
            using var conn = db.OpenPrivate();
            await conn.ExecuteAsync(new CommandDefinition($"VACUUM INTO '{escaped}'", cancellationToken: ct));
            if (!IsCompleteSnapshot(path))
            {
                DeleteSnapshotFiles(path);
                return new BackupResult(false, "", 0, "snapshot written but failed the completeness check; deleted");
            }
            return new BackupResult(true, path, new FileInfo(path).Length, null);
        }
        catch (Exception ex)
        {
            // A failed VACUUM INTO (typically SQLITE_FULL) leaves a truncated
            // file plus its rollback journal behind; neither is restorable.
            DeleteSnapshotFiles(path);
            return new BackupResult(false, "", 0, ex.Message);
        }
    }

    public Task<IReadOnlyList<BackupInfo>> ListAsync(CancellationToken ct)
    {
        if (!Directory.Exists(backupDirectory)) return Task.FromResult<IReadOnlyList<BackupInfo>>([]);
        var list = new List<BackupInfo>();
        foreach (var file in Directory.GetFiles(backupDirectory, "hyveman-*.db").Order(StringComparer.Ordinal))
        {
            if (TryParseStamp(file, out var time))
                list.Add(new BackupInfo(file, time, new FileInfo(file).Length, "daily"));
        }
        return Task.FromResult<IReadOnlyList<BackupInfo>>(list);
    }

    public async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!Directory.Exists(backupDirectory)) return;

        // 1. Incomplete snapshots are never restorable: delete them so they
        //    cannot take a ladder slot from a good one. Orphaned journals of
        //    already-deleted snapshots go too.
        var all = (await ListAsync(ct)).OrderByDescending(b => b.Time).ToList();
        var complete = new List<BackupInfo>();
        foreach (var backup in all)
        {
            if (IsCompleteSnapshot(backup.Path)) complete.Add(backup);
            else DeleteSnapshotFiles(backup.Path);
        }
        foreach (var journal in Directory.GetFiles(backupDirectory, "hyveman-*.db-journal"))
        {
            if (!File.Exists(journal[..^"-journal".Length])) TryDelete(journal);
        }

        // 2. The ladder over complete snapshots (newest first).
        var keep = new HashSet<string>();
        if (complete.Count > 0) keep.Add(complete[0].Path); // newest good snapshot: always kept

        // Daily: newest per day, last 7 days.
        foreach (var group in complete.Where(b => b.Time >= now.AddDays(-7)).GroupBy(b => b.Time.Date))
            keep.Add(group.First().Path);

        // Weekly: newest per ISO week, last 4 weeks (older than 7 days).
        static int IsoWeek(DateTimeOffset t) => ISOWeek.GetYear(t.UtcDateTime) * 100 + ISOWeek.GetWeekOfYear(t.UtcDateTime);
        foreach (var group in complete.Where(b => b.Time < now.AddDays(-7) && b.Time >= now.AddDays(-35))
                     .GroupBy(b => IsoWeek(b.Time)))
            keep.Add(group.First().Path);

        // Monthly: newest per month, the 12 most recent months (older than 35 days).
        foreach (var group in complete.Where(b => b.Time < now.AddDays(-35))
                     .GroupBy(b => (b.Time.Year, b.Time.Month))
                     .Take(12))
            keep.Add(group.First().Path);

        var kept = new List<BackupInfo>();
        foreach (var backup in complete)
        {
            if (keep.Contains(backup.Path)) kept.Add(backup);
            else DeleteSnapshotFiles(backup.Path);
        }

        // 3. Space: the next snapshot must fit, with a margin to spare. Drop
        //    the oldest kept snapshots (never the newest) until it does —
        //    fewer old copies beats a backup run that fills the volume and
        //    stops ingest.
        var (live, margin) = LiveAndMargin();
        var target = live + 2 * margin;
        foreach (var oldest in kept.Skip(1).Reverse())
        {
            if (_disk.Probe(backupDirectory) is not { } space || space.FreeBytes >= target) break;
            DeleteSnapshotFiles(oldest.Path);
        }
    }

    public long RequiredSnapshotBytes()
    {
        var (live, margin) = LiveAndMargin();
        return live + margin;
    }

    /// <summary>Live database + WAL size, and the safety margin on top of it:
    /// max(1 GiB, 10 %).</summary>
    private (long Live, long Margin) LiveAndMargin()
    {
        static long SizeOf(string p) => File.Exists(p) ? new FileInfo(p).Length : 0;
        var live = SizeOf(db.DbPath) + SizeOf(db.DbPath + "-wal");
        return (live, Math.Max(MinMarginBytes, (long)(live * MarginFraction)));
    }

    /// <summary>True when the file is a whole SQLite database: magic string,
    /// a valid page size, a trustworthy in-header page count (change counter
    /// == version-valid-for) and a file length of exactly pages × page size.
    /// A failed VACUUM INTO leaves page count 0 and/or a short file.</summary>
    internal static bool IsCompleteSnapshot(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[100];
            if (fs.ReadAtLeast(header, 100, throwOnEndOfStream: false) < 100) return false;
            if (!header[..16].SequenceEqual("SQLite format 3\0"u8)) return false;
            var rawPageSize = BinaryPrimitives.ReadUInt16BigEndian(header[16..18]);
            long pageSize = rawPageSize == 1 ? 65536 : rawPageSize;
            if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0) return false;
            var changeCounter = BinaryPrimitives.ReadUInt32BigEndian(header[24..28]);
            var pageCount = BinaryPrimitives.ReadUInt32BigEndian(header[28..32]);
            var validFor = BinaryPrimitives.ReadUInt32BigEndian(header[92..96]);
            return pageCount > 0 && changeCounter == validFor && fs.Length == pageCount * pageSize;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryParseStamp(string file, out DateTimeOffset time)
    {
        var name = Path.GetFileName(file);
        time = default;
        return name.Length > 11
            && DateTimeOffset.TryParseExact(name[8..^3], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out time);
    }

    private static void DeleteSnapshotFiles(string path)
    {
        TryDelete(path);
        TryDelete(path + "-journal");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // a concurrent reader may hold it; the next prune retries
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal static string FormatBytes(long bytes)
        => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GiB" : $"{bytes / (double)(1L << 20):0} MiB";
}

/// <summary>DriveInfo-backed IDiskSpaceProbe. On Unix DriveInfo accepts any
/// path and statvfs()es it; on Windows it is resolved to the path's root.</summary>
public sealed class SystemDiskSpaceProbe : IDiskSpaceProbe
{
    public DiskSpaceInfo? Probe(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(full)! : full);
            return new DiskSpaceInfo(drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
