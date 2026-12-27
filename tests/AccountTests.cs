using System;
using System.IO;
using System.Linq;

namespace UsageDesk;

// Synthetic snapshots only. Do not open the installed account ledger.
internal static class AccountTests
{
    public static void Run(string temp)
    {
        static void Check(bool ok, string msg)
        {
            if (!ok)
                throw new InvalidDataException("Account ledger: " + msg);
        }
        const long now = 1800000000;
        var empty = Array.Empty<Limit>();
        var first = new Limit(now + 86400, 10080, 24, "pro", now - 120, 2);
        var second = first with
        {
            Reset = first.Reset + 900,
            Used = 85,
            Stamp = now - 100
        };
        var older = first with
        {
            Reset = now - 86400,
            Used = 100,
            Stamp = now - 86500
        };
        var root = Directory.CreateDirectory(Path.Combine(temp, "accounts-" + Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(root, "accounts.json");
        var book = AccountLedger.Load(path);
        const string email = "Test.Account@example.invalid";
        string a = AccountLedger.Fingerprint(email, book.Salt)!;
        string b = AccountLedger.Fingerprint("b@example.invalid", book.Salt)!;
        Check(a != b && a == AccountLedger.Fingerprint("  " + email.ToUpperInvariant() + " ", book.Salt)
            && a != AccountLedger.Fingerprint(email, book.Salt + "x"), "normalized and salted identities");
        Check(AccountLedger.Fingerprint(" ", book.Salt) == null && book.Observe(null, first) == 0
            && book.People.Count == 0 && !File.Exists(path), "no account inferred from anonymous data");
        int id = book.Observe(a, older);
        Check(id > 0 && book.Observe(a, first) == id, "same account across early resets");
        int other = book.Observe(b, second);
        Check(id != other && book.People.Count == 2 && book.Links.Count == 3, "two accounts with the same plan");
        var fresh = first with
        {
            Reset = first.Reset + 12,
            Stamp = now - 10,
            Used = 32
        };
        book.Observe(a, fresh);
        book.Observe(a, first);
        var snap = book.Matches(first).Single();
        Check(snap.Snapshot.Used == 32 && snap.Snapshot.Stamp == fresh.Stamp && snap.Snapshot.Cards == null,
            "late observations cannot roll back the snapshot or persist credits");
        var log = fresh with
        {
            Stamp = now - 1,
            Used = 37
        };
        var periods = book.Periods(new[] { log, second }, now);
        Check(periods.Count == 3 && periods[0].Owner?.Id == id && periods[0].Window.Used == 37
            && periods.Single(p => p.Owner?.Id == other).Window.Used == 85, "one window per snapshot with drift");
        Check(book.Periods(new[] { first with { Plan = "" } }, now).Single(p => p.Window.Plan == "").Owner == null,
            "a missing plan is not a wildcard for account attribution");
        Check(!book.Assign(first, other) && !book.Assign(first, 0) && !book.Assign(first, 0, "误分配")
            && book.People.Count == 2, "automatic observations protected");
        Check(book.Rename(id, "  主账号  ") && book.Find(id)?.Name == "主账号"
            && !book.Rename(other, "主账号") && !book.Rename(id, " ") && !book.Rename(other, new string('a', 19)),
            "validate and normalize nicknames");
        Check(!book.SaveFailed && File.Exists(path) && !File.ReadAllText(path).Contains("example.invalid", StringComparison.OrdinalIgnoreCase),
            "account file contains no email addresses");
        var saved = File.ReadAllText(path);
        var reopened = AccountLedger.Load(path);
        Check(!reopened.SaveFailed && reopened.Salt == book.Salt && reopened.Find(id)?.Name == "主账号"
            && reopened.Find(id)?.Identity == a && reopened.Periods(empty, now).Count == 3,
            "offline restart retains names, account matching and snapshots");

        var preview = AccountLedger.Load(null);
        int one = preview.Observe(a, first), two = preview.Observe(b, fresh);
        var collisions = preview.Periods(new[] { log }, now);
        Check(preview.Conflict(first) && collisions.Count == 2 && collisions.All(p => p.Conflict && p.Automatic)
            && collisions.Single(p => p.Owner?.Id == one).Window.Used == 24
            && collisions.Single(p => p.Owner?.Id == two).Window.Used == 32,
            "ambiguous local window preserves each server percentage");
        Check(!preview.SaveFailed && File.ReadAllText(path) == saved && Directory.GetFiles(root).Length == 1,
            "preview ledger is independent of persistent state");

        var manual = AccountLedger.Load(null);
        Check(manual.Periods(new[] { older }, now).Single().Owner == null && !manual.Assign(older, 999)
            && manual.Assign(older, 0, "备用"), "unattributed history and local account creation");
        var local = manual.People.Single();
        Check(manual.Assign(first, local.Id) && manual.Observe(a, first) == local.Id
            && manual.Find(local.Id)?.Name == "备用" && manual.Find(local.Id)?.Identity == a,
            "first login preserves the manually linked account");
        int owner = manual.Observe(b, second);
        Check(manual.Assign(older, owner) && manual.Matches(older).Single().Owner == owner
            && manual.Assign(older, 0) && manual.Matches(older).Count == 0, "move and unassign manual links");
        Check(manual.Assign(older, 0, "临时") && manual.Assign(older, 0) && manual.People.Count == 2,
            "drop orphaned manual accounts");

        var history = AccountLedger.Load(null);
        var boundary = older with
        {
            Stamp = now - Journal.HistorySeconds,
            Reset = now - Journal.HistorySeconds + 600
        };
        var expired = boundary with
        {
            Stamp = boundary.Stamp - 1,
            Reset = boundary.Reset - 300
        };
        history.Observe(a, expired);
        history.Observe(a, boundary);
        Check(history.Periods(empty, now).Single().Window.Stamp == boundary.Stamp, "30 day boundary");
        history.Observe(a, first with
        {
            Stamp = now
        });
        Check(history.Matches(expired).Count == 0 && history.Matches(boundary).Count == 1, "expire obsolete links");

        var duplicate = AccountLedger.Load(null);
        int duplicateId = duplicate.Observe(a, first);
        var only = duplicate.Periods(new[] { first, first with { Stamp = now, Used = 41 }, first with { Stamp = now + 1, Used = 44 } }, now);
        Check(only.Count == 1 && only.Single().Owner?.Id == duplicateId && only.Single().Window.Used == 41,
            "duplicate and future snapshots cannot inflate cycle count");
        Check(preview.Conflict(first with
        {
            Reset = first.Reset + 37
        }),
            "reset drift cannot resolve a previously observed owner conflict");
        Check(AccountLedger.NameLength(" 任务🎯e\u0301 ") == 4 &&
            duplicate.NameAvailable(string.Concat(Enumerable.Repeat("🎯", 18))) &&
            !duplicate.NameAvailable(string.Concat(Enumerable.Repeat("🎯", 19))),
            "nickname limit counts text elements");
        Check(!duplicate.NameAvailable("Account 01") && !duplicate.NameAvailable("账号 01"),
            "automatic names are reserved in both languages");

        var sample = SampleWorkspace.Create(now);
        var template = sample.Periods[0].Rows[0];
        var midnight = AccountRange.Start(now, 1);
        Check(midnight <= now && midnight.Local().Date == now.Local().Date &&
              AccountRange.Start(now, 7).Local().Date == now.Local().Date.AddDays(-6), "local day boundaries");
        var past = first with
        {
            Stamp = midnight - 1,
            Reset = midnight + 3600
        };
        var wrong = first with
        {
            Plan = "plus"
        };
        var shared = template with
        {
            Time = midnight,
            Id = "midnight"
        };
        System.Collections.Generic.List<Entry> Fetch(Limit cycle) => cycle == past ?
            new() { shared, template with { Time = midnight - 1, Id = "prior" } } : cycle == wrong ?
            new() { template with { Time = now, Id = "wrong" } } :
            new() { shared, template with { Time = now, Id = "last" }, template with { Time = now + 1, Id = "future" } };
        var daily = Dashboard.DailySnapshot(new[] { past, first, wrong }, "pro", midnight, now, Fetch);
        Check(daily.Count == 2 && daily.Sum(d => d.Rows.Count) == 2 &&
            daily.SelectMany(d => d.Rows).Select(r => r.Id).ToHashSet().SetEquals(new[] { "midnight", "last" }),
            "daily export and cycle detail use the same closed interval and unique request IDs");
        var assigned = new[] {new AccountPeriod(past,local,false),new AccountPeriod(first,local,true),
            new AccountPeriod(wrong,local,true,true)};
        var today = AccountRange.Rows(assigned, Fetch, midnight, now);
        Check(today.Count == 2 && today.Select(r => r.Id).ToHashSet().SetEquals(new[] { "midnight", "last" }),
            "cross-cycle day excludes future, prior, duplicate and conflicting usage");
        var east = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        long DayHours(int month, int day)
        {
            var date = new DateTime(2026, month, day);
            return (AccountRange.Midnight(date.AddDays(1), east) - AccountRange.Midnight(date, east)) / 3600;
        }
        Check(DayHours(3, 8) == 23 && DayHours(11, 1) == 25, "calendar days honor DST transitions");

        var bad = Path.Combine(root, "broken.json");
        const string malformed = "{\"Salt\":";
        File.WriteAllText(bad, malformed);
        var invalid = AccountLedger.Load(bad);
        invalid.Observe(a, first);
        Check(invalid.SaveFailed && File.ReadAllText(bad) == malformed, "corrupt file preserved");
    }
}
