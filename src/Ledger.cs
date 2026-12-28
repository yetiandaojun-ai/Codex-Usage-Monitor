using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Threading;

namespace UsageDesk;

static class Json
{
    public static JsonElement At(this JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) ? v : default;
    public static string? Str(this JsonElement obj, string prop) =>
        obj.At(prop).ValueKind == JsonValueKind.String ? obj.At(prop).GetString() : null;
    public static long Num(this JsonElement obj, string prop, long fallback = 0) =>
        obj.At(prop).ValueKind == JsonValueKind.Number && obj.At(prop).TryGetInt64(out var n) ? n : fallback;
    public static DateTime Local(this long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
}

record Limit(long Reset, int Minutes, double Used, string Plan, long Stamp, int? Cards = null)
{
    [JsonIgnore] public double Left => Math.Clamp(100 - Used, 0, 100);
    [JsonIgnore]
    public string Title => Plan.ToLowerInvariant() switch
    {
        "pro" => "Pro 200",
        "prolite" => "Pro 100",
        "promax" => "Pro 500",
        "plus" => "Plus",
        "team" => "Team",
        "enterprise" => "Enterprise",
        "business" => "Business",
        "free" => "Free",
        _ => "Codex"
    };
    [JsonIgnore] public string Period => Minutes == 10080 ? T("周额度", "Weekly") : Minutes == 300 ? T("5 小时额度", "5-hour") : T("套餐额度", "Plan");
    [JsonIgnore] public long Start => Reset - Minutes * 60L;
    public bool Same(Limit? q) => q != null && q.Minutes == Minutes && Math.Abs(q.Reset - Reset) <= 30 &&
        (q.Plan == "" || Plan == "" || q.Plan.Equals(Plan, StringComparison.OrdinalIgnoreCase));
    public static Limit? Read(JsonElement x, long ts, bool live = false, int? cards = null) =>
        Preferred(ReadWindows(x, ts, live, cards));
    internal static Limit? Preferred(IEnumerable<Limit> windows)
    {
        Limit? found = null;
        foreach (var window in windows)
            if (found == null || window.Minutes == 10080 || (found.Minutes != 10080 && window.Minutes > found.Minutes))
                found = window;
        return found;
    }
    public static List<Limit> ReadWindows(JsonElement x, long ts, bool live = false, int? cards = null)
    {
        var windows = new List<Limit>(2);
        var id = x.At(live ? "limitId" : "limit_id");
        var plan = x.At(live ? "planType" : "plan_type");
        if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined) ||
            (id.ValueKind == JsonValueKind.String && id.GetString() is not ("" or "codex")) ||
            plan.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined))
            return windows;
        string name = plan.ValueKind == JsonValueKind.String ? plan.GetString()!.Trim().ToLowerInvariant() : "";
        foreach (var key in new[] { "primary", "secondary" })
        {
            var a = x.At(key);
            long reset = a.Num(live ? "resetsAt" : "resets_at");
            long minutes = a.Num(live ? "windowDurationMins" : "window_minutes");
            var v = a.At(live ? "usedPercent" : "used_percent");
            if (reset < 1000000000 || reset > 20000000000 || minutes <= 0 || minutes > 60 * 24 * 366 || v.ValueKind != JsonValueKind.Number)
                continue;
            if (!v.TryGetDouble(out double used) || !double.IsFinite(used) || used < 0 || used > 100)
                continue;
            // Validate against observation time, not today's clock when replaying history.
            var next = new Limit(reset, (int)minutes, used, name, ts, cards);
            if (ts >= next.Start - 30 && ts < next.Reset)
                windows.Add(next);
        }
        return windows;
    }
}

// Primary is the preferred accounting window, regardless of its wire key.
record LimitPair(Limit Primary, Limit Secondary);

