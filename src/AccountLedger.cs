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
sealed class AccountLedger
{
    [JsonRequired] public string Salt { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
    public List<AccountProfile> People { get; set; } = new();
    public List<AccountLink> Links { get; set; } = new();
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
    public static AccountLedger Load(string? path)
    {
        if (path == null || !File.Exists(path))
            return new()
            {
                file = path
            };
        try
        {
            var data = JsonSerializer.Deserialize<AccountLedger>(File.ReadAllText(path))!;
            if (string.IsNullOrWhiteSpace(data.Salt) || data.People.Any(x => x.Id is < 1 or >= int.MaxValue - 1 || x.AutoNumber is <= 0 || string.IsNullOrWhiteSpace(x.Label)) ||
                data.People.Where(p => p.Identity != null).GroupBy(p => p.Identity).Any(g => g.Count() > 1) ||
               data.People.Select(x => x.Id).Distinct().Count() != data.People.Count ||
               data.Links.Any(l => !data.People.Any(p => p.Id == l.Owner) || l.Snapshot.Plan == null || l.Snapshot.Minutes <= 0 ||
                   l.Snapshot.Reset <= 0 || l.Snapshot.Reset > 20000000000 || l.Snapshot.Stamp <= 0 || l.Snapshot.Stamp > 20000000000 ||
                   l.Snapshot.Used is < 0 or > 100))
                throw new InvalidDataException();
            data.file = path;
            return data;
        }
        catch { return new() { invalid = true, SaveFailed = true }; }
    }
    bool Save()
    {
        Revision++;
        if (invalid)
            return false;
        if (file == null)
            return true;
        try
        {
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(this));
            File.Move(file + ".new", file, true);
            SaveFailed = false;
            return true;
        }
        catch { SaveFailed = true; return false; }
    }
    public static string? Fingerprint(string? email, string salt) => string.IsNullOrWhiteSpace(email) ? null :
        Json.Hash(salt + "|" + email.Trim().ToLowerInvariant());
    public static bool Same(Limit a, Limit b) => a.Plan == b.Plan && a.Same(b);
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
        if (n < 0 || !NameAvailable(name, id))
            return false;
        People[n] = People[n] with
        {
            Label = name.Trim(),
            AutoNumber = null
        };
        Save();
        return true;
    }
    public List<AccountLink> Matches(Limit q) => Links.Where(x => Same(x.Snapshot, q)).ToList();
    public bool Conflict(Limit q)
    {
        var links = Matches(q);
        // A client can drift from a shared anchor toward one side of the
        // matching tolerance. Never use that drift to resolve an overlap.
        return links.Select(l => l.Owner).Distinct().Skip(1).Any() ||
            links.Any(a => Links.Any(b => a.Owner != b.Owner && Same(a.Snapshot, b.Snapshot)));
    }
    public int Observe(string? identity, Limit q)
    {
        if (string.IsNullOrEmpty(identity))
            return 0;
        var account = People.FirstOrDefault(p => p.Identity == identity);
        var links = Matches(q);
        if (account == null && links.Count == 1 && !links[0].Automatic && Find(links[0].Owner) is { Identity: null } local)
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
            return account.Id;
        Links.RemoveAll(x => Same(x.Snapshot, q) && (!x.Automatic || x.Owner == account.Id));
        Links.Add(new(account.Id, q with
        {
            Cards = null,
            Reset = prev?.Snapshot.Reset ?? q.Reset
        }, true));
        Links.RemoveAll(l => l.Snapshot.Stamp < q.Stamp - Journal.HistorySeconds);
        Prune();
        Save();
        return account.Id;
    }
    void Prune() => People.RemoveAll(p => p.Identity == null && !Links.Any(l => l.Owner == p.Id));
    // A manual link can be changed or cleared; a server observation is protected.
    public bool Assign(Limit q, int id, string? create = null)
    {
        if (Matches(q).Any(x => x.Automatic))
            return false;
        if (create != null)
        {
            if (!NameAvailable(create))
                return false;
            id = Add(null, create).Id;
        }
        else if (id != 0 && Find(id) == null)
            return false;
        Links.RemoveAll(x => Same(x.Snapshot, q));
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
        long oldest = now - Journal.HistorySeconds;
        var candidates = local.Where(q => q.Stamp >= oldest && q.Stamp <= now)
            .GroupBy(q => (q.Plan, q.Minutes, q.Reset)).Select(g => g.MaxBy(q => q.Stamp)!).ToList();
        foreach (var link in Links.Where(l => l.Snapshot.Stamp >= oldest && l.Snapshot.Stamp <= now))
            if (!candidates.Any(w => Same(w, link.Snapshot)))
                candidates.Add(link.Snapshot);
        foreach (var q in candidates)
        {
            var links = Matches(q).Where(l => l.Snapshot.Stamp <= now && l.Snapshot.Stamp >= oldest).ToList();
            if (links.Count == 0)
            {
                result.Add(new(q, null, false));
                continue;
            }
            bool ambiguous = Conflict(q);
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
