using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Text.Json;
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
    public List<Entry> Rows { get; set; } = new();
    // One preferred window per observation, including snapshots with no new usage.
    public List<Limit> Readings { get; set; } = new();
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
            if (p.Str("id") is { Length: > 0 } id)
                SessionKey = Json.Hash(id);
            Agent = p.At("source").At("subagent").ValueKind == JsonValueKind.Object;
            string cwd = (p.Str("cwd") ?? "").Replace('/', '\\').TrimEnd('\\');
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
        catch (JsonException) { }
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
        Ignore, Metadata, Context, Settings, Usage, Meter
    }
    static LogEvent Identify(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        if (!reader.Read() || !FindProperty(ref reader, "type"u8) || reader.TokenType != JsonTokenType.String)
            return LogEvent.Ignore;
        if (reader.ValueTextEquals("token_usage_record"u8))
            return LogEvent.Usage;
        if (reader.ValueTextEquals("turn_context"u8))
            return LogEvent.Context;
        if (reader.ValueTextEquals("session_meta"u8))
            return LogEvent.Metadata;
        if (!reader.ValueTextEquals("event_msg"u8))
            return LogEvent.Ignore;
        // The payload may precede the outer type.
        reader = new Utf8JsonReader(line);
        reader.Read();
        if (!FindProperty(ref reader, "payload"u8) || !FindProperty(ref reader, "type"u8) || reader.TokenType != JsonTokenType.String)
            return LogEvent.Ignore;
        if (reader.ValueTextEquals("token_count"u8))
            return LogEvent.Meter;
        return reader.ValueTextEquals("thread_settings_applied"u8) ? LogEvent.Settings : LogEvent.Ignore;
    }

    (string Model, string Tier) PricingFields(JsonElement p)
    {
        bool invalid = false;
        string Field(string key, string fallback)
        {
            var value = p.At(key);
            // Older clients also emit null for an unset override.
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return fallback;
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
                return text;
            invalid = true;
            return "unknown";
        }
        var model = Field("model", Model);
        var tier = Field("service_tier", Tier);
        if (invalid)
            Invalid++;
        return (model, tier);
    }

    public void ReadLine(ReadOnlySpan<byte> line, string source, long pos, long oldest)
    {
        if (pos == 0 && line.StartsWith("\uFEFF"u8))
            line = line[3..];
        if (line.Trim(" \t\r\n"u8).IsEmpty)
            return;
        try
        {
            var kind = Identify(line);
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
                Effort = p.Str("effort") ?? Effort;
                return;
            }
            if (kind == LogEvent.Settings)
            {
                var s = p.At("thread_settings");
                (Model, Tier) = PricingFields(s);
                if (s.At("reasoning_effort").ValueKind != JsonValueKind.Undefined)
                    Effort = s.Str("reasoning_effort") ?? "";
                return;
            }
            long ts = r.At("timestamp").GetDateTimeOffset().ToUnixTimeSeconds();
            if (ts < oldest)
                return;
            if (kind == LogEvent.Meter)
            {
                var q = Limit.Read(p.At("rate_limits"), ts);
                if (q == null)
                    return;
                Last = q;
                Readings.Add(q);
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
                    Invalid++;
                    return;
                }
                int n = (int)input, c = (int)cached, w = (int)writes, o = (int)output, re = (int)reasoning;
                var id = p.Str("response_id");
                var session = p.Str("thread_id") is { Length: > 0 } tid ? Json.Hash(tid) : SessionKey;
                var (model, tier) = PricingFields(p);
                // Preserve repeated identical lines at distinct offsets while
                // distinguishing unrelated files sharing a basename and offset.
                string key = string.IsNullOrWhiteSpace(id)
                    ? Json.Hash(source + "-" + pos + "-" + session + "-" + Convert.ToHexString(SHA256.HashData(line)))
                    : Json.Hash(id);
                Rows.Add(new Entry(key, ts, model.Length == 0 ? "unknown" : model, tier, Effort, n, c, w, o, re, null, Agent)
                {
                    SessionKey = string.IsNullOrEmpty(session) ? source : session,
                    Project = this.Project
                });
            }
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or ArgumentException) { Invalid++; }
    }

    // Bound memory even for embedded images or very long tool output.
    public void Append(Stream input, string source, long oldest, byte[] chunk, byte[] lineBuffer, CancellationToken ct = default, bool sealedInput = false)
    {
        int n, held = 0;
        bool skip = Observed - Offset > lineBuffer.Length;
        long cursor = skip ? Observed : Offset;
        while ((n = input.Read(chunk, 0, chunk.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var rest = chunk.AsSpan(0, n);
            while (!rest.IsEmpty)
            {
                int split = rest.IndexOf((byte)'\n');
                int len = split < 0 ? rest.Length : split;
                if (split >= 0 && held == 0 && !skip)
                    ReadLine(rest[..len], source, Offset, oldest);
                else if (!skip)
                {
                    if (held + len <= lineBuffer.Length)
                    {
                        rest[..len].CopyTo(lineBuffer.AsSpan(held));
                        held += len;
                        if (split >= 0)
                            ReadLine(lineBuffer.AsSpan(0, held), source, Offset, oldest);
                    }
                    else
                        skip = true;
                }
                int used = len + (split >= 0 ? 1 : 0);
                cursor += used;
                if (split >= 0)
                {
                    Offset = cursor;
                    skip = false;
                    held = 0;
                }
                rest = rest[used..];
            }
        }
        // A compressed archive is immutable. Its final JSON record is valid
        // without a newline, while a live writer may still be appending bytes.
        if (sealedInput && !skip && held > 0)
        {
            ReadLine(lineBuffer.AsSpan(0, held), source, Offset, oldest);
            Offset = cursor;
        }
        Observed = cursor;
    }
}
