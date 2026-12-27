using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UsageDesk;

// A quota period identifies a set of usage records. The account identity comes
// from the signed-in client, never from the creator of a thread.
// Persist the local label in the original JSON property. Only new, auto-numbered
// labels follow the UI language. A user-defined name is always displayed verbatim.
sealed record AccountProfile(int Id, string? Identity, [property: JsonPropertyName("Name")] string Label, int? AutoNumber = null)
{
    [JsonIgnore]
    public string Name => AutoNumber is int n ? T($"账号 {n:00}", $"Account {n:00}") : Label;
    internal bool Reserves(string candidate)
    {
        bool Same(string text) => text.Equals(candidate, StringComparison.OrdinalIgnoreCase);
        return AutoNumber is int n ? Same($"账号 {n:00}") || Same($"Account {n:00}") : Same(Label);
    }
}
sealed record AccountLink(int Owner, Limit Snapshot, bool Automatic);
sealed record AccountPeriod(Limit Window, AccountProfile? Owner, bool Automatic, bool Conflict = false);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
sealed record UnverifiedPeriod(string Plan, int Minutes, long Reset, long Stamp)
{
    public Limit Anchor() => new(Reset, Minutes, 0, Plan, Stamp);
}
sealed class AccountLedger
{
    [JsonRequired] public string Salt { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
    [JsonRequired] public List<AccountProfile> People { get; set; } = new();
    [JsonRequired] public List<AccountLink> Links { get; set; } = new();
    // Optional in v3.2 ledgers. Retain only the cycle key and observation time.
    public List<UnverifiedPeriod> Unconfirmed { get; set; } = new();
    // Existing ledgers already carry a random salt. Restoring the file must
    // restore its generation without rewriting it or disclosing the salt.
    [JsonIgnore] public string Generation => IsAvailable ? Json.Hash("account-ledger|" + Salt) : "";
    [JsonIgnore] public bool IsAvailable => !invalid;
    [JsonIgnore]
    public long Revision
    {
        get; private set;
    }
    [JsonIgnore]
    public bool SaveFailed
    {
        get; private set;
    }
    string? file;
    bool invalid;
    bool stored;
    public static AccountLedger Load(string? path)
    {
        if (path == null)
            return new();
        try
        {
            var data = JsonSerializer.Deserialize<AccountLedger>(File.ReadAllText(path))!;
            if (string.IsNullOrWhiteSpace(data.Salt) || data.People.Any(x => x.Id is < 1 or >= int.MaxValue - 1 || x.AutoNumber is <= 0 || string.IsNullOrWhiteSpace(x.Label)) ||
                data.People.Where(p => p.Identity != null).GroupBy(p => p.Identity).Any(g => g.Count() > 1) ||
                data.Unconfirmed.Any(x => x.Plan == null || x.Minutes is <= 0 or > 527040 ||
                    x.Reset is <= 0 or > 20000000000 || x.Stamp is <= 0 or > 20000000000) ||
               data.People.Select(x => x.Id).Distinct().Count() != data.People.Count ||
               data.Links.Any(l => !data.People.Any(p => p.Id == l.Owner) || l.Snapshot.Plan == null || l.Snapshot.Minutes <= 0 ||
                   l.Snapshot.Reset <= 0 || l.Snapshot.Reset > 20000000000 || l.Snapshot.Stamp <= 0 || l.Snapshot.Stamp > 20000000000 ||
                   l.Snapshot.Used is < 0 or > 100))
                throw new InvalidDataException();
            data.file = path;
            data.stored = true;
            return data;
        }
        catch (FileNotFoundException) { return new() { file = path }; }
        catch (DirectoryNotFoundException) { return new() { file = path }; }
        catch { return new() { invalid = true, SaveFailed = true }; }
    }
    bool Save()
    {
        map = null;
        Revision++;
        return Write(false);
    }
    // An empty ledger needs a durable generation before other files may
    // refer to it. A racing creator's ledger must never be overwritten.
    public bool EnsureStored() => Write(true);
    bool Write(bool ensureOnly)
    {
        if (invalid)
            return false;
        if (file == null)
            return true;
        string pending = file + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            bool exists = File.Exists(file);
            if (exists)
            {
                var disk = Load(file);
                if (!disk.IsAvailable || disk.Generation != Generation)
                {
                    invalid = SaveFailed = true;
                    return false;
                }
                stored = true;
                if (ensureOnly)
                    return true;
            }
            else if (stored && !ensureOnly)
            {
                // The ledger was removed while running. Do not silently
                // recreate it with the previous generation's accounts.
                invalid = SaveFailed = true;
                return false;
            }
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, this);
            File.Move(pending, file, exists && !ensureOnly);
            stored = true;
            SaveFailed = false;
            return true;
        }
        catch { SaveFailed = true; return false; }
        finally
        {
            try
            {
                File.Delete(pending);
            }
            catch { }
        }
    }
    public static string? Fingerprint(string? email, string salt) => string.IsNullOrWhiteSpace(email) ? null :
        Json.Hash(salt + "|" + email.Trim().ToLowerInvariant());
    public static bool Same(Limit a, Limit b) => string.Equals(a.Plan, b.Plan, StringComparison.OrdinalIgnoreCase) && a.Same(b);
    public AccountProfile? Find(int id) => People.FirstOrDefault(p => p.Id == id);
    int NextId => People.Select(p => p.Id).DefaultIfEmpty().Max() + 1;
    public static int NameLength(string name) => new StringInfo(name.Trim()).LengthInTextElements;
    public bool NameAvailable(string name, int except = 0) => NameLength(name) is > 0 and <= 18 && !name.Any(char.IsControl) &&
        !People.Any(p => p.Id != except && p.Reserves(name.Trim()));
    AccountProfile Add(string? identity, string? name)
    {
        int id = NextId;
        int? generated = null;
        if (name == null)
        {
            int seq = id;
            do
            {
                generated = seq++;
                name = $"账号 {generated:00}";
            } while (!NameAvailable(name) || !NameAvailable($"Account {generated:00}"));
        }
        var p = new AccountProfile(id, identity, name.Trim(), generated);
        People.Add(p);
        return p;
    }
    public bool Rename(int id, string name)
    {
        var n = People.FindIndex(p => p.Id == id);
        if (invalid || n < 0 || !NameAvailable(name, id))
            return false;
        People[n] = People[n] with
        {
            Label = name.Trim(),
            AutoNumber = null
        };
        Save();
        return true;
    }
    Limit[] rawWindows = Array.Empty<Limit>();
    Limit? anonymous;
    IEnumerable<Limit> Unknown
    {
        get
        {
            foreach (var marker in Unconfirmed)
                yield return marker.Anchor();
            if (anonymous != null)
                yield return anonymous;
        }
    }
    long? asOf;
    WindowMap? map;
    WindowMap Bound => map ??= new(Links, rawWindows, Unknown, asOf);
    static bool Visible(Limit q, long? now) => now == null ||
        (q.Stamp >= now.Value - Journal.HistorySeconds && q.Stamp <= now.Value);

    // Bind the journal anchors before the display substitutes a live reset.
    // Replace the whole view so a removed or expired bridge cannot linger.
    public void BindWindows(IEnumerable<Limit> raw, Limit? anonymous, long? now = null)
    {
        var next = raw.ToArray();
        bool changed = this.anonymous != anonymous || !rawWindows.SequenceEqual(next);
        if (asOf == now && !changed)
            return;
        if (changed || Links.Any(l => Visible(l.Snapshot, asOf) != Visible(l.Snapshot, now)) ||
            Unknown.Concat(next).Any(q => Visible(q, asOf) != Visible(q, now)))
            Revision++;
        rawWindows = next;
        this.anonymous = anonymous;
        asOf = now;
        map = null;
        // A scan can reveal a shared anchor after the anonymous poll.
        // Never create an account file for an anonymous user with no links.
        if (!invalid && anonymous is { } q && Visible(q, now) &&
            Bound.Resolve(q).Links.Any(l => Visible(l.Snapshot, q.Stamp)) &&
            !Unconfirmed.Any(x => x.Reset == q.Reset && x.Stamp >= q.Stamp && Same(x.Anchor(), q)))
        {
            Unconfirmed.RemoveAll(x => x.Stamp < q.Stamp - Journal.HistorySeconds ||
                x.Reset == q.Reset && Same(x.Anchor(), q));
            Unconfirmed.Add(new(q.Plan, q.Minutes, q.Reset, q.Stamp));
            Save();
        }
    }
    sealed class Resolution
    {
        public readonly List<AccountLink> Links = new();
        public bool Anonymous;
        public bool Conflict => Links.Count != 0 && (Anonymous || Links.Any(x => x.Owner != Links[0].Owner));
    }
    // Reset tolerance is not transitive. Propagate uncertainty along observed
    // overlaps, but never infer ownership beyond a direct match.
    sealed class WindowMap
    {
        readonly Dictionary<(string, int, long), Resolution> index = new();
        readonly Limit[] anchors;
        public readonly List<AccountLink> Links;
        static (string, int, long) Key(Limit q) => (q.Plan.ToLowerInvariant(), q.Minutes, q.Reset);
        public WindowMap(IEnumerable<AccountLink> links, IEnumerable<Limit> raw, IEnumerable<Limit> anonymous, long? now)
        {
            Links = links.Where(l => Visible(l.Snapshot, now)).ToList();
            var unknown = anonymous.Where(q => Visible(q, now)).ToList();
            anchors = raw.Where(q => Visible(q, now)).Concat(Links.Select(l => l.Snapshot)).Concat(unknown)
                .DistinctBy(Key).OrderBy(q => q.Plan, StringComparer.OrdinalIgnoreCase)
                .ThenBy(q => q.Minutes).ThenBy(q => q.Reset).ToArray();
            // Adjacent compatible anchors share the same conflict decision.
            for (int i = 0; i < anchors.Length; i++)
            {
                var q = anchors[i];
                index[Key(q)] = i > 0 && Same(anchors[i - 1], q) ? index[Key(anchors[i - 1])] : new();
            }
            foreach (var link in Links)
                index[Key(link.Snapshot)].Links.Add(link);
            foreach (var q in unknown)
                index[Key(q)].Anonymous = true;
        }
        public Resolution Resolve(Limit q)
        {
            if (index.TryGetValue(Key(q), out var exact))
                return exact;
            // A measurement or live reading may itself span two groups.
            var result = new Resolution();
            foreach (var group in anchors.Where(a => Same(a, q)).Select(a => index[Key(a)]).Distinct())
            {
                result.Links.AddRange(group.Links);
                result.Anonymous |= group.Anonymous;
            }
            return result;
        }
    }
    public List<AccountLink> Matches(Limit q)
    {
        var result = Bound.Resolve(q);
        if (result.Anonymous)
            return new();
        return result.Conflict ? result.Links.ToList() : result.Links.Where(l => Same(l.Snapshot, q)).ToList();
    }
    public bool Conflict(Limit q) => Bound.Resolve(q).Conflict;
    public int Observe(string? identity, Limit q)
    {
        if (invalid)
            return 0;
        bool unidentified = string.IsNullOrWhiteSpace(identity);
        bool removed = !unidentified && Unconfirmed.RemoveAll(x => x.Stamp < q.Stamp - Journal.HistorySeconds ||
            x.Stamp <= q.Stamp && Same(x.Anchor(), q)) > 0;
        if (removed)
            map = null;
        if (unidentified || anonymous != null || asOf < q.Stamp)
            BindWindows(rawWindows, unidentified ? q : null, asOf is long at ? Math.Max(at, q.Stamp) : null);
        if (unidentified)
            return 0;
        var account = People.FirstOrDefault(p => p.Identity == identity);
        var links = Links.Where(l => Same(l.Snapshot, q) && l.Snapshot.Stamp >= q.Stamp - Journal.HistorySeconds).ToList();
        if (account == null && links.Count == 1 && !links[0].Automatic && !Conflict(q) && Find(links[0].Owner) is { Identity: null } local)
        {
            account = local with
            {
                Identity = identity
            };
            People[People.IndexOf(local)] = account;
        }
        account ??= Add(identity, null);
        var prev = links.FirstOrDefault(l => l.Owner == account.Id && l.Automatic);
        if (prev != null && prev.Snapshot.Stamp > q.Stamp)
        {
            if (removed)
                Save();
            return account.Id;
        }
        Links.RemoveAll(x => Same(x.Snapshot, q) && (!x.Automatic || x.Owner == account.Id));
        Links.Add(new(account.Id, q with
        {
            Cards = null,
            Reset = prev?.Snapshot.Reset ?? q.Reset
        }, true));
        Links.RemoveAll(l => l.Snapshot.Stamp < q.Stamp - Journal.HistorySeconds);
        Prune();
        Save();
        return invalid ? 0 : account.Id;
    }
    void Prune() => People.RemoveAll(p => p.Identity == null && !Links.Any(l => l.Owner == p.Id));
    // A manual link can be changed or cleared; a server observation is protected.
    public bool Assign(Limit q, int id, string? create = null)
    {
        var resolution = Bound.Resolve(q);
        if (invalid || !Visible(q, asOf) || resolution.Anonymous || resolution.Conflict || resolution.Links.Any(x => x.Automatic))
            return false;
        if (create != null)
        {
            if (!NameAvailable(create))
                return false;
            id = Add(null, create).Id;
        }
        else if (id != 0 && Find(id) == null)
            return false;
        Links.RemoveAll(x => !x.Automatic && Same(x.Snapshot, q));
        if (id != 0)
            Links.Add(new(id, q with
            {
                Cards = null
            }, false));
        Prune();
        Save();
        return true;
    }
    public List<AccountPeriod> Periods(IEnumerable<Limit> local, long now)
    {
        var result = new List<AccountPeriod>();
        var candidates = local.Where(q => Visible(q, now))
            .GroupBy(q => (q.Plan, q.Minutes, q.Reset)).Select(g => g.MaxBy(q => q.Stamp)!).ToList();
        var view = new WindowMap(Links, rawWindows.Concat(candidates), Unknown, now);
        foreach (var link in view.Links)
            if (!candidates.Any(w => Same(w, link.Snapshot)))
                candidates.Add(link.Snapshot);
        foreach (var q in candidates)
        {
            var resolution = view.Resolve(q);
            bool ambiguous = resolution.Conflict;
            var links = ambiguous ? resolution.Links : resolution.Links.Where(l => Same(l.Snapshot, q)).ToList();
            if (links.Count == 0)
            {
                result.Add(new(q, null, false));
                continue;
            }
            foreach (var group in links.GroupBy(l => l.Owner))
            {
                var l = group.MaxBy(x => x.Snapshot.Stamp)!;
                var latest = ambiguous || l.Snapshot.Stamp > q.Stamp ? l.Snapshot : q;
                result.Add(new(latest, Find(l.Owner), l.Automatic, ambiguous));
            }
        }
        // A shared anchor may be seen more than once when nearby local
        // windows overlap the matching tolerance. Only show its snapshot once.
        return result.DistinctBy(p => (p.Owner?.Id, p.Window.Plan, p.Window.Minutes, p.Window.Reset))
            .OrderByDescending(p => p.Window.Stamp).ToList();
    }
}
