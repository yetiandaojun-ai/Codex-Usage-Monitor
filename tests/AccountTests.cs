using System;
using System.IO;
using System.Linq;

namespace UsageDesk;

// Synthetic snapshots only. Do not open the installed account ledger.
internal static class AccountTests
{
    static void Check(bool ok, string msg)
    {
        if (!ok)
            throw new InvalidDataException("Account ledger: " + msg);
    }
    public static void Run(string temp)
    {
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
        Check(reopened.IsAvailable && reopened.Generation.Length > 0 && reopened.Generation != reopened.Salt &&
            reopened.Generation == book.Generation && !saved.Contains("Generation") && File.ReadAllText(path) == saved,
            "derive a stable generation without rewriting a healthy legacy ledger");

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
        var right = second with
        {
            Reset = first.Reset + 40
        };
        var bridge = log with
        {
            Reset = first.Reset + 20
        };
        foreach (bool reverse in new[] { false, true })
        {
            string file = Path.Combine(root, $"bridge-{reverse}.json");
            var overlap = AccountLedger.Load(file);
            overlap.Observe(reverse ? b : a, reverse ? right : first);
            overlap.Observe(reverse ? a : b, reverse ? first : right);
            overlap = AccountLedger.Load(file);
            Check(!overlap.Conflict(first) && !overlap.Conflict(right) && overlap.Conflict(bridge),
                "nearby owners alone do not prove an overlap");
            var offline = overlap.Periods(new[] { bridge, first, right }, now);
            Check(offline.Count == 2 && offline.All(p => p.Conflict) &&
                offline.Select(p => p.Window.Used).ToHashSet().SetEquals(new[] { first.Used, right.Used }),
                "offline raw anchor freezes both cards even without explicit binding");
            var raw = new[] { first, right, bridge, first, first, right };
            overlap.BindWindows(reverse ? raw.Reverse() : raw, null, now);
            var revision = overlap.Revision;
            overlap.BindWindows(new[] { right, bridge, first with { Used = 66, Stamp = now } }, null, now);
            Check(overlap.Revision == revision && overlap.Conflict(first) && overlap.Conflict(right),
                "votes, order and percentages cannot suppress an intermediate reset or change ownership");
            foreach (var current in new[] { first, right })
            {
                var displayed = overlap.Periods(new[] { current }, now);
                Check(overlap.Conflict(current) && overlap.Matches(current).Select(x => x.Owner).Distinct().Count() == 2 &&
                    displayed.Count == 2 && displayed.All(p => p.Conflict && p.Automatic),
                    "live replacement must preserve ambiguous journal ownership");
                foreach (var person in overlap.People)
                    Check(AccountRange.Rows(displayed.Where(p => p.Owner == person),
                        _ => new() { template }, 0, now).Count == 0, "neither account may export shared requests");
                Check(!overlap.Assign(current, 0) && !overlap.Assign(bridge, 0, "强制分配") &&
                    overlap.People.Count == 2 && overlap.Links.Count == 2, "automatic conflicts cannot be edited");
            }
            overlap.BindWindows(new[] { bridge with { Plan = "" }, bridge with { Minutes = 300 },
                bridge with { Stamp = now + 1 }, bridge with { Stamp = boundary.Stamp - 1 } }, null, now);
            Check(!overlap.Conflict(first) && !overlap.Conflict(right), "inactive or incompatible anchors cannot bridge owners");
            overlap.BindWindows(new[] { bridge with { Stamp = boundary.Stamp } }, null, now);
            Check(overlap.Conflict(first), "include the exact history boundary");
            overlap.BindWindows(empty, null, now);
            Check(!overlap.Conflict(first) && !overlap.Conflict(right) && overlap.Revision > revision,
                "removed anchor releases both accounts and invalidates cached attribution");
        }

        var drift = AccountLedger.Load(null);
        drift.Observe(a, first);
        var near = first with
        {
            Reset = first.Reset - 20,
            Stamp = now - 90
        };
        drift.Observe(a, near);
        drift.Observe(b, right with
        {
            Reset = first.Reset + 30
        });
        Check(drift.Conflict(near) && drift.Matches(near).Count == 2, "task reset drift retains both owners");
        string unknownFile = Path.Combine(root, "unconfirmed.json");
        var unknown = AccountLedger.Load(unknownFile);
        var ten = first with
        {
            Used = 10
        };
        var unverified = first with
        {
            Used = 71,
            Stamp = now - 2
        };
        int confirmed = unknown.Observe(a, ten);
        var legacy = System.Text.Json.JsonSerializer.Serialize(new
        {
            unknown.Salt,
            unknown.People,
            unknown.Links
        });
        File.WriteAllText(unknownFile, legacy);
        unknown = AccountLedger.Load(unknownFile);
        Check(unknown.IsAvailable && unknown.Unconfirmed.Count == 0 && unknown.Limits.Count == 0 &&
            unknown.LastId == confirmed && File.ReadAllText(unknownFile) == legacy,
            "legacy ledgers load without inventing caps or rewriting the original file");
        Check(unknown.Observe(null, unverified) == 0, "missing identity yields no account");
        string pendingJson = File.ReadAllText(unknownFile);
        using var pendingDoc = System.Text.Json.JsonDocument.Parse(pendingJson);
        var marker = pendingDoc.RootElement.GetProperty("Unconfirmed").EnumerateArray().Single();
        Check(marker.EnumerateObject().Select(x => x.Name).ToHashSet().SetEquals(new[] { "Plan", "Minutes", "Reset", "Stamp" }),
            "pending markers contain no usage, identity or credits");
        foreach (var brokenMarker in new[] { "null", "{}", marker.GetRawText().Replace("\"Minutes\":10080", "\"Minutes\":0"),
            marker.GetRawText().Replace("{", "{\"Used\":71,") })
        {
            string corrupt = pendingJson.Replace(marker.GetRawText(), brokenMarker);
            File.WriteAllText(unknownFile, corrupt);
            var damaged = AccountLedger.Load(unknownFile);
            Check(!damaged.IsAvailable && !damaged.EnsureStored() && File.ReadAllText(unknownFile) == corrupt,
                "invalid pending marker cannot discard the protection or rewrite the file");
        }
        File.WriteAllText(unknownFile, pendingJson);
        unknown = AccountLedger.Load(unknownFile);
        Check(unknown.IsAvailable && unknown.Conflict(first), "restart preserves anonymous conflict");
        var frozen = unknown.Periods(new[] { unverified }, now).Single();
        Check(frozen.Owner?.Id == confirmed && frozen.Window.Used == 10 && frozen.Window.Stamp == ten.Stamp &&
            frozen.Conflict && unknown.Matches(unverified).Count == 0 && !unknown.Assign(unverified, 0),
            "anonymous reading cannot borrow a previous account, change the card or allow export");
        unknown.BindWindows(new[] { bridge }, unverified, now);
        Check(unknown.Periods(new[] { bridge }, now).Single().Window.Used == 10, "anonymous journal update stays isolated");
        unknown.Observe(b, second with
        {
            Stamp = now - 1
        });
        unknown.BindWindows(new[] { bridge }, null, now);
        Check(unknown.Conflict(first) && !unknown.Conflict(second) &&
            unknown.Periods(new[] { bridge }, now).Single(p => p.Owner?.Id == confirmed).Window.Used == 10,
            "switching to an unrelated account cannot retroactively confirm an anonymous reading");
        unknown.Observe(a, unverified with
        {
            Stamp = now,
            Used = 73
        });
        unknown = AccountLedger.Load(unknownFile);
        Check(unknown.IsAvailable && unknown.Unconfirmed.Count == 0, "reconfirmation clears the persisted marker");
        var restored = unknown.Periods(new[] { unverified }, now).Single(p => p.Owner?.Id == confirmed);
        Check(!restored.Conflict && restored.Window.Used == 73 && restored.Owner?.Id == confirmed,
            "verified synchronization unfreezes the card");
        var lateScan = right with
        {
            Stamp = now + 1
        };
        unknown.Observe(null, lateScan);
        Check(unknown.Unconfirmed.Count == 0, "unrelated anonymous observations do not create markers");
        unknown.BindWindows(new[] { bridge }, lateScan, now + 1);
        var reloaded = AccountLedger.Load(unknownFile);
        reloaded.BindWindows(new[] { bridge }, null, now + 1);
        Check(reloaded.Unconfirmed.Count == 1 && reloaded.Conflict(first),
            "a later journal scan persists a newly discovered anonymous overlap");
        var expiredOwner = AccountLedger.Load(null);
        expiredOwner.Observe(a, first);
        expiredOwner.Observe(b, first with
        {
            Stamp = boundary.Stamp - 1
        });
        expiredOwner.BindWindows(new[] { first }, null, now);
        Check(!expiredOwner.Conflict(first) && expiredOwner.Matches(first).Single().Owner == 1 &&
            !expiredOwner.Periods(new[] { first }, now).Single().Conflict, "expired owner cannot poison a current match");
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
        Check(invalid.SaveFailed && !invalid.IsAvailable && invalid.Generation == "" && !invalid.EnsureStored() && invalid.Observe(a, first) == 0 &&
            !invalid.Assign(first, 0, "临时") && invalid.People.Count == 0 && File.ReadAllText(bad) == malformed,
            "unreadable ledger remains unavailable and cannot silently start over");
        File.WriteAllText(bad, "{\"Salt\":\"retained\"}");
        Check(!AccountLedger.Load(bad).IsAvailable && !AccountLedger.Load(root).IsAvailable,
            "incomplete JSON and inaccessible file paths cannot masquerade as new ledgers");
        var newFile = Path.Combine(root, "fresh.json");
        var created = AccountLedger.Load(newFile);
        var racing = AccountLedger.Load(newFile);
        Check(!File.Exists(newFile) && created.EnsureStored() && File.Exists(newFile) &&
            AccountLedger.Load(newFile).Generation == created.Generation && created.People.Count == 0,
            "explicitly persist an empty ledger before using its generation");
        var contents = File.ReadAllText(newFile) + Environment.NewLine;
        File.WriteAllText(newFile, contents);
        Check(created.EnsureStored() && !racing.EnsureStored() && File.ReadAllText(newFile) == contents,
            "ensure neither rewrites healthy files nor clobbers another generation");
        File.WriteAllText(newFile, malformed);
        Check(!created.EnsureStored() && created.SaveFailed && !created.IsAvailable && File.ReadAllText(newFile) == malformed,
            "ledger damaged after load remains untouched");
        var blocked = AccountLedger.Load(Path.Combine(root, "absent", "accounts.json"));
        Check(!blocked.EnsureStored() && blocked.SaveFailed, "failed first write does not claim durability");
        File.Move(path, Path.Combine(root, "backup.json"));
        var replacement = AccountLedger.Load(path);
        Check(replacement.IsAvailable && replacement.Generation != reopened.Generation &&
            replacement.Observe(b, second) == id && AccountLedger.Load(path).Generation == replacement.Generation &&
            AccountLedger.Load(Path.Combine(root, "backup.json")).Generation == reopened.Generation,
            "reused numeric IDs are isolated by generation and restored backups retain their identity");
        AtomicWrites(root, first with
        {
            Used = 10
        }, second with
        {
            Used = 80
        }, now);
        SavedWindows(root, first, second, now);
    }