record Charge(decimal Input, decimal Cache, decimal Output)
{
    public decimal USD => Input + Cache + Output;
}
record Price(decimal[] Standard, decimal? Fast = null, decimal? Ultrafast = null,
             DateTimeOffset? UltrafastChangeAt = null, decimal? UltrafastAfter = null)
{
    // A rate card can span the end of a promotion. Use the request time, not the report time.
    public decimal? Multiplier(string tier, long unix) => tier switch
    {
        "default" or "standard" or "auto" or "" => 1m,
        "priority" or "fast" => Fast,
        "ultrafast" => UltrafastChangeAt is { } at && unix >= at.ToUnixTimeSeconds() ? UltrafastAfter : Ultrafast,
        _ => null
    };
    internal bool Valid() => Standard is { Length: 8 } && Standard.All(v => v is >= 0 and <= 1000000) &&
        Fast is not (<= 0 or > 100) && Ultrafast is not (<= 0 or > 100) && UltrafastAfter is not (<= 0 or > 100) &&
        (UltrafastChangeAt.HasValue == UltrafastAfter.HasValue) && (!UltrafastAfter.HasValue || Ultrafast.HasValue);
}
record Tariff(string Date, decimal UsdCny, int LongThreshold, Dictionary<string, Price> Models)
{
    [JsonIgnore]
    public string? Warning
    {
        get; init;
    }
    [JsonIgnore]
    public bool UsingEmbedded
    {
        get; init;
    }
    static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };
    static Tariff Parse(Stream source)
    {
        var t = JsonSerializer.Deserialize<Tariff>(source, ReadOptions);
        if (t?.Models is not { Count: > 0 } || string.IsNullOrWhiteSpace(t.Date) || t.LongThreshold <= 0 ||
           t.UsdCny is <= 0 or > 1000 ||
           t.Models.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Value == null || !p.Value.Valid()))
            throw new InvalidDataException(T("无效的模型费率、上下文阈值或汇率", "Invalid model price, context limit or exchange rate"));
        return t;
    }
    internal static Tariff Embedded()
    {
        using var data = typeof(Tariff).Assembly.GetManifestResourceStream("UsageDesk.rates.json")
            ?? throw new InvalidDataException(T("缺少内置价格表", "The built-in rate card is missing"));
        return Parse(data) with
        {
            UsingEmbedded = true
        };
    }
    public static Tariff Load(Tariff? previous = null, string? location = null)
    {
        location ??= Path.Combine(AppContext.BaseDirectory, "rates.json");
        try
        {
            using var input = new FileStream(location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Parse(input);
        }
        catch (FileNotFoundException)
        {
            // A single-EXE distribution intentionally has no external rate file.
            return Embedded();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            if (previous != null)
                return previous with
                {
                    Warning = T("价格表异常，沿用上次费率", "Rate card unavailable. Using previous prices.")
                };
            return Embedded() with
            {
                Warning = T("价格表异常，使用内置费率", "Rate card unavailable. Using built-in prices.")
            };
        }
    }
    public Charge? Estimate(Entry x)
    {
        if (string.IsNullOrEmpty(x.Model) || x.Model == "unknown" || !Models.TryGetValue(x.Model, out var rate))
            return null;
        if (x.Cache < 0 || x.Write < 0 || (long)x.Cache + x.Write > x.Input || x.Output < 0 || x.Reason < 0 || x.Reason > x.Output)
            return null;
        decimal? f = rate.Multiplier(x.Tier, x.Time);
        if (!f.HasValue)
            return null;
        // Input includes reads and writes. Output already includes reasoning tokens.
        // Codex exposes a single write count, so value it at the published default 30m rate.
        var p = rate.Standard;
        int k = x.Input > LongThreshold ? 4 : 0;
        decimal factor = f.Value / 1000000m;
        return new(((x.Input - x.Cache - x.Write) * p[k] + x.Write * p[k + 3]) * factor, x.Cache * p[k + 1] * factor, x.Output * p[k + 2] * factor);
    }
}

