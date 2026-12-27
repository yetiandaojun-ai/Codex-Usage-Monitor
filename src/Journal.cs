using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;

namespace UsageDesk;

class Journal : IDisposable
{
    public const long HistorySeconds = 30L * 86400;
    readonly Dictionary<string, Segment> sources = new(StringComparer.OrdinalIgnoreCase);
    readonly string root, cache;
    // Publish an immutable view after each scan. A UI read never waits for disk I/O.
    sealed record View(List<Period> Periods, (long Time, int Total)[] Unknown, Limit? Latest,
        Limit[] Readings, long Revision, int Faults);
    sealed record Period(Limit Limit, List<Entry> Rows);
    volatile View snapshot = new(new(), Array.Empty<(long, int)>(), null, Array.Empty<Limit>(), 0, 0);
    public int CountUnknown(long fromInclusive, long toExclusive) => snapshot.Unknown.Count(r => r.Time >= fromInclusive && r.Time < toExclusive);
    public long UnknownTokens(long fromInclusive, long toExclusive) => snapshot.Unknown.Where(r => r.Time >= fromInclusive && r.Time < toExclusive).Sum(r => (long)r.Total);
    public int Faults => snapshot.Faults;
    public long Revision => snapshot.Revision;
    long scannedAt;
    public long ScannedAt => Interlocked.Read(ref scannedAt);
    public int Uncertain
    {
        get; private set;
    }
    public Limit? LocalLimit => snapshot.Latest;
    readonly bool inMemory;
    public Journal(SampleWorkspace sample)
    {
        root = cache = string.Empty;
        inMemory = true;
        scannedAt = sample.Active.Stamp;
        snapshot = new(sample.Periods.Select(x => new Period(x.Window, x.Rows.OrderBy(r => r.Time).ToList()))
            .OrderByDescending(p => p.Limit.Stamp).ToList(), Array.Empty<(long, int)>(), sample.Active,
            sample.Periods.Select(p => p.Window).OrderBy(q => q.Stamp).ToArray(), 1, 0);
    }
    public Journal(string? rootPath = null, string? cachePath = null)
    {
        root = rootPath ?? Paths.Home;
        cache = cachePath ?? Paths.Cache;
        Directory.CreateDirectory(cache);
    }
    static string Fingerprint(FileStream fs, long offset)
    {
        // A cheap hint for automatic updates only. Manual scans always replay the file.
        const int block = 4096;
        Span<byte> bytes = stackalloc byte[(int)Math.Min(3 * block, offset)];
        if (offset <= bytes.Length)
        {
            fs.Position = 0;
            fs.ReadExactly(bytes);
        }
        else
        {
            fs.Position = 0;
            fs.ReadExactly(bytes[..block]);
            fs.Position = (offset - block) / 2;
            fs.ReadExactly(bytes.Slice(block, block));
            fs.Position = offset - block;
            fs.ReadExactly(bytes[(2 * block)..]);
        }
        return Convert.ToHexString(SHA256.HashData(bytes))[..24];
    }
    static bool ValidLimit(Limit? q) => q == null || (q.Plan != null && q.Reset is >= 1000000000 and <= 20000000000 &&
        q.Minutes is > 0 and <= 527040 && q.Used is >= 0 and <= 100 && q.Stamp is >= 0 and <= 20000000000);
    Segment Restore(string key)
    {
        string path = Path.Combine(cache, key + ".json");
        if (File.Exists(path))
            try
            {
                using var file = File.OpenRead(path);
                var cached = JsonSerializer.Deserialize<Segment>(file);
                // Older cache versions recorded neither the coverage start nor independent readings.
                if (cached is
                    {
                        Offset: >= 0, Rows: not null, Observed: >= 0, Model: not null, Tier: not null, Effort: not null,
                        HistoryStart: > 0, Readings: not null, Invalid: >= 0
                    } &&
                    cached.Readings.All(q => q != null && ValidLimit(q)) &&
                    cached.Offset <= cached.Observed && cached.Pending >= 0 && cached.Pending <= cached.Rows.Count && ValidLimit(cached.Last) &&
                    cached.Rows.All(r => r != null && r.SessionKey != null && r.Effort != null && r.Tier != null && r.Model != null &&
                        r.Time is >= 0 and <= 20000000000 && r.Input >= 0 && r.Output >= 0 && r.Input <= int.MaxValue - r.Output &&
                        r.Cache >= 0 && r.Cache <= r.Input && r.Write >= 0 && r.Write <= r.Input - r.Cache &&
                        r.Reason >= 0 && r.Reason <= r.Output && !string.IsNullOrEmpty(r.Id) && ValidLimit(r.Meter)))
                    return cached;
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }
    void Save(string key, Segment seg, long now)
    {
        string file = Path.Combine(cache, key + ".json");
        try
        {
            using (var outp = File.Create(file + ".tmp"))
                JsonSerializer.Serialize(outp, seg);
            File.Move(file + ".tmp", file, true);
            seg.SavedAt = now;
            seg.Dirty = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    sealed class Buffers
    {
        public readonly byte[] Chunk = new byte[256 * 1024], Line = new byte[512 * 1024];
        public void ReadMeta(Stream input, Segment seg)
        {
            int pos = 0;
            while (pos < Line.Length)
            {
                int count = input.Read(Line, pos, Math.Min(32768, Line.Length - pos));
                if (count == 0)
                    return;
                int newline = Array.IndexOf(Line, (byte)'\n', pos, count);
                if (newline >= 0)
                {
                    seg.Metadata(Line.AsSpan(0, newline));
                    return;
                }
                pos += count;
            }
        }
    }
    readonly Buffers buffers = new();
    readonly record struct Job(FileInfo Info, string Key, bool Packed);
    Segment? Read(Job job, Buffers buf, long now, bool checkContent, CancellationToken ct)
    {
        var (info, key, packed) = job;
        bool cold = !sources.TryGetValue(key, out var current);
        long oldest = now - HistorySeconds;
        // A changed prefix can be missed by the incremental sampler and have its new
        // size committed on a later append. Never trust that cursor for a deep scan.
        var seg = checkContent ? new Segment() : current ?? Restore(key);
        long birth = info.CreationTimeUtc.Ticks;
        if ((seg.Created != 0 && seg.Created != birth) || seg.HistoryStart > oldest)
        {
            seg = new();
            cold = true;
        }
        long write = info.LastWriteTimeUtc.Ticks;
        void Flush()
        {
            if (seg.Dirty && (checkContent || cold || now < seg.SavedAt || now - seg.SavedAt >= 30))
                Save(key, seg, now);
        }
        if (!checkContent && !cold && packed && seg.PackedSize == info.Length && seg.PackedWrite == write)
        {
            Flush();
            return null;
        }
        using var file = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        long size = file.Length;
        // Index each physical file independently. An archived copy of a
        // response without an ID must still have the same logical source.
        string src = Json.Hash(root + ":" + (packed ? info.Name[..^4] : info.Name));
        if (packed)
        {
            bool valid = seg.PackedSize == size && seg.PackedWrite == write && seg.Tail == Fingerprint(file, size);
            if (valid && !cold)
            {
                Flush();
                return null;
            }
            file.Position = 0;
            using var dec = new ZstdSharp.DecompressionStream(file);
            if (valid)
            {
                if (seg.Rows.Count != 0)
                    buf.ReadMeta(dec, seg);
                return seg;
            }
            seg = new Segment();
            seg.Append(dec, src, oldest, buf.Chunk, buf.Line, ct, sealedInput: true);
            seg.PackedSize = size;
            seg.Tail = Fingerprint(file, size);
        }
        else
        {
            if (!checkContent && !cold && seg.Length == size && seg.PackedWrite == write)
            {
                Flush();
                return null;
            }
            if (seg.Length > size || (seg.Length > 0 && (Fingerprint(file, seg.Length) != seg.Tail ||
                    (seg.Length == size && seg.PackedWrite != write))))
                seg = new();
            if (cold && seg.Offset > 0)
            {
                file.Position = 0;
                buf.ReadMeta(file, seg);
            }
            if (seg.Length == size && seg.Created != 0)
            {
                Flush();
                return cold || !ReferenceEquals(current, seg) ? seg : null;
            }
            // Read into a private copy so cancelled or failed reads cannot expose partially
            // mutated rows, offsets or pending meter state to the following update.
            bool incremental = ReferenceEquals(current, seg);
            if (incremental)
                seg = seg.Fork();
            file.Position = seg.Observed - seg.Offset > buf.Line.Length ? seg.Observed : seg.Offset;
            seg.Append(file, src, oldest, buf.Chunk, buf.Line, ct);
            seg.Tail = Fingerprint(file, seg.Length);
            seg.CursorOnly = incremental && seg.Rows.Count == current!.Rows.Count && seg.Pending == current.Pending &&
                seg.Invalid == current.Invalid && seg.Last == current.Last && seg.Readings.Count == current.Readings.Count;
        }
        if (checkContent && current != null)
            seg.CursorOnly = seg.Invalid == current.Invalid && seg.Pending == current.Pending && seg.Last == current.Last &&
                seg.Rows.SequenceEqual(current.Rows) && seg.Readings.SequenceEqual(current.Readings);
        seg.HistoryStart = oldest;
        seg.PackedWrite = write;
        seg.Created = birth;
        seg.Dirty = true;
        Flush();
        return seg;
    }
    readonly List<FileSystemWatcher> watches = new();
    readonly object watchGate = new();
    int notified = 1;
    bool stopped, watching;
    long rescan;
    readonly List<(string Path, Segment File)> recent = new();
    void Notify(object sender, FileSystemEventArgs args) => Interlocked.Exchange(ref notified, 1);
    void StartWatch()
    {
        lock (watchGate)
        {
            if (stopped || watching)
                return;
            foreach (string name in new[] { "sessions", "archived_sessions" })
            {
                string dir = Path.Combine(root, name);
                if (!Directory.Exists(dir))
                    continue;
                try
                {
                    var watcher = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName
                    };
                    watches.Add(watcher);
                    watcher.Created += Notify;
                    watcher.Changed += Notify;
                    watcher.Renamed += Notify;
                    watcher.Deleted += Notify;
                    watcher.Error += (_, _) => Interlocked.Exchange(ref notified, 1);
                    watcher.EnableRaisingEvents = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException) { }
            }
            watching = true;
        }
    }
    public void Dispose()
    {
        lock (watchGate)
        {
            stopped = true;
            foreach (var w in watches)
                w.Dispose();
            watches.Clear();
        }
    }
    bool IsActiveChanged()
    {
        foreach (var (path, file) in recent)
        {
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (RandomAccess.GetLength(handle) != file.Length)
                    return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }
    // Watchers are hints only: Windows may delay size notifications for open files.
    // Check active handles directly and rescan periodically on idle, missed events or overflow.
    public bool ScanUpdates(long now, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (inMemory)
            return false;
        StartWatch();
        if (Interlocked.Exchange(ref notified, 0) == 0 && now < recheckView && now >= viewTime && now < rescan && now >= rescan - 20 && !IsActiveChanged())
            return false;
        bool result = ScanCore(now, false, ct);
        rescan = now + 20;
        return result;
    }
    long expireAt, viewTime, recheckView = long.MaxValue;
    public bool Scan(long now, CancellationToken ct = default) => ScanCore(now, true, ct);
    bool ScanCore(long now, bool checkContent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (inMemory)
            return false;
        var jobs = new List<Job>();
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // LastWriteTime on a long-running .jsonl can predate its final usage by days.
        // Open all uncompressed logs, including long-running rollouts and restored chats.
        var archiveCut = DateTimeOffset.FromUnixTimeSeconds(now - HistorySeconds - 7 * 86400).UtcDateTime;
        foreach (var dir in new[] { "sessions", "archived_sessions" })
        {
            string path = Path.Combine(root, dir);
            if (!Directory.Exists(path))
                continue;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*.jsonl*", options))
            {
                bool z = f.Name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);
                if (!z && !f.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                    continue;
                var key = Json.Hash(root + ":" + Path.GetRelativePath(root, f.FullName));
                // Imported archives may keep old filesystem timestamps. F5 checks
                // them too, and a later incremental scan must retain that evidence.
                if (z && !checkContent && f.LastWriteTimeUtc < archiveCut && f.CreationTimeUtc < archiveCut &&
                    !sources.ContainsKey(key) && !File.Exists(Path.Combine(cache, key + ".json")))
                    continue;
                if (active.Add(key))
                    jobs.Add(new(f, key, z));
            }
        }
        if (jobs.Count == 0 && sources.Count > 0 && !Directory.Exists(Path.Combine(root, "sessions")) && !Directory.Exists(Path.Combine(root, "archived_sessions")))
            throw new DirectoryNotFoundException(T("本机日志目录暂不可用", "The local session folder is unavailable"));
        int bad = 0;
        // A clock-skewed record may become visible even if no file changes.
        bool changed = now >= recheckView || now < viewTime;
        var read = new Segment?[jobs.Count];
        void Load(int ix, Buffers buf)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                read[ix] = Read(jobs[ix], buf, now, checkContent, ct);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException)) { Interlocked.Increment(ref bad); }
        }
        if ((checkContent || sources.Count == 0) && jobs.Count > 10)
        {
            jobs.Sort((x, y) => y.Info.Length.CompareTo(x.Info.Length));
            var opts = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 3, 2, 4) };
            Parallel.For(0, jobs.Count, opts, () => new Buffers(), (i, state, buf) => { Load(i, buf); return buf; }, _ => { });
        }
        else
            for (int i = 0; i < jobs.Count; i++)
                Load(i, buffers);
        ct.ThrowIfCancellationRequested();
        if (bad > 0)
            Interlocked.Exchange(ref notified, 1);
        for (int i = 0; i < read.Length; i++)
            if (read[i] is { } seg)
            {
                var key = jobs[i].Key;
                // An unfinished or non-usage line advances the file cursor but does not
                // invalidate the dashboard or require rebuilding every account group.
                if (!seg.CursorOnly)
                    changed = true;
                sources[key] = seg;
            }
        foreach (var key in sources.Keys.Where(k => !active.Contains(k)).ToList())
        {
            sources.Remove(key);
            changed = true;
        }
        recent.Clear();
        foreach (var job in jobs)
            if (!job.Packed && sources.TryGetValue(job.Key, out var seg) &&
            (seg.Last?.Stamp >= now - 1800 || seg.Rows.LastOrDefault()?.Time >= now - 1800 || seg.Length > seg.Offset))
                recent.Add((job.Info.FullName, seg));
        int issues = (int)Math.Min(int.MaxValue, bad + sources.Values.Sum(s => (long)s.Invalid));
        if (issues != Faults)
            changed = true;
        if (now >= expireAt || now < viewTime)
        {
            // Compact stale rows once per day, not on every timer tick.
            foreach (var seg in sources.Values)
            {
                int expiredMature = 0;
                for (int i = 0; i < seg.Pending; i++)
                    if (seg.Rows[i].Time < now - HistorySeconds)
                        expiredMature++;
                int removed = seg.Rows.RemoveAll(x => x.Time < now - HistorySeconds);
                int readings = seg.Readings.RemoveAll(q => q.Stamp < now - HistorySeconds);
                if (removed > 0 || readings > 0)
                {
                    seg.Pending -= expiredMature;
                    seg.HistoryStart = now - HistorySeconds;
                    changed = true;
                    seg.Dirty = true;
                }
            }
            expireAt = now + 86400;
        }
        if (changed)
            snapshot = BuildView(now, issues);
        Interlocked.Exchange(ref scannedAt, now);
        return changed;
    }

    // A stable server window may drift by a few seconds between responses.
    // Keep observed plan + duration + reset as the identity, never the chat's creator.
    sealed class Group
    {
        public readonly List<Entry> Rows = new();
        public Group? Owner;
        public Limit Anchor;
        public Limit MostRecent;
        public Group(Limit q)
        {
            Anchor = MostRecent = q;
            Owner = this;
        }
        public void Merge(Group source)
        {
            source.Owner = this;
            Rows.AddRange(source.Rows);
            Include(source.MostRecent);
        }
        public void Include(Limit q)
        {
            if (q.Stamp > MostRecent.Stamp || (q.Stamp == MostRecent.Stamp && q.Used > MostRecent.Used))
                MostRecent = q;
        }
        // Ignore outlier reset ticks instead of turning them into extra weeks.
        // Never add their usage to a larger group: it may be another account.
        public bool LooksLikeDrift(Group main)
        {
            if (Anchor.Plan != main.Anchor.Plan || Anchor.Minutes != main.Anchor.Minutes ||
                Math.Abs(Anchor.Reset - main.Anchor.Reset) > 600 || Rows.Count == 0 ||
                main.Rows.Count < Math.Max(30, Rows.Count * 6))
                return false;
            var bounds = new Dictionary<string, (long Min, long Max)>();
            foreach (var r in main.Rows)
            {
                if (bounds.TryGetValue(r.SessionKey, out var pair))
                    bounds[r.SessionKey] = (Math.Min(pair.Min, r.Time), Math.Max(pair.Max, r.Time));
                else
                    bounds[r.SessionKey] = (r.Time, r.Time);
            }
            int bracketed = 0;
            foreach (var r in Rows)
            {
                if (!bounds.TryGetValue(r.SessionKey, out var pair))
                    return false;
                // A few early schema versions omitted plan names and clock offsets
                // drifted by tens of seconds at the very end of a thread.
                long margin = Anchor.Plan.Length == 0 ? 180 : 0;
                if (r.Time >= pair.Min - margin && r.Time <= pair.Max + margin)
                    bracketed++;
            }
            return bracketed * 4 >= Rows.Count * 3;
        }
    }
    View BuildView(long now, int issues)
    {
        long oldest = now - HistorySeconds;
        long recheck = long.MaxValue;
        bool InView(long time)
        {
            if (time < oldest)
                return false;
            recheck = Math.Min(recheck, time > now ? time : time + HistorySeconds + 1);
            return time <= now;
        }
        var bins = new Dictionary<(string, int, long), Group>();
        var readings = new HashSet<Limit>();
        var ignored = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var claims = new Dictionary<string, (Group Bin, Entry Row)>(StringComparer.Ordinal);
        // Only responses with more than one distinct window need an ownership check.
        var multiple = new Dictionary<string, HashSet<Group>>(StringComparer.Ordinal);
        void Ignore(Entry row)
        {
            if (!ignored.TryGetValue(row.Id, out var other) || row.Time < other.Time)
                ignored[row.Id] = row;
        }
        Group Find(Limit m)
        {
            var key = (m.Plan, m.Minutes, m.Reset);
            if (!bins.TryGetValue(key, out var g))
                bins[key] = g = new(m);
            g.Include(m);
            return g;
        }
        static bool Valid(Limit m, long t) => t >= m.Start - 30 && t < m.Reset + 10;
        foreach (var key in sources.Keys.Order(StringComparer.Ordinal))
        {
            var seg = sources[key];
            foreach (var reading in seg.Readings)
                if (InView(reading.Stamp) && Valid(reading, reading.Stamp))
                    readings.Add(reading);
            foreach (var row in seg.Rows)
            {
                if (!InView(row.Time))
                    continue;
                if (row.Meter is not { } m || !Valid(m, row.Time) || !InView(m.Stamp))
                {
                    Ignore(row);
                    continue;
                }
                var bin = Find(m);
                if (claims.TryAdd(row.Id, (bin, row)))
                    continue;
                var earlier = claims[row.Id];
                if (earlier.Bin != bin)
                {
                    if (!multiple.TryGetValue(row.Id, out var candidates))
                        multiple[row.Id] = candidates = new() { earlier.Bin };
                    candidates.Add(bin);
                }
                // Prefer a named source when an older copy omitted the plan.
                if ((earlier.Bin.Anchor.Plan.Length == 0 && m.Plan.Length != 0) ||
                    (earlier.Bin.Anchor.Plan == m.Plan && row.Time < earlier.Row.Time))
                    claims[row.Id] = (bin, row);
            }
        }
        // Only unambiguous IDs vote for an anchor. Copies cannot turn a small
        // intermediate window into a bridge between two established periods.
        foreach (var (bin, row) in claims.Values)
            if (!multiple.ContainsKey(row.Id))
                bin.Rows.Add(row);
        foreach (var reading in readings)
            Find(reading);
        var groups = new List<Group>();
        var unknown = new List<Group>();
        foreach (var g in bins.Values.OrderByDescending(g => g.Rows.Count).ThenBy(g => g.Anchor.Reset)
            .ThenBy(g => g.Anchor.Minutes).ThenBy(g => g.Anchor.Plan, StringComparer.Ordinal))
        {
            if (g.Anchor.Plan.Length == 0)
            {
                unknown.Add(g);
                continue;
            }
            var target = groups.Where(h => h.Anchor.Same(g.Anchor)).MinBy(h => Math.Abs(h.Anchor.Reset - g.Anchor.Reset));
            if (target == null)
            {
                groups.Add(g);
                continue;
            }
            target.Merge(g);
        }
        var unlabeled = new List<Group>();
        foreach (var g in unknown)
        {
            var matches = groups.Where(h => h.Anchor.Same(g.Anchor)).ToArray();
            if (matches.Length == 0)
            {
                // Preserve old releases that never reported any plan. Only expose an
                // anonymous period when no named period near it could own these rows.
                if (groups.Any(h => h.Anchor.Minutes == g.Anchor.Minutes && Math.Abs(h.Anchor.Reset - g.Anchor.Reset) <= 600))
                {
                    g.Owner = null;
                    g.Rows.ForEach(Ignore);
                    continue;
                }
                var other = unlabeled.FirstOrDefault(h => h.Anchor.Same(g.Anchor));
                if (other == null)
                    unlabeled.Add(g);
                else
                    other.Merge(g);
                continue;
            }
            if (matches.Length != 1)
            {
                g.Owner = null;
                g.Rows.ForEach(Ignore);
                continue;
            }
            matches[0].Merge(g);
        }
        groups.AddRange(unlabeled);
        var result = new List<Period>();
        Limit? latest = null;
        foreach (var (id, candidates) in multiple)
        {
            var (bin, row) = claims[id];
            // Two incompatible sources can both be close to a third anchor.
            // Such a bridge is not evidence that the response has one owner.
            if (bin.Owner is { } owner && candidates.All(c => c.Owner == null || c.Owner == owner) &&
                candidates.Max(c => c.Anchor.Reset) - candidates.Min(c => c.Anchor.Reset) <= 30)
                owner.Rows.Add(row);
            else
                Ignore(row);
        }
        var drift = groups.Where(g => groups.Any(g.LooksLikeDrift)).ToHashSet();
        foreach (var g in groups)
        {
            if (drift.Contains(g))
            {
                g.Rows.ForEach(Ignore);
                continue;
            }
            var q = g.MostRecent with
            {
                Reset = g.Anchor.Reset,
                Plan = g.Anchor.Plan
            };
            if (latest == null || latest.Stamp < q.Stamp || (latest.Stamp == q.Stamp && latest.Used < q.Used))
                latest = q;
            if (g.Rows.Count == 0)
                continue;
            foreach (var row in g.Rows)
                ignored.Remove(row.Id);
            g.Rows.Sort((x, y) => x.Time != y.Time ? x.Time.CompareTo(y.Time) : string.CompareOrdinal(x.Id, y.Id));
            result.Add(new Period(q, g.Rows));
        }
        result.Sort((a, b) => b.Limit.Stamp != a.Limit.Stamp ? b.Limit.Stamp.CompareTo(a.Limit.Stamp)
            : a.Limit.Reset.CompareTo(b.Limit.Reset));
        // Unknown entries are counted once, even when the same response is found
        // in both a live file and its archived copy. Prefer an attributed copy.
        var unknownRows = ignored.Values.Select(x => (x.Time, x.Total)).ToArray();
        viewTime = now;
        recheckView = recheck;
        return new(result, unknownRows, latest, readings.OrderBy(q => q.Stamp).ThenBy(q => q.Used)
            .ThenBy(q => q.Reset).ThenBy(q => q.Minutes).ThenBy(q => q.Plan, StringComparer.Ordinal).ToArray(),
            snapshot.Revision + 1, issues);
    }
    public List<Limit> Windows(long now) => Windows(now, null);
    public List<Limit> Windows(long now, Limit? current)
    {
        var result = snapshot.Periods.Where(p => p.Limit.Stamp >= now - HistorySeconds)
            .Select(p => p.Limit).ToList();
        if (current != null && !result.Any(m => Matches(current, m)))
        {
            // Account ownership is decided against observed anchors. Replacing
            // one with the live reset can conceal a nearby account conflict.
            result.Add(current);
            result.Sort((a, b) => b.Stamp.CompareTo(a.Stamp));
        }
        return result;
    }
    static bool Matches(Limit q, Limit period) =>
        q.Plan.Equals(period.Plan, StringComparison.OrdinalIgnoreCase) && q.Same(period);

    static Period? Resolve(View view, Limit q) =>
        view.Periods.Where(p => Matches(q, p.Limit)).MinBy(p => Math.Abs(p.Limit.Reset - q.Reset));
    public Limit? Canonical(Limit q) => Resolve(snapshot, q)?.Limit;
    public List<Limit> Readings(long now) => Readings(snapshot, now);
    static List<Limit> Readings(View view, long now) =>
        view.Readings.Where(q => q.Stamp >= now - HistorySeconds && q.Stamp <= now).ToList();
    public (long Revision, int Faults, List<Entry> Rows, List<Limit> Readings) Capture(long now)
    {
        var view = snapshot;
        var rows = view.Periods.SelectMany(p => p.Rows).Where(r => r.Time >= now - HistorySeconds && r.Time <= now).ToList();
        return (view.Revision, view.Faults, rows, Readings(view, now));
    }
    public List<Entry> Collect(Limit q, long now, bool updateUncertain = true)
    {
        var view = snapshot;
        var period = Resolve(view, q);
        if (updateUncertain)
        {
            var anchor = period?.Limit ?? q;
            long from = Math.Max(anchor.Start - 30, now - HistorySeconds), until = Math.Min(anchor.Reset + 10, now + 1);
            Uncertain = view.Unknown.Count(t => t.Time >= from && t.Time < until);
        }
        // Membership was validated against each response's original meter.
        // A merged or live anchor must never clip those rows a second time.
        return Slice(period, now - HistorySeconds, now + 1);
    }
    public List<Entry> CollectRange(Limit q, long now, long from, long until) =>
        Slice(Resolve(snapshot, q), Math.Max(from, now - HistorySeconds), Math.Min(until, now + 1));
    static List<Entry> Slice(Period? period, long from, long until)
    {
        if (period == null || from >= until)
            return new();
        var rows = period.Rows;
        int LowerBound(long t)
        {
            int lo = 0, hi = rows.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (rows[mid].Time < t)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }
        int start = LowerBound(from);
        return rows.GetRange(start, LowerBound(until) - start);
    }
}