    static void AtomicWrites(string root, Limit a, Limit b, long now)
    {
        string path = Path.Combine(root, "locked.json");
        var ledger = AccountLedger.Load(path);
        Check(ledger.EnsureStored(), "empty ledger ready for locked update");
        string trail = Path.Combine(root, "locked-trail.json");
        var archive = MeterArchive.Open(trail, ledger.Generation);
        var original = File.ReadAllBytes(path);
        var people = ledger.People;
        var links = ledger.Links;
        var caps = ledger.Limits;
        var shortWindow = new Limit(now + 3600, 300, 100, a.Plan, a.Stamp);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int failed = ledger.Observe("alpha", a, new() { a, shortWindow });
            archive.Observe(failed, a);
            Check(failed == 0 && ledger.SaveFailed && ledger.IsAvailable && ledger.LastId == 0 &&
                ledger.Revision == 0 && ledger.Matches(a).Count == 0 && ledger.People == people &&
                ledger.Links == links && ledger.Limits == caps && people.Count + links.Count + caps.Count == 0 &&
                archive.Reads.Count == 0 && File.ReadAllBytes(path).SequenceEqual(original),
                "failed account never published to a held reference, trail or disk");
        }
        var restarted = AccountLedger.Load(path);
        int id = restarted.Observe("beta", b);
        archive = MeterArchive.Open(trail, restarted.Generation);
        archive.Observe(id, b);
        archive = MeterArchive.Open(trail, restarted.Generation);
        Check(id == 1 && restarted.People.Single().Identity == "beta" && restarted.Matches(a).Count == 0 &&
            archive.Reads.Single().Reading.Used == 80 && archive.Timeline(id, now).Count == 0 &&
            restarted.SavedLimits(id, b, now).Count == 0 && restarted.Links.Single().Snapshot.Used == b.Used,
            "an unpublished number has no snapshot to leak into the first successful account");
        Check(ledger.Observe("alpha", a) == 0 && !ledger.IsAvailable &&
            AccountLedger.Load(path).Find(id)?.Identity == "beta", "a stale writer cannot overwrite the new owner");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(restarted.Observe("beta", b) == 0 && restarted.SaveFailed && restarted.IsAvailable,
                "a temporary read lock cannot authorize a write or invalidate the loaded generation");
        Check(restarted.Assign(a, 0, "manual"), "manual account created");
        var local = restarted.People.Single(x => x.Identity == null);
        var markers = restarted.Unconfirmed;
        long revision = restarted.Revision;
        original = File.ReadAllBytes(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!restarted.Rename(id, "failed") && !restarted.Assign(a, 0) &&
                restarted.Observe("alpha", a, new() { a, shortWindow }) == 0 &&
                restarted.Revision == revision && restarted.Find(id)?.Name != "failed" &&
                restarted.Find(local.Id) == local && !restarted.Matches(a).Single().Automatic,
                "failed rename, unassignment and automatic promotion preserve committed records");
            restarted.Observe(null, b);
            Check(restarted.Conflict(b) && restarted.Unconfirmed == markers && markers.Count == 0 &&
                File.ReadAllBytes(path).SequenceEqual(original), "anonymous safety survives a failed marker write");
        }
        restarted.BindWindows(Array.Empty<Limit>(), b, now);
        Check(!restarted.SaveFailed && AccountLedger.Load(path).Conflict(b), "retry persists anonymous marker");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Check(restarted.Observe("beta", b) == 0 && restarted.Conflict(b) && restarted.Unconfirmed.Count == 1,
                "a failed verification cannot clear the protected state");
        Check(restarted.Observe("beta", b) == id && !restarted.Conflict(b) && !restarted.SaveFailed &&
            restarted.Assign(a, 0), "successful retry commits verification and unassignment");
        restarted = AccountLedger.Load(path);
        Check(restarted.Find(local.Id) == null && restarted.Observe("gamma", a) > local.Id &&
            Directory.GetFiles(root, "locked.json.*.new").Length == 0, "retired numbers stay retired across restart");

        string orphanPath = Path.Combine(root, "orphan.json");
        var orphan = AccountLedger.Load(orphanPath);
        Check(orphan.EnsureStored() && orphan.ReserveThrough(0) && !orphan.ReserveThrough(-1) &&
            !orphan.ReserveThrough(int.MaxValue) && !orphan.ReserveThrough(int.MaxValue - 2) &&
            orphan.LastId == 0, "reject invalid reservations without using up the ID space");
        using (new FileStream(orphanPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Check(!orphan.ReserveThrough(9) && orphan.SaveFailed && orphan.LastId == 0 &&
                AccountLedger.Load(orphanPath).LastId == 0, "failed orphan reservation cannot claim durability");
        Check(orphan.ReserveThrough(9) && !orphan.SaveFailed && orphan.Revision == 0 &&
            orphan.People.Count == 0 && orphan.Links.Count == 0, "reserve without creating a profile or assigning requests");
        using (new FileStream(orphanPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(orphan.ReserveThrough(9) && orphan.ReserveThrough(1) && !orphan.SaveFailed,
                "equal or lower reservations require no file access");
        orphan = AccountLedger.Load(orphanPath);
        Check(orphan.LastId == 9 && orphan.Observe("next", a) == 10 && orphan.Find(9) == null,
            "an unassigned historical ID cannot be inherited by a new login after restart");
    }

    static void SavedWindows(string root, Limit a, Limit b, long now)
    {
        string file = Path.Combine(root, "limits.json");
        var ledger = AccountLedger.Load(file);
        var cap = new Limit(now + 3600, 300, 100, a.Plan, a.Stamp, 7);
        var day = cap with
        {
            Minutes = 1440,
            Reset = now + 7200,
            Used = 10
        };
        int owner = ledger.Observe("alpha", a, new()
        {
            a, cap, day, cap with { Stamp = a.Stamp - 1, Used = 1 }, cap with { Plan = "plus" },
            cap with { Minutes = 1 }, cap with { Used = double.NaN }, cap with { Reset = a.Stamp }
        });
        int other = ledger.Observe("beta", b with
        {
            Used = 100
        });
        ledger = AccountLedger.Load(file);
        var saved = ledger.SavedLimits(owner, a, now);
        string original = File.ReadAllText(file);
        string badCap = original.Replace("\"Minutes\":300", "\"Minutes\":0");
        File.WriteAllText(file, badCap);
        var corrupt = AccountLedger.Load(file);
        Check(!corrupt.IsAvailable && !corrupt.EnsureStored() && File.ReadAllText(file) == badCap,
            "an unreadable constraint cannot silently release quota or overwrite the ledger");
        File.WriteAllText(file, original);
        Check(saved.Count == 2 && saved.All(q => q.Cards == null && ledger.SyncedLimit(owner, q)) &&
            saved.Single(q => q.Minutes == 300).Left == 0 && ledger.SavedLimits(other, b, now).Count == 0 &&
            ledger.SavedLimits(owner, a with
            {
                Plan = "plus"
            }, now).Count == 0 &&
            ledger.SavedLimits(owner, a, a.Stamp - 1).Count == 0 && ledger.Links.Count == 2 &&
            ledger.Matches(cap).Count == 0 && ledger.Periods(Array.Empty<Limit>(), now).Count == 2,
            "retain verified limits across switch and restart, never create extra ownership links");
        ledger.BindWindows(new[] { a, b }, null, now);
        long revision = ledger.Revision;
        var refreshed = a with
        {
            Stamp = now - 80,
            Used = 46
        };
        var partial = cap with
        {
            Stamp = refreshed.Stamp,
            Used = 75
        };
        Check(ledger.Observe("alpha", refreshed, new() { partial, refreshed }) == owner &&
            ledger.Observe("alpha", a, new() { a, cap }) == owner && ledger.Revision == revision &&
            ledger.SavedLimits(owner, a, now).Count == 2 && ledger.SavedLimits(owner, a, now).First().Used == 75 &&
            ledger.Matches(a).Single().Snapshot.Used == 46, "poll changes snapshots without invalidating task ownership");
        var local = cap with
        {
            Stamp = now - 1,
            Reset = cap.Reset + 12
        };
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(ledger.RememberLimits(owner, refreshed, new() { partial, local with { Reset = cap.Reset + 40 } }) &&
                !ledger.SaveFailed && !ledger.RememberLimits(other, refreshed, new() { local }),
                "replayed, unrelated and wrong-owner readings cannot write the ledger");
            Check(!ledger.RememberLimits(owner, refreshed, new() { local }) && ledger.SaveFailed &&
                ledger.SavedLimits(owner, a, now).First().Used == 75, "locked cap updates cannot leak");
        }
        Check(ledger.RememberLimits(owner, refreshed, new() { local }) && !ledger.SaveFailed &&
            ledger.Revision == revision, "same-cycle verified event can update the cap independently");
        ledger = AccountLedger.Load(file);
        var latest = ledger.SavedLimits(owner, a, now).First();
        Check(latest.Left == 0 && latest.Reset == cap.Reset && !ledger.SyncedLimit(owner, latest) &&
            ledger.SavedLimits(owner, a, cap.Reset).Single().Minutes == 1440 &&
            ledger.SavedLimits(owner, a, day.Reset).Count == 0, "local cap provenance and exact independent expirations");
        ledger.Observe(null, refreshed with
        {
            Stamp = now
        }, new() { partial });
        Check(!ledger.RememberLimits(owner, refreshed, new() { local with { Stamp = now, Used = 0 } }) &&
            ledger.SavedLimits(owner, a, now).First().Left == 0, "unverified data cannot release a cap");
        Check(ledger.Observe("alpha", a with
        {
            Stamp = day.Reset
        }) == owner &&
            AccountLedger.Load(file).Limits.Count == 0, "expired caps are pruned on a successful poll");
    }
}