record Entry(string Id, long Time, string Model, string Tier, string Effort, int Input, int Cache, int Write, int Output, int Reason, Limit? Meter, bool Agent)
{
    [JsonIgnore] public int Total => Input + Output;
    public string SessionKey { get; init; } = "";
    [JsonIgnore] public string Project { get; init; } = "";
}
class Segment
{
    public long HistoryStart
    {
        get; set;
    }
    public long Offset
    {
        get; set;
    }
    // Committed newline and scanned EOF differ while the writer streams a line.
    public long Observed
    {
        get; set;
    }
    public long Created
    {
        get; set;
    }
    [JsonIgnore]
    public bool CursorOnly
    {
        get; set;
    }
    [JsonIgnore] public long Length => Math.Max(Offset, Observed);
    public Segment Fork()
    {
        var work = (Segment)MemberwiseClone();
        work.Rows = new List<Entry>(Rows);
        work.Readings = new List<Limit>(Readings);
        work.Companions = new List<LimitPair>(Companions);
        return work;
    }
    public string Tier { get; set; } = "";
    public string Effort { get; set; } = "";
    public string Model { get; set; } = "";
    public bool Agent
    {
        get; set;
    }
    public int Invalid
    {
        get; set;
    }
    // A malformed price override retains the request and its counters. Older
    // caches cannot distinguish those warnings or recover skipped long lines.
    [JsonRequired]
    public int PricingWarnings
    {
        get; set;
    }
    // Recheck only this file when its earliest dated fault leaves the
    // retention window. Undated damage cannot safely be aged out.
    [JsonRequired]
    public long? FirstFault
    {
        get; set;
    }
    public List<Entry> Rows { get; set; } = new();
    // One preferred window per observation, including snapshots with no new usage.
    public List<Limit> Readings { get; set; } = new();
    [JsonRequired] public List<LimitPair> Companions { get; set; } = new();
    public Limit? Last
    {
        get; set;
    }
    public int Pending
    {
        get; set;
    }
    public long PackedSize
    {
        get; set;
    }
    public long PackedWrite
    {
        get; set;
    }
    public string Tail { get; set; } = "";
    public string SessionKey { get; set; } = "";
    [JsonIgnore] public string Project { get; private set; } = "";
    [JsonIgnore]
    public long SavedAt
    {
        get; set;
    }
    [JsonIgnore]
    public bool Dirty
    {
        get; set;
    }

    // Malformed Unicode in a label or price must not discard the request.
    static string? OptionalText(JsonElement p, string key)
    {
        try
        {
            return p.Str(key);
        }
        catch (InvalidOperationException) { return null; }
    }

    // Re-read the first line on cache hits instead of persisting a directory name.
    public void Metadata(ReadOnlySpan<byte> line)
    {
        if (line.StartsWith("\uFEFF"u8))
            line = line[3..];
        if (line.Length > 1024 * 1024)
            return;
        try
        {
            using var doc = JsonDocument.Parse(line.ToArray());
            if (doc.RootElement.Str("type") != "session_meta")
                return;
            var p = doc.RootElement.At("payload");
            if (OptionalText(p, "id") is { Length: > 0 } id)
                SessionKey = Json.Hash(id);
            Agent = p.At("source").At("subagent").ValueKind == JsonValueKind.Object;
            string cwd = (OptionalText(p, "cwd") ?? "").Replace('/', '\\').TrimEnd('\\');
            string leaf = Path.GetFileName(cwd);
            Project = string.IsNullOrWhiteSpace(leaf) || leaf.EndsWith(':') ||
                leaf.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)
                ? "" : leaf;
            // A restored segment contains no directory metadata. Attach the display
            // label once in memory rather than cloning all entries on every request.
            if (Project.Length != 0)
                for (int i = 0; i < Rows.Count; i++)
                    Rows[i] = Rows[i] with
                    {
                        Project = Project
                    };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { }
    }

