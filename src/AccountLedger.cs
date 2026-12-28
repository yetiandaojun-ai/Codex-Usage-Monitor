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
sealed record AccountLimit(int Owner, Limit Window, bool Local = false);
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
    // Optional in older ledgers. Never recycle a previously published local ID.
    public int LastId
    {
        get; set;
    }
    // Additional verified limits constrain spending, never request ownership.
    public List<AccountLimit> Limits { get; set; } = new();
    // Optional in v3.2 ledgers. Retain only the cycle key and observation time.
    public List<UnverifiedPeriod> Unconfirmed { get; set; } = new();
    // Existing ledgers already carry a random salt. Restoring the file must
    // restore its generation without rewriting it or disclosing the salt.
    [JsonIgnore] public string Generation => IsAvailable ? Json.Hash("account-ledger|" + Salt) : "";
    [JsonIgnore] public bool IsAvailable => !invalid;
    // Consumers cache request attribution. Poll timestamps and percentages
    // alone do not change which account may claim a request.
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
    static bool Valid(Limit q) => q.Plan != null && q.Minutes is > 0 and <= 527040 &&
        q.Reset is > 0 and <= 20000000000 && q.Stamp is > 0 and <= 20000000000 &&
        q.Used is >= 0 and <= 100;
    static bool ActiveAtRead(Limit q) => Valid(q) && q.Stamp >= q.Start - 30 && q.Stamp < q.Reset;
    public static AccountLedger Load(string? path) => Read(path, false);
    static AccountLedger Read(string? path, bool checkingWrite)
    {
        if (path == null)
            return new();
        try
        {
            var data = JsonSerializer.Deserialize<AccountLedger>(File.ReadAllText(path))!;
            if (string.IsNullOrWhiteSpace(data.Salt) || data.LastId is < 0 or >= int.MaxValue - 1 ||
                data.People.Any(x => x.Id is < 1 or >= int.MaxValue - 1 || x.AutoNumber is <= 0 || string.IsNullOrWhiteSpace(x.Label)) ||
                data.People.Where(p => p.Identity != null).GroupBy(p => p.Identity).Any(g => g.Count() > 1) ||
                data.Unconfirmed.Any(x => !Valid(x.Anchor())) ||
                data.People.Select(x => x.Id).Distinct().Count() != data.People.Count ||
                data.Links.Any(l => data.Find(l.Owner) == null || !Valid(l.Snapshot)) ||
                data.Limits.Any(l => string.IsNullOrWhiteSpace(data.Find(l.Owner)?.Identity) ||
                    !ActiveAtRead(l.Window) || l.Window.Cards != null))
                throw new InvalidDataException();
            data.LastId = Math.Max(data.LastId, data.People.Select(p => p.Id).DefaultIfEmpty().Max());
            data.file = path;
            data.stored = true;
            return data;
        }
        catch (FileNotFoundException) { return new() { file = path }; }
        catch (DirectoryNotFoundException) { return new() { file = path }; }
        // Sharing violations are retryable on an already loaded ledger.
        catch (IOException) when (checkingWrite) { throw; }
        catch { return new() { invalid = true, SaveFailed = true }; }
    }
    // AccountProfile, AccountLink and Limit are immutable. Edit private copies
    // of every list so even callers holding old references see no failed edit.
    AccountLedger Draft()
    {
        var draft = (AccountLedger)MemberwiseClone();
        draft.People = new(People);
        draft.Links = new(Links);
        draft.Limits = new(Limits);
        draft.Unconfirmed = new(Unconfirmed);
        draft.map = null;
        return draft;
    }
    bool Commit(AccountLedger draft)
    {
        bool changed = OwnershipChanged(draft);
        if (!Write(draft))
            return false;
        if (changed)
            Revision++;
        People = draft.People;
        LastId = draft.LastId;
        Links = draft.Links;
        Limits = draft.Limits;
        Unconfirmed = draft.Unconfirmed;
        anonymous = draft.anonymous;
        asOf = draft.asOf;
        map = null;
        return true;
    }
    // An empty ledger needs a durable generation before other files may
    // refer to it. A racing creator's ledger must never be overwritten.
    public bool EnsureStored() => Write(null);
    // Older releases could publish an ID before persisting the profile.
    // Keep same-generation orphan IDs unavailable even after their records
    // are isolated. This grants no identity, link or access to their history.
    public bool ReserveThrough(int id)
    {
        if (invalid || id < 0 || id >= int.MaxValue - 2)
            return false;
        if (id <= LastId)
            return true;
        var draft = Draft();
        draft.LastId = id;
        return Commit(draft);
    }
    bool Write(AccountLedger? draft)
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
                var disk = Read(file, true);
                // The same generation can still have a newer assignment, e.g.
                // another instance recovered before this one retried a write.
                if (!disk.IsAvailable || disk.Generation != Generation || disk.LastId != LastId ||
                    !disk.People.SequenceEqual(People) || !disk.Links.SequenceEqual(Links) ||
                    !disk.Unconfirmed.SequenceEqual(Unconfirmed) || !disk.Limits.SequenceEqual(Limits))
                {
                    invalid = SaveFailed = true;
                    return false;
                }
                stored = true;
                if (draft == null)
                    return true;
            }
            else if (stored)
            {
                // The ledger was removed while running. Do not silently
                // recreate it with the previous generation's accounts.
                invalid = SaveFailed = true;
                return false;
            }
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, draft ?? this);
                stream.Flush(true);
            }
            File.Move(pending, file, exists);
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
    public static int NameLength(string name) => new StringInfo(name.Trim()).LengthInTextElements;
    public bool NameAvailable(string name, int except = 0) => NameLength(name) is > 0 and <= 18 && !name.Any(char.IsControl) &&
        !People.Any(p => p.Id != except && p.Reserves(name.Trim()));
    AccountProfile? Add(string? identity, string? name)
    {
        if (LastId >= int.MaxValue - 2)
            return null;
        int id = ++LastId;
        int? generated = null;
        if (name == null)
        {
            int seq = id;
            do
            {
                if (seq == int.MaxValue)
                    return null;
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
        var draft = Draft();
        draft.People[n] = People[n] with
        {
            Label = name.Trim(),
            AutoNumber = null
        };
        return Commit(draft);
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
    static (string, int, long) Key(Limit q) => (q.Plan.ToLowerInvariant(), q.Minutes, q.Reset);
    IEnumerable<(int, bool, (string, int, long))> Owners() => Links.Where(l => Visible(l.Snapshot, asOf))
        .Select(l => (l.Owner, l.Automatic, Key(l.Snapshot)));
    IEnumerable<(string, int, long)> VisibleKeys(IEnumerable<Limit> windows) =>
        windows.Where(q => Visible(q, asOf)).Select(Key);
    bool OwnershipChanged(AccountLedger next) =>
        !Owners().ToHashSet().SetEquals(next.Owners()) ||
        !VisibleKeys(Unknown).ToHashSet().SetEquals(next.VisibleKeys(next.Unknown)) ||
        !VisibleKeys(rawWindows).ToHashSet().SetEquals(next.VisibleKeys(next.rawWindows));

    // Bind the journal anchors before the display substitutes a live reset.
    // Replace the whole view so a removed or expired bridge cannot linger.
    public void BindWindows(IEnumerable<Limit> raw, Limit? anonymous, long? now = null)
    {
        // Keep every distinct reset, including intermediate raw readings.
        // Repeated observations of an identical anchor expire with its last one.
        var anchors = new Dictionary<(string, int, long), Limit>();
        foreach (var reading in raw)
        {
            if (!Visible(reading, now))
                continue;
            var key = Key(reading);
            if (!anchors.TryGetValue(key, out var prior) || prior.Stamp < reading.Stamp)
                anchors[key] = reading;
        }
        var next = (AccountLedger)MemberwiseClone();
        next.rawWindows = anchors.Values.ToArray();
        next.anonymous = anonymous;
        next.asOf = now;
        if (OwnershipChanged(next))
            Revision++;
        rawWindows = next.rawWindows;
        this.anonymous = anonymous;
        asOf = now;
        map = null;
        // A scan can reveal a shared anchor after the anonymous poll.
        // Never create an account file for an anonymous user with no links.
        if (!invalid && anonymous is { } q && Valid(q) && Visible(q, now) &&
            Bound.Resolve(q).Links.Any(l => Visible(l.Snapshot, q.Stamp)) &&
            !Unconfirmed.Any(x => x.Reset == q.Reset && x.Stamp >= q.Stamp && Same(x.Anchor(), q)))
        {
            var draft = Draft();
            draft.Unconfirmed.RemoveAll(x => x.Stamp < q.Stamp - Journal.HistorySeconds ||
                x.Reset == q.Reset && Same(x.Anchor(), q));
            draft.Unconfirmed.Add(new(q.Plan, q.Minutes, q.Reset, q.Stamp));
            Commit(draft);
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
    public List<Limit> SavedLimits(int owner, Limit main, long now) => invalid ? new() : Limits
        .Where(x => x.Owner == owner && x.Window.Minutes != main.Minutes &&
            x.Window.Plan.Equals(main.Plan, StringComparison.OrdinalIgnoreCase) &&
            x.Window.Stamp <= now && x.Window.Reset > now)
        .Select(x => x.Window).OrderByDescending(q => q.Stamp).DistinctBy(q => q.Minutes).ToList();
    public bool SyncedLimit(int owner, Limit window) => !invalid && Limits.Any(x =>
        x.Owner == owner && !x.Local && x.Window.Stamp == window.Stamp && Same(x.Window, window));
    void StoreLimits(int owner, Limit main, List<Limit>? readings)
    {
        Limits.RemoveAll(x => x.Window.Reset <= main.Stamp ||
            x.Owner == owner && x.Window.Stamp <= main.Stamp && x.Window.Minutes == main.Minutes &&
            x.Window.Plan.Equals(main.Plan, StringComparison.OrdinalIgnoreCase));
        if (readings == null || !ActiveAtRead(main))
            return;
        foreach (var q in readings)
        {
            if (!ActiveAtRead(q) || q.Minutes == main.Minutes || q.Stamp != main.Stamp ||
                !main.Plan.Equals(q.Plan, StringComparison.OrdinalIgnoreCase))
                continue;
            int at = Limits.FindIndex(x => x.Owner == owner && x.Window.Minutes == q.Minutes &&
                x.Window.Plan.Equals(q.Plan, StringComparison.OrdinalIgnoreCase));
            var cap = new AccountLimit(owner, q with
            {
                Plan = main.Plan,
                Cards = null
            });
            if (at < 0)
                Limits.Add(cap);
            else if (Limits[at].Window.Stamp <= q.Stamp)
                Limits[at] = cap;
        }
    }
    // A journal event can refine a verified cap but cannot establish one.
    // Preserve the server reset to prevent accumulated drift across periods.
    public bool RememberLimits(int owner, Limit main, List<Limit> readings)
    {
        if (invalid || owner <= 0 || !Valid(main) || Conflict(main) ||
            !Matches(main).Any(l => l.Automatic && l.Owner == owner))
            return false;
        AccountLedger? draft = null;
        for (int i = 0; i < Limits.Count; i++)
        {
            var cap = Limits[i];
            var prior = cap.Window;
            if (cap.Owner != owner || prior.Minutes == main.Minutes ||
                !main.Plan.Equals(prior.Plan, StringComparison.OrdinalIgnoreCase))
                continue;
            var latest = readings.Where(q => ActiveAtRead(q) && Same(q, prior) && q.Stamp >= main.Stamp &&
                q.Stamp > prior.Stamp && q.Stamp < prior.Reset && q.Stamp < main.Reset &&
                q.Stamp >= main.Start - 30 && !Conflict(q)).MaxBy(q => q.Stamp);
            if (latest == null)
                continue;
            draft ??= Draft();
            draft.Limits[i] = new(owner, prior with
            {
                Used = latest.Used,
                Stamp = latest.Stamp
            }, true);
        }
        return draft == null || Commit(draft);
    }
    public int Observe(string? identity, Limit q, List<Limit>? readings = null)
    {
        if (invalid || !Valid(q))
            return 0;
        long? now = asOf is long at ? Math.Max(at, q.Stamp) : null;
        if (string.IsNullOrWhiteSpace(identity))
        {
            BindWindows(rawWindows, q, now);
            return 0;
        }
        var draft = Draft();
        draft.asOf = now;
        draft.anonymous = null;
        int owner = draft.Link(identity, q, readings);
        return owner > 0 && Commit(draft) ? owner : 0;
    }
    int Link(string identity, Limit q, List<Limit>? readings)
    {
        Unconfirmed.RemoveAll(x => x.Stamp < q.Stamp - Journal.HistorySeconds ||
            x.Stamp <= q.Stamp && Same(x.Anchor(), q));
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
        if (account == null)
            return 0;
        var prev = links.FirstOrDefault(l => l.Owner == account.Id && l.Automatic);
        if (prev != null && prev.Snapshot.Stamp > q.Stamp)
            return account.Id;
        Links.RemoveAll(x => Same(x.Snapshot, q) && (!x.Automatic || x.Owner == account.Id));
        Links.Add(new(account.Id, q with
        {
            Cards = null,
            Reset = prev?.Snapshot.Reset ?? q.Reset
        }, true));
        Links.RemoveAll(l => l.Snapshot.Stamp < q.Stamp - Journal.HistorySeconds);
        StoreLimits(account.Id, q, readings);
        Prune();
        return account.Id;
    }
    void Prune() => People.RemoveAll(p => p.Identity == null && !Links.Any(l => l.Owner == p.Id));
    // A manual link can be changed or cleared; a server observation is protected.
    public bool Assign(Limit q, int id, string? create = null)
    {
        if (invalid || !Valid(q) || !Visible(q, asOf))
            return false;
        var resolution = Bound.Resolve(q);
        if (resolution.Anonymous || resolution.Conflict || resolution.Links.Any(x => x.Automatic))
            return false;
        var draft = Draft();
        if (create != null)
        {
            if (!NameAvailable(create) || draft.Add(null, create) is not { } local)
                return false;
            id = local.Id;
        }
        else if (id != 0 && Find(id) == null)
            return false;
        draft.Links.RemoveAll(x => !x.Automatic && Same(x.Snapshot, q));
        if (id != 0)
            draft.Links.Add(new(id, q with
            {
                Cards = null
            }, false));
        draft.Prune();
        return Commit(draft);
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