    public void RestoreMetadata(Stream input, byte[] lineBuffer, CancellationToken ct)
    {
        int pos = 0;
        while (pos < lineBuffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            int count = input.Read(lineBuffer, pos, Math.Min(32768, lineBuffer.Length - pos));
            if (count == 0)
                return;
            int newline = Array.IndexOf(lineBuffer, (byte)'\n', pos, count);
            if (newline >= 0)
            {
                Metadata(lineBuffer.AsSpan(0, newline));
                return;
            }
            pos += count;
        }
        // A long session header may put cwd after a large instruction block.
        // Do not replay any accounting state when refreshing a display label.
        using var large = new LongLine();
        large.Add(lineBuffer.AsSpan().StartsWith("\uFEFF"u8) ? lineBuffer.AsSpan(3) : lineBuffer);
        while (large.MayHaveMetadata)
        {
            ct.ThrowIfCancellationRequested();
            int count = input.Read(lineBuffer);
            if (count == 0)
                return;
            int newline = Array.IndexOf(lineBuffer, (byte)'\n', 0, count);
            large.Add(lineBuffer.AsSpan(0, newline < 0 ? count : newline));
            if (newline >= 0)
            {
                if (large.Project() is { } header)
                    Metadata(header);
                return;
            }
        }
    }

    // Follow direct properties only. Common response items and chat messages can
    // stop at their discriminator without copying or parsing the large text body.
    static bool FindProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool found = reader.ValueTextEquals(name);
            if (!reader.Read())
                return false;
            if (found)
                return true;
            reader.Skip();
        }
        return false;
    }
    enum LogEvent
    {
        Unknown, Ignore, Message, Metadata, Context, Settings, Usage, Meter
    }
    static LogEvent Discriminator(ref Utf8JsonReader reader, bool payload)
    {
        if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Trim(" \t\r\n"u8).IsEmpty ||
            (reader.ValueIsEscaped && string.IsNullOrWhiteSpace(reader.GetString())))
            return LogEvent.Unknown;
        if (payload)
        {
            if (reader.ValueTextEquals("token_count"u8))
                return LogEvent.Meter;
            return reader.ValueTextEquals("thread_settings_applied"u8) ? LogEvent.Settings : LogEvent.Ignore;
        }
        if (reader.ValueTextEquals("token_usage_record"u8))
            return LogEvent.Usage;
        if (reader.ValueTextEquals("turn_context"u8))
            return LogEvent.Context;
        if (reader.ValueTextEquals("session_meta"u8))
            return LogEvent.Metadata;
        return reader.ValueTextEquals("event_msg"u8) ? LogEvent.Message : LogEvent.Ignore;
    }
    static LogEvent Identify(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        if (!reader.Read() || !FindProperty(ref reader, "type"u8))
            return LogEvent.Unknown;
        var kind = Discriminator(ref reader, false);
        if (kind != LogEvent.Message)
            return kind;
        // The payload may precede the outer type.
        reader = new Utf8JsonReader(line);
        reader.Read();
        if (!FindProperty(ref reader, "payload"u8) || !FindProperty(ref reader, "type"u8))
            return LogEvent.Unknown;
        return Discriminator(ref reader, true);
    }

    (string Model, string Tier) PricingFields(JsonElement p)
    {
        bool invalid = p.ValueKind != JsonValueKind.Object;
        string Field(string key, string fallback)
        {
            var value = p.At(key);
            if (p.ValueKind != JsonValueKind.Object)
                return "unknown";
            // Older clients also emit null for an unset override.
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return fallback;
            if (OptionalText(p, key) is { } text && !string.IsNullOrWhiteSpace(text))
                return text;
            invalid = true;
            return "unknown";
        }
        var model = Field("model", Model);
        var tier = Field("service_tier", Tier);
        if (invalid)
        {
            Invalid++;
            PricingWarnings++;
        }
        return (model, tier);
    }

    // Use only an explicit root timestamp. It can still be readable when a
    // later payload field is malformed or the event discriminator is missing.
    static long? FaultTime(ReadOnlySpan<byte> line)
    {
        try
        {
            var reader = new Utf8JsonReader(line);
            if (reader.Read() && FindProperty(ref reader, "timestamp"u8) &&
                reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var time))
                return time.ToUnixTimeSeconds();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { }
        return null;
    }

    void Damaged(LogEvent kind, long? time, long oldest)
    {
        if (kind is LogEvent.Unknown or LogEvent.Meter)
            Pending = Rows.Count;
        if (kind is LogEvent.Unknown or LogEvent.Context or LogEvent.Settings)
            (Model, Tier, Effort) = ("unknown", "unknown", "");
        // An old boundary still closes the batch, even when the damage no
        // longer affects the time range covered by reports and tasks.
        if (time < oldest)
            return;
        Invalid++;
        if (time.HasValue && (!FirstFault.HasValue || time < FirstFault))
            FirstFault = time;
    }

    public void ReadLine(ReadOnlySpan<byte> line, string source, long pos, long oldest) =>
        ReadLine(line, source, pos, oldest, null);

    void ReadLine(ReadOnlySpan<byte> line, string source, long pos, long oldest, string? digest)
    {
        if (pos == 0 && line.StartsWith("\uFEFF"u8))
            line = line[3..];
        if (line.Length > MaxBufferedLine && digest == null)
        {
            using var large = new LongLine();
            large.Add(line);
            large.Commit(this, source, pos, oldest);
            return;
        }
        if (line.Trim(" \t\r\n"u8).IsEmpty)
            return;
        var kind = LogEvent.Unknown;
        try
        {
            kind = Identify(line);
            if (kind == LogEvent.Unknown)
            {
                Damaged(kind, FaultTime(line), oldest);
                return;
            }
            if (kind == LogEvent.Ignore)
                return;
            if (kind == LogEvent.Metadata)
            {
                if (pos == 0)
                    Metadata(line);
                return;
            }
            // Even a missing, expired or malformed snapshot ends the pending batch.
            // The next account's meter must never claim these requests on a later scan.
            int pendingStart = Pending;
            if (kind == LogEvent.Meter)
                Pending = Rows.Count;
            using var doc = JsonDocument.Parse(line.ToArray());
            var r = doc.RootElement;
            var p = r.At("payload");
            if (kind == LogEvent.Context)
            {
                (Model, Tier) = PricingFields(p);
                Effort = OptionalText(p, "effort") ?? Effort;
                return;
            }
            if (kind == LogEvent.Settings)
            {
                var s = p.At("thread_settings");
                (Model, Tier) = PricingFields(s);
                if (s.At("reasoning_effort").ValueKind != JsonValueKind.Undefined)
                    Effort = OptionalText(s, "reasoning_effort") ?? "";
                return;
            }
            long ts = r.At("timestamp").GetDateTimeOffset().ToUnixTimeSeconds();
            if (ts < oldest)
                return;
            if (kind == LogEvent.Meter)
            {
                var windows = Limit.ReadWindows(p.At("rate_limits"), ts);
                var q = Limit.Preferred(windows);
                if (q == null)
                    return;
                Last = q;
                Readings.Add(q);
                foreach (var other in windows)
                    if (other.Minutes < q.Minutes)
                        Companions.Add(new(q, other));
                // A completion is generally written just before its quota snapshot.
                for (int j = pendingStart; j < Rows.Count; j++)
                    if (Math.Abs(ts - Rows[j].Time) <= 180)
                        Rows[j] = Rows[j] with
                        {
                            Meter = q
                        };
            }
            else if (kind == LogEvent.Usage)
            {
                var u = p.At("usage");
                // Older clients omit optional counters. A present but malformed
                // counter cannot safely be treated as zero (especially cache hits).
                long Optional(string key, long fallback = 0) => u.At(key).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                    ? fallback : u.Num(key, -1);
                long Detail(string flat, string details, string nested)
                {
                    var group = u.At(details);
                    if (group.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                        return Optional(flat);
                    if (group.ValueKind != JsonValueKind.Object)
                        return -1;
                    if (group.At(nested).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                        return Optional(flat);
                    long value = group.Num(nested, -1);
                    return Optional(flat, value) == value ? value : -1;
                }
                long input = u.Num("input_tokens", -1), cached = Detail("cached_input_tokens", "input_tokens_details", "cached_tokens"),
                    writes = Optional("cache_write_input_tokens"), output = u.Num("output_tokens", -1),
                    reasoning = Detail("reasoning_output_tokens", "output_tokens_details", "reasoning_tokens");
                if (input < 0 || output < 0 || input > int.MaxValue || output > int.MaxValue || input + output > int.MaxValue ||
                    cached < 0 || writes < 0 || cached > input || writes > input - cached || reasoning < 0 || reasoning > output ||
                    Optional("total_tokens", input + output) != input + output)
                {
                    Damaged(kind, ts, oldest);
                    return;
                }
                int n = (int)input, c = (int)cached, w = (int)writes, o = (int)output, re = (int)reasoning;
                var id = p.Str("response_id");
                var session = p.Str("thread_id") is { Length: > 0 } tid ? Json.Hash(tid) : SessionKey;
                var (model, tier) = PricingFields(p);
                // Preserve repeated identical lines at distinct offsets while
                // distinguishing unrelated files sharing a basename and offset.
                string key = string.IsNullOrWhiteSpace(id)
                    ? Json.Hash(source + "-" + pos + "-" + session + "-" + (digest ?? Convert.ToHexString(SHA256.HashData(line))))
                    : Json.Hash(id);
                Rows.Add(new Entry(key, ts, model.Length == 0 ? "unknown" : model, tier, Effort, n, c, w, o, re, null, Agent)
                {
                    SessionKey = string.IsNullOrEmpty(session) ? source : session,
                    Project = this.Project
                });
            }
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            Damaged(kind, FaultTime(line), oldest);
        }
    }

    // Utf8JsonReader keeps the start of an unfinished token. On large lines
    // retain only the fields read above, including when type follows payload.
    // No message bodies, partial records or parser state go into the cache.
    sealed class LongLine : IDisposable
    {
        readonly byte[] buffer = new byte[16 * 1024];
        readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        readonly (JsonObject? Object, string? Name)[] path = new (JsonObject?, string?)[6];
        JsonReaderState state;
        int held;
        bool clipped, failed, started, noise;
        string? key;
        LogEvent outer, inner;
        long? faultTime;
        bool Ignored => outer == LogEvent.Ignore || (outer == LogEvent.Message && inner == LogEvent.Ignore);
        public bool MayHaveMetadata => !failed && !noise && outer is LogEvent.Unknown or LogEvent.Metadata;

        public void Dispose() => hash.Dispose();

        static bool Keep(string? parent, string field) => parent switch
        {
            null => field is "type" or "timestamp" or "payload",
            "payload" => field is "type" or "model" or "service_tier" or "effort" or "thread_settings" or
                "response_id" or "thread_id" or "usage" or "rate_limits" or "source" or "id" or "cwd",
            "source" => field == "subagent",
            "thread_settings" => field is "model" or "service_tier" or "reasoning_effort",
            "usage" => field is "input_tokens" or "output_tokens" or "cached_input_tokens" or "cache_write_input_tokens" or
                "reasoning_output_tokens" or "total_tokens" or "input_tokens_details" or "output_tokens_details",
            "input_tokens_details" => field == "cached_tokens",
            "output_tokens_details" => field == "reasoning_tokens",
            "rate_limits" => field is "plan_type" or "limit_id" or "primary" or "secondary",
            "primary" or "secondary" => field is "resets_at" or "window_minutes" or "used_percent",
            _ => false
        };

        static JsonNode? Text(ref Utf8JsonReader reader)
        {
            try
            {
                return reader.GetString();
            }
            catch (InvalidOperationException) { return false; }
        }

        void Collect(ref Utf8JsonReader reader)
        {
            int d = reader.CurrentDepth;
            var token = reader.TokenType;
            bool oversized = clipped;
            clipped = false;
            if (token is JsonTokenType.EndObject or JsonTokenType.EndArray || d >= path.Length)
                return;
            if (d == 0)
            {
                path[0] = (new JsonObject(), null);
                return;
            }
            var (parent, name) = path[d - 1];
            if (token == JsonTokenType.PropertyName)
            {
                key = !oversized && parent != null && reader.GetString() is { } field && Keep(name, field) ? field : null;
                return;
            }
            JsonObject? child = null;
            if (parent != null && key != null)
            {
                if (d == 1 && key == "timestamp" && !oversized && token == JsonTokenType.String &&
                    reader.TryGetDateTimeOffset(out var time))
                    faultTime = time.ToUnixTimeSeconds();
                if (key == "type" && !oversized)
                {
                    if (d == 1)
                        outer = Discriminator(ref reader, false);
                    else if (name == "payload")
                        inner = Discriminator(ref reader, true);
                }
                // A non-scalar or overlong value at a scalar field remains
                // malformed, never an omitted override or a truncated ID.
                parent[key] = token switch
                {
                    JsonTokenType.StartObject => child = new JsonObject(),
                    JsonTokenType.String when !oversized => Text(ref reader),
                    JsonTokenType.Number => JsonNode.Parse(reader.ValueSpan),
                    JsonTokenType.Null => null,
                    _ => false
                };
            }
            if (token is JsonTokenType.StartObject or JsonTokenType.StartArray)
                path[d] = (child, key);
            key = null;
        }

        // All complete tokens have been consumed. A giant quoted token may
        // contain escaped quotes and span arbitrarily many chunks. Drop its
        // validated interior, retaining the opening quote and any split escape.
        void MakeRoom()
        {
            var bytes = buffer.AsSpan(0, held);
            int quote = bytes.IndexOf((byte)'"');
            if (quote < 0 || quote > held / 2)
            {
                // A comma and whitespace can precede an unfinished value.
                int prefix = bytes.Length - bytes.TrimStart(" \t\r,"u8).Length;
                if (prefix < 2)
                    throw new JsonException();
                int keep = bytes[..prefix].Contains((byte)',') ? 1 : 0;
                buffer[0] = (byte)',';
                bytes[prefix..].CopyTo(bytes[keep..]);
                held -= prefix - keep;
                return;
            }
            int cut = quote + 1;
            while (cut < held)
            {
                int next = bytes[cut..].IndexOfAny((byte)'"', (byte)'\\');
                if (next < 0)
                {
                    cut = held;
                    break;
                }
                cut += next;
                if (bytes[cut] == '"')
                {
                    // A complete property name can still be waiting for ':'.
                    if (cut + 1 < held)
                    {
                        held = cut + 1;
                        return;
                    }
                    break;
                }
                if (held - cut < 6)
                    break;
                cut += bytes[cut + 1] == 'u' ? 6 : 2;
            }
            bytes[cut..].CopyTo(bytes[(quote + 1)..]);
            held -= cut - quote - 1;
            clipped = true;
        }

        void Parse(bool final)
        {
            var reader = new Utf8JsonReader(buffer.AsSpan(0, held), final, state);
            while (reader.Read())
            {
                Collect(ref reader);
                if (Ignored)
                    return;
            }
            state = reader.CurrentState;
            int read = (int)reader.BytesConsumed;
            buffer.AsSpan(read, held - read).CopyTo(buffer);
            held -= read;
            if (held == buffer.Length)
                MakeRoom();
        }

        public void Add(ReadOnlySpan<byte> part)
        {
            if (failed || noise || Ignored)
                return;
            hash.AppendData(part);
            if (!started)
            {
                part = part.TrimStart(" \t\r"u8);
                if (part.IsEmpty)
                    return;
                started = true;
                noise = part[0] != '{';
                if (noise)
                    return;
            }
            try
            {
                while (!part.IsEmpty && !Ignored)
                {
                    int length = Math.Min(buffer.Length - held, part.Length);
                    part[..length].CopyTo(buffer.AsSpan(held));
                    held += length;
                    part = part[length..];
                    if (held == buffer.Length)
                        Parse(false);
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { failed = true; }
        }

        public byte[]? Project()
        {
            if (!failed && !noise)
            {
                try
                {
                    Parse(true);
                    return Ignored ? null : JsonSerializer.SerializeToUtf8Bytes(path[0].Object);
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { }
            }
            return null;
        }

        public void Commit(Segment segment, string source, long pos, long oldest)
        {
            // Keep ignoring legacy unframed image data, but never let it
            // bridge pending requests into the next account's observation.
            if (!started || Ignored || (noise && segment.Pending == segment.Rows.Count))
                return;
            if (Project() is { } record)
                segment.ReadLine(record, source, pos, oldest, Convert.ToHexString(hash.GetHashAndReset()));
            else if (!Ignored)
                segment.Damaged(outer == LogEvent.Message ? inner : outer, faultTime, oldest);
        }
    }

    const int MaxBufferedLine = 512 * 1024;
    [JsonIgnore] public long ResumeOffset => Observed - Offset > MaxBufferedLine ? Observed : Offset;

    // Bound memory even for embedded images or very long tool output.
    public void Append(Stream input, string source, long oldest, byte[] chunk, byte[] lineBuffer, CancellationToken ct = default, bool sealedInput = false)
    {
        int n, held = 0;
        // When a live writer is still appending a giant record, poll only
        // new bytes. Replay from its start once a newline has arrived.
        if (!sealedInput && ResumeOffset > Offset && input.CanSeek && input.Position == ResumeOffset)
        {
            while ((n = input.Read(chunk)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (chunk.AsSpan(0, n).Contains((byte)'\n'))
                    break;
            }
            if (n == 0)
            {
                Observed = input.Position;
                return;
            }
            input.Position = Offset;
        }
        long cursor = Offset;
        LongLine? large = null;
        try
        {
            while ((n = input.Read(chunk, 0, chunk.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                var rest = chunk.AsSpan(0, n);
                while (!rest.IsEmpty)
                {
                    int split = rest.IndexOf((byte)'\n');
                    int len = split < 0 ? rest.Length : split;
                    if (split >= 0 && held == 0 && large == null)
                        ReadLine(rest[..len], source, Offset, oldest);
                    else if (large == null && len <= lineBuffer.Length - held)
                    {
                        rest[..len].CopyTo(lineBuffer.AsSpan(held));
                        held += len;
                        if (split >= 0)
                            ReadLine(lineBuffer.AsSpan(0, held), source, Offset, oldest);
                    }
                    else
                    {
                        if (large == null)
                        {
                            large = new LongLine();
                            var prefix = lineBuffer.AsSpan(0, held);
                            large.Add(Offset == 0 && prefix.StartsWith("\uFEFF"u8) ? prefix[3..] : prefix);
                        }
                        large.Add(rest[..len]);
                        if (split >= 0)
                        {
                            large.Commit(this, source, Offset, oldest);
                            large.Dispose();
                            large = null;
                        }
                    }
                    int used = len + (split >= 0 ? 1 : 0);
                    cursor += used;
                    if (split >= 0)
                    {
                        Offset = cursor;
                        held = 0;
                    }
                    rest = rest[used..];
                }
            }
            // Archive records need not end in a newline.
            if (sealedInput && cursor != Offset)
            {
                if (large != null)
                    large.Commit(this, source, Offset, oldest);
                else
                    ReadLine(lineBuffer.AsSpan(0, held), source, Offset, oldest);
                Offset = cursor;
            }
            Observed = cursor;
        }
        finally
        {
            large?.Dispose();
        }
    }
}
