using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Text;
using System.Windows.Automation;
using System.Windows.Forms;

namespace CodexUsageOverlay
{
    internal static class Checks
    {
        private static int passed;
        private static readonly string Artifacts = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string Fixture = Path.Combine(Path.GetTempPath(), "cth-" + Guid.NewGuid().ToString("N"));

        private static void Assert(bool ok, string what)
        {
            if (!ok) throw new Exception("Failed: " + what);
            passed++;
        }

        private static string Row(DateTime time, long total, long last, long output = 0)
        {
            return "{\"timestamp\":\"" + time.ToUniversalTime().ToString("o") +
                "\",\"ordinal\":10,\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":" +
                "{\"total_token_usage\":{\"total_tokens\":" + total + "},\"last_token_usage\":{\"total_tokens\":" +
                last + ",\"output_tokens\":" + output + "}},\"rate_limits\":null}}\n";
        }

        // MIT upstream tests/Checks.cs. A raw Zstandard block requires no external compressor.
        private static void ZstdFixture(string path, string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(0xFD2FB528u);
                writer.Write((byte)0xA0);
                writer.Write((uint)data.Length);
                int header = (data.Length << 3) | 1;
                writer.Write((byte)header);
                writer.Write((byte)(header >> 8));
                writer.Write((byte)(header >> 16));
                writer.Write(data);
            }
        }

        private static void Logs()
        {
            var now = new DateTime(2026, 12, 18, 0, 15, 0, DateTimeKind.Local);
            string active = Directory.CreateDirectory(Path.Combine(Fixture, "sessions", "2026", "12")).FullName;
            string archive = Directory.CreateDirectory(Path.Combine(Fixture, "archived_sessions")).FullName;
            string local = Path.Combine(Fixture, "cache");
            string a = Path.Combine(active, "rollout-test-" + Guid.NewGuid() + ".jsonl");
            string b = Path.Combine(archive, "rollout-test-" + Guid.NewGuid() + ".jsonl.zst");
            string fake = "{\"type\":\"response_item\",\"payload\":{\"type\":\"token_count\",\"text\":\"PRIVATE_PROMPT_MARKER\"}}\n";
            string text = new string('x', 262080) + "\n" + Row(now.AddDays(-1), 5000000000, 5000000000) +
                fake + Row(now, 5000000000, 5000000000) + Row(now, 5000000040, 40) +
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":null}}\n";
            string incomplete = Row(now, 5000000090, 50).TrimEnd('\n');
            File.WriteAllText(a, text + incomplete, new UTF8Encoding(false));
            ZstdFixture(b, Row(now, 5100000000, 80) + Row(now, 5100000005, 5));
            ZstdFixture(a + ".zst", Row(now, 1234, 1234));
            var index = new SessionIndex(Fixture, local);
            Totals t = index.Refresh(now);
            Assert(t.Files == 2 && t.Compressed == 1 && t.Errors == 0, "compressed, plain and duplicate");
            Assert(t.All == 5000000125 && t.Today == 125, "midnight, inherited balance, incomplete, repeated, 64-bit");
            Assert(index.Refresh(now).Changed == 0, "unchanged skipped");
            Assert(!File.ReadAllText(Directory.GetFiles(local)[0]).Contains("PRIVATE_PROMPT_MARKER"), "numeric cache");
            index = new SessionIndex(Fixture, local);
            Assert(index.Refresh(now).Changed == 0, "warm restart");
            File.AppendAllText(a, "\n" + Row(now, 5000000150, 20));
            t = index.Refresh(now);
            Assert(t.Changed == 1 && t.Today == 235, "complete partial line and bridge missed event");
            Assert(index.Refresh(now.AddDays(1)).Today == 0, "rollover");
            File.WriteAllText(a, Row(now, 46, 46));
            t = index.Refresh(now);
            Assert(t.Today == 131 && t.All == 131, "truncate and replace");
            File.WriteAllText(a, Row(now, 73, 73) + Row(now, 100, 27));
            t = index.Refresh(now);
            Assert(t.All == 185, "changed tail invalidates offset");
            File.WriteAllText(Directory.GetFiles(local)[0], "{broken_cache");
            index = new SessionIndex(Fixture, local);
            Assert(index.Refresh(now).All == 185, "rebuild bad cache");
            File.Delete(a);
            t = index.Refresh(now);
            Assert(t.All == 1319 && t.Compressed == 2, "compressed fallback");
            File.WriteAllText(b, "not a frame");
            Assert(index.Refresh(now).Errors == 1, "compressed read failure is visible");
        }

        private static string Receipt(DateTime time, string owner, long amount, long balance, long output = 0)
        {
            return "{\"timestamp\":\"" + time.ToUniversalTime().ToString("o") +
                "\",\"ordinal\":34,\"type\":\"token_usage_record\",\"payload\":{\"thread_id\":\"" + owner +
                "\",\"usage\":{\"total_tokens\":" + amount + ",\"output_tokens\":" + output +
                ",\"reasoning_output_tokens\":" + output / 2 + ",\"input_tokens\":" + (amount - output) +
                "},\"thread_token_usage\":{\"total_tokens\":" +
                balance + "}}}\n";
        }

        private static void Receipts()
        {
            string home = Path.Combine(Fixture, "receipts");
            string dir = Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName;
            string cache = Path.Combine(home, "cache");
            string id = Guid.NewGuid().ToString();
            string file = Path.Combine(dir, "rollout-test-" + id + ".jsonl");
            var day = new DateTime(2024, 3, 8, 0, 0, 0, DateTimeKind.Local);
            string first = Receipt(day.AddSeconds(-1), id, 100, 100);
            string compact = "{\"timestamp\":\"" + day.ToUniversalTime().ToString("o") +
                "\",\"type\":\"compacted\",\"payload\":{\"message\":\"" + new string('x', 295000) + "\"}}\n";
            File.WriteAllText(file, first + first + Receipt(day, Guid.NewGuid().ToString(), 300, 300));
            var scan = new SessionIndex(home, cache);
            var t = scan.Refresh(day);
            Assert(t.All == 100 && t.Today == 0, "receipt immediately visible, replay and foreign thread ignored");
            File.AppendAllText(file, Row(day, 100, 100) + Receipt(day, id, 60, 160));
            t = new SessionIndex(home, cache).Refresh(day);
            Assert(t.All == 160 && t.Today == 60, "warm receipt credit crosses midnight without double counting");
            File.AppendAllText(file, compact + Row(day, 100, 13) +
                Receipt(day, id, 20, 180) + Row(day, 120, 20) + Row(day, 135, 15));
            scan = new SessionIndex(home, cache);
            t = scan.Refresh(day);
            Assert(t.All == 195 && t.Today == 95 && t.Errors == 0,
                "independent compaction, unchanged snapshot, next receipt and legacy delta");
            Assert(scan.Refresh(day.AddDays(1)).Today == 0, "local date rollover with UTC history intact");
        }

        private static string Event(DateTime time, string kind, string extra = "")
        {
            return "{\"timestamp\":\"" + time.ToUniversalTime().ToString("o") +
                "\",\"ordinal\":14,\"type\":\"event_msg\",\"payload\":{\"type\":\"" + kind + "\"" + extra + "}}\n";
        }

        private static string Item(DateTime start, DateTime end, string type, int size = 0)
        {
            return Event(end, "item_completed", ",\"item\":{\"type\":\"" + type + "\",\"text\":\"" +
                new string('x', size) + "\"},\"started_at_ms\":" + new DateTimeOffset(start).ToUnixTimeMilliseconds() +
                ",\"completed_at_ms\":" + new DateTimeOffset(end).ToUnixTimeMilliseconds());
        }

        private static void Speed()
        {
            string home = Path.Combine(Fixture, "speed");
            string dir = Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName;
            string cache = Path.Combine(home, "cache");
            string id = Guid.NewGuid().ToString();
            string file = Path.Combine(dir, "rollout-test-" + id + ".jsonl");
            var t = new DateTime(2026, 12, 17, 23, 59, 50, DateTimeKind.Local);
            var scan = new SessionIndex(home, cache);
            File.WriteAllText(file, Event(t, "task_started") +
                Item(t, t.AddSeconds(1), "CommandExecution") +
                Item(t.AddSeconds(2), t.AddSeconds(3), "Reasoning", 280000) +
                Item(t.AddSeconds(3), t.AddSeconds(4), "AgentMessage"));
            Assert(scan.Refresh(t).RateCaption() == "— tok/s", "no speed without an output sample");

            string first = Receipt(t.AddSeconds(4), id, 5000, 5000, 100);
            File.AppendAllText(file, first + first + Receipt(t.AddSeconds(5), Guid.NewGuid().ToString(), 900, 900, 800));
            var live = new SessionIndex(home, cache);
            var value = live.Refresh(t);
            Assert(value.RateCaption() == "50.0 tok/s" && value.All == 5000,
                "first output start, huge item, cached timing, no input, reasoning counted once");
            File.AppendAllText(file, Row(t.AddSeconds(20), 5000, 5000, 100) +
                Row(t.AddSeconds(21), 5000, 5000, 100) + Receipt(t.AddSeconds(23), id, 4000, 9000, 60));
            value = live.Refresh(t.AddSeconds(23));
            Assert(value.OutputRate == 32 && value.Today == 4000 && value.All == 9000,
                "weighted rate over midnight, matching snapshot ends wait, duplicate snapshot ignored");
            File.AppendAllText(file, Row(t.AddSeconds(23), 9000, 4000, 60) +
                Receipt(t.AddSeconds(24), id, 2000, 11000, 30) +
                Row(t.AddSeconds(24), 11000, 2000, 30) +
                Receipt(t.AddSeconds(25), id, 2000, 13000, 90) +
                Row(t.AddSeconds(25), 13000, 2000, 90));
            value = live.Refresh(t.AddSeconds(25));
            Assert(value.OutputRate == 36 && value.All == 13000, "active rate uses just the last three intervals");
            Assert(value.WithTotal(1000000, true).OutputRate == 36, "account total preserves local speed");
            string end = Event(t.AddSeconds(26), "task_complete", ",\"last_agent_message\":\"PRIVATE_SPEED_MARKER" +
                new string('x', 75000) + "\"");
            File.AppendAllText(file, end.TrimEnd('\n'));
            Assert(live.Refresh(t).OutputRate == 36, "unfinished event at end of log");
            File.AppendAllText(file, "\n");
            Assert(live.Refresh(t).RateCaption() == "40.0 tok/s", "completed turn freezes full weighted average");
            Assert(!File.ReadAllText(Directory.GetFiles(cache)[0]).Contains("PRIVATE_SPEED_MARKER"), "no message in cache");
            live = new SessionIndex(home, cache);
            Assert(live.Refresh(t.AddDays(1)).OutputRate == 40, "speed survives idle time and restart");
            File.AppendAllText(file, Event(t.AddSeconds(50), "task_started") +
                Row(t.AddSeconds(50), 14000, 1000, 50) + Row(t.AddSeconds(51), 15000, 1000, 0));
            Assert(live.Refresh(t).OutputRate == 40, "ignore zero duration and input-only work");
            File.AppendAllText(file, Row(t.AddSeconds(52), 16000, 1000, 20));
            Assert(live.Refresh(t).OutputRate == 20, "legacy snapshot and new turn reset");
            File.AppendAllText(file, Event(t.AddSeconds(53), "turn_aborted"));
            Assert(live.Refresh(t).OutputRate == 40, "aborted turn restores completed rate");
            string other = Path.Combine(dir, "rollout-test-" + Guid.NewGuid() + ".jsonl.zst");
            ZstdFixture(other, Event(t.AddSeconds(50), "task_started") +
                Row(t.AddSeconds(55), 7000, 7000, 243) + Event(t.AddSeconds(55), "task_complete"));
            value = live.Refresh(t.AddSeconds(55));
            Assert(value.RateCaption() == "48.6 tok/s" && value.All == 23000,
                "latest output across sessions, no addition of parallel speeds");
        }

        private static AccountUsage.Bucket Bucket(string date, long tokens)
        {
            return new AccountUsage.Bucket { startDate = date, tokens = tokens };
        }

        private static AccountUsage Profile(DateTime utc, long total, params AccountUsage.Bucket[] days)
        {
            return AccountUsage.Parse(new AccountUsage.Response {
                summary = new AccountUsage.Summary { lifetimeTokens = total }, dailyUsageBuckets = days
            }, utc);
        }

        private static void Reconciliation()
        {
            var now = new DateTime(2024, 3, 8, 8, 0, 0, DateTimeKind.Utc);
            const string old = "2024-03-05", first = "2024-03-06", second = "2024-03-07", today = "2024-03-08";
            const long history = 6000000000L;
            var local = new Totals { Today = 31, All = 11020 };
            local.UtcDays[old] = 10000;
            local.UtcDays[first] = 900;
            local.UtcDays[second] = 100;
            local.UtcDays[today] = 20;

            var delayed = Profile(now, history + 800, Bucket(first, 800), Bucket(old, history));
            var view = delayed.Combine(local, now);
            Assert(view.All == history + 1020 && view.Today == 31 && view.Estimated &&
                view.Caption(false).StartsWith("≈ ") && !view.Caption(true).StartsWith("≈ "),
                "two missing dates and a partial third day, local today unchanged");
            var mixed = Profile(now, history + 950, Bucket(second, 140), Bucket(old, history),
                Bucket(today, 10), Bucket(first, 800));
            Assert(mixed.Days.Count == 3 && !mixed.Days.ContainsKey(old) &&
                mixed.Combine(local, now).All == history + 900 + 140 + 20,
                "each date independently takes its maximum, ignoring input order and older logs");
            local.UtcDays[today] += 3;
            local.Today += 3;
            view = mixed.Combine(local, now);
            Assert(view.All == history + 1063 && view.Today == 34 && local.All == 11020 &&
                mixed.Combine(view, now).All == view.All, "one increment, repeated refresh is idempotent");
            string dir = Path.Combine(Fixture, "offline");
            mixed.Save(dir);
            var saved = AccountUsage.Load(dir);
            Assert(saved.Combine(local, now).All == view.All, "offline restart preserves all three buckets");
            local.UtcDays["2024-03-09"] = 3;
            Assert(saved.Combine(local, now).All == view.All, "future local dates ignored");
            DateTime midnight = now.Date.AddDays(1);
            Assert(saved.Combine(local, midnight.AddSeconds(-1)).All == history + 1063 &&
                saved.Combine(local, midnight).All == history + 1066,
                "a fourth day keeps the unsettled excess and adds only the new work");
            Assert(saved.Combine(local, now.AddDays(4)).All == history + 1066,
                "an offline window does not discard pending dates");

            var machine = new Totals();
            machine.UtcDays[today] = 1000000;
            foreach (long published in new long[] { 0, 600000, 900000, 1000000 })
            {
                var sync = Profile(now, history + published, Bucket(old, history), Bucket(today, published));
                Assert(sync.Combine(machine, now).All == history + 1000000, "staged publication " + published);
            }
            var ahead = Profile(now, history + 1000000, Bucket(old, history), Bucket(today, 1000000));
            machine.UtcDays[today] = 600000;
            Assert(ahead.Combine(machine, now).All == history + 1000000, "server leads local");
            ahead.Save(dir);
            machine.UtcDays[today] = 1000000;
            Assert(AccountUsage.Load(dir).Combine(machine, now).All == history + 1000000,
                "local backfill from 600k to 1M never becomes 1.4M on restart");
            machine.UtcDays[today] += 200000;
            Assert(ahead.Combine(machine, now).All == history + 1200000, "local passes server, count only excess");
            var late = Profile(now.AddDays(1), history + 600000, Bucket(old, history), Bucket(today, 600000));
            Assert(late.Combine(machine, now.AddDays(1)).All == history + 1200000,
                "first partial publication on the next day stays provisional");

            string legacy = Directory.CreateDirectory(Path.Combine(Fixture, "v1")).FullName;
            File.WriteAllText(Path.Combine(legacy, "account-v1.json"),
                "{\"Lifetime\":6001000000,\"LastTokens\":1000000,\"CheckedUtc\":" + now.Ticks +
                ",\"Extra\":400000,\"Through\":\"2024-03-08\",\"Open\":true}");
            machine.UtcDays[today] = 1000000;
            machine.UtcDays[second] = 1234;
            Assert(AccountUsage.Load(legacy).Combine(machine, now).All == history + 1000000,
                "old cache carries neither the obsolete adjustment nor unverified prior days");
            var missing = Profile(now, history + 1000000, Bucket(old, history), Bucket(today, 1000000));
            Assert(missing.Combine(machine, now).All == history + 1001234,
                "complete daily ledger treats a missing date as zero");
            var incomplete = Profile(now, history + 1000000, Bucket(today, 1000000));
            var uncertain = incomplete.Combine(machine, now);
            Assert(uncertain.All == history + 1000000 && uncertain.Estimated,
                "an unknown past day in a truncated ledger is not added twice");
            var empty = Profile(now, 0, Bucket(today, 0));
            Assert(empty.Combine(machine, now).All == 1001234, "empty account history includes recent local days");
            Assert(AccountUsage.Parse(new AccountUsage.Response(), now) == null &&
                Profile(now, 20, Bucket(second, 21)) == null && Profile(now, 120, Bucket("2024-03-09", 1)) == null &&
                Profile(now, 120, Bucket(first, 1), Bucket(first, 1)) == null &&
                Profile(now, 120, Bucket(second, -1)) == null && Profile(now, 120) == null,
                "reject unavailable, inconsistent or duplicated data");

            // Vary all six daily inputs independently. Compute the reference by
            // summing maxima directly rather than reproducing the production delta.
            long[] options = { 0, 60, 100 };
            string[] keys = { first, second, today };
            for (int test = 0; test < 729; test++)
            {
                int n = test;
                var days = new AccountUsage.Bucket[4];
                days[3] = Bucket(old, history);
                long expected = history, official = history;
                for (int d = 0; d < keys.Length; d++)
                {
                    long cloud = options[n % 3], onDisk = options[(n / 3) % 3];
                    n /= 9;
                    days[d] = Bucket(keys[d], cloud);
                    local.UtcDays[keys[d]] = onDisk;
                    official += cloud;
                    expected += Math.Max(onDisk, cloud);
                }
                var profile = Profile(now, official, days);
                var actual = profile.Combine(local, now);
                Assert(actual.All == expected && profile.Combine(actual, now).All == expected,
                    "three-day independent comparison " + test);
            }
            Console.WriteLine("Checked 729 three-day combinations, including repeated refresh.");
        }

        private static void DelayedAccount()
        {
            DateTime day = new DateTime(2024, 12, 29, 10, 0, 0, DateTimeKind.Utc);
            const string initial = "2024-12-28", late = "2024-12-29", later = "2025-01-02";
            string dir = Path.Combine(Fixture, "delayed");
            var local = new Totals { Today = 100, All = 100 };
            local.UtcDays[late] = 100;
            var account = Profile(day, 1000, Bucket(initial, 1000));
            Assert(account.Combine(local, day).All == 1100 && account.Dirty, "first provisional display");
            account.Save(dir);
            Assert(!account.Dirty, "persist display floor and unsettled dates");
            local.Today = 0;
            for (int i = 1; i <= 6; i++)
            {
                DateTime now = day.AddDays(i);
                account = AccountUsage.Load(dir);
                if (i == 4) local.UtcDays[later] = 20;
                var view = account.Combine(local, now);
                Assert(view.All == (i < 4 ? 1100 : 1120) && view.Today == 0 && view.Estimated,
                    "offline and restart day " + i);
                Assert(account.Dirty == (i == 4), "only new data requires saving on day " + i);
                if (account.Dirty) account.Save(dir);
            }
            var check = day.AddDays(7);
            // Publish a newer day out of order. The skipped date must survive
            // even if its log has been moved, deleted or temporarily locked.
            local.UtcDays.Remove(late);
            var newer = Profile(check, 1020, Bucket(initial, 1000), Bucket(later, 20));
            newer.ContinueFrom(account);
            Assert(newer.Combine(local, check).All == 1120 && newer.Pending.Count == 1 &&
                newer.Pending[late] == 100, "newer date does not close a gap");
            newer.Save(dir);
            foreach (long amount in new long[] { 40, 40, 65, 99, 100, 100, 120 })
            {
                var refresh = Profile(check, 1020 + amount, Bucket(initial, 1000),
                    Bucket(late, amount), Bucket(later, 20));
                refresh.ContinueFrom(AccountUsage.Load(dir));
                long expected = 1020 + Math.Max(100, amount);
                var display = refresh.Combine(local, check);
                Assert(display.All == expected && display.Estimated == (amount < 100) &&
                    refresh.Pending.ContainsKey(late) == (amount < 100),
                    "old date partial publication " + amount);
                refresh.Save(dir);
                Assert(AccountUsage.Load(dir).Combine(local, check).All == expected,
                    "no repeated additions after restart " + amount);
            }
            var correction = Profile(check, 1100, Bucket(initial, 1000), Bucket(late, 80), Bucket(later, 20));
            correction.ContinueFrom(AccountUsage.Load(dir));
            var frozen = correction.Combine(local, check);
            Assert(frozen.All == 1140 && frozen.Estimated, "a downward correction cannot reduce the display");
            correction.Save(dir);
            Assert(AccountUsage.Load(dir).Combine(local, check).All == 1140, "floor survives restart");
            var recovered = Profile(check, 1160, Bucket(initial, 1000), Bucket(late, 140), Bucket(later, 20));
            recovered.ContinueFrom(AccountUsage.Load(dir));
            Assert(recovered.Combine(local, check).All == 1160 && !recovered.Combine(local, check).Estimated,
                "official catch-up replaces the floor without adding it");

            // First run after a long absence: the last official date itself is
            // more than three days old, and the device has several later logs.
            local.UtcDays[late] = 100;
            var old = Profile(check, 1000, Bucket(initial, 1000));
            Assert(old.Combine(local, check).All == 1120, "long gap before the first lookup");
            var truncated = Profile(check, 1060, Bucket(later, 20));
            truncated.ContinueFrom(old);
            Assert(truncated.Combine(local, check).All == 1120 && truncated.Pending[late] == 100,
                "incomplete ledger keeps pending amounts without adding unverified dates");
            var restored = Profile(check, 1120, Bucket(initial, 1000), Bucket(late, 100), Bucket(later, 20));
            restored.ContinueFrom(truncated);
            Assert(restored.Combine(local, check).All == 1120 && restored.Pending.Count == 0,
                "complete ledger after incomplete reply");
            Console.WriteLine("Checked 6 offline days, out-of-order and partial catch-up, correction and restarts.");
        }

        // Measure the rendered strokes. Equal font sizes can still give different baselines.
        private static Rectangle Ink(Bitmap image, int dpi, int row, int left, int right)
        {
            int start = CodexWindow.Scale(left, dpi), end = CodexWindow.Scale(right, dpi);
            int first = CodexWindow.Scale(13 + 20 * row, dpi), last = CodexWindow.Scale(33 + 20 * row, dpi);
            int top = last, bottom = first, edge = start;
            for (int y = first; y < last; y++)
                for (int x = start; x < end; x++)
                    if (image.GetPixel(x, y).R >= 115)
                    {
                        top = Math.Min(top, y);
                        bottom = Math.Max(bottom, y + 1);
                        edge = Math.Max(edge, x + 1);
                    }
            if (bottom <= top) throw new Exception("Missing visible text at " + dpi + " dpi");
            return Rectangle.FromLTRB(start, top, edge, bottom);
        }

        private static void Typography(int dpi)
        {
            // Keep commas out of the digit measurement. Their tails extend below the baseline.
            using (var bmp = Card.Draw(new Totals { Today = 999, All = 999, OutputRate = 99.9 }, dpi, false))
            {
                for (int row = 0; row < 3; row++)
                {
                    Rectangle label = Ink(bmp, dpi, row, 16, 48);
                    Rectangle digits = row == 2 ? Ink(bmp, dpi, row, 103, 133) : Ink(bmp, dpi, row, 111, 145);
                    // Compare "tok" with "tok" without the slash's descender.
                    Rectangle unit = row == 2 ? Ink(bmp, dpi, row, 133, 156) : Ink(bmp, dpi, row, 145, 171);
                    double middle = (label.Top + label.Bottom) / 2d;
                    Assert(Math.Abs((digits.Top + digits.Bottom) / 2d - middle) <= 1 &&
                           Math.Abs((unit.Top + unit.Bottom) / 2d - middle) <= 1,
                           "label, counter and unit centers within one pixel at " + dpi + " dpi");
                    Assert(Math.Abs(digits.Height - CodexWindow.Scale(10, dpi)) <= 1 &&
                           Math.Abs(unit.Height - digits.Height) <= 1,
                           "counter and unit keep their visible size at " + dpi + " dpi");
                    if (dpi == 144)
                        Assert(label.Height == 19 && digits.Height == 14 && unit.Height == 15 &&
                               (digits.Top + digits.Bottom) / 2d - middle == .5,
                               "match the measured quota tooltip at 150% scaling");
                }
            }
        }

        private static void Layout(Totals totals)
        {
            foreach (int dpi in new [] {96, 108, 120, 128, 132, 144, 152, 168, 180, 192, 216, 240, 288})
            foreach (bool estimate in new [] { false, true })
            foreach (double speed in new [] { 0, 48.6, 102.3 })
            {
                var example = new Totals { Today = 123456789, All = 6789012345, Estimated = estimate, OutputRate = speed };
                using (var bmp = Card.Draw(example, dpi, false))
                {
                    int end = (int)Math.Round(bmp.Width * 96d / dpi) - 15;
                    int right = Ink(bmp, dpi, 0, end - 9, end).Right;
                    Assert(right == Ink(bmp, dpi, 1, end - 9, end).Right &&
                           right == Ink(bmp, dpi, 2, end - 9, end).Right,
                           "visible k/k/s edges agree at " + dpi + " dpi");
                }
            }
            foreach (int dpi in new [] {96, 120, 144, 192})
            {
                Typography(dpi);
                var work = new Rectangle(-1920, 0, 1920, 1080);
                int size = CodexWindow.Scale(36, dpi);
                var button = new Rectangle(-1910, work.Bottom-size-4, size, size);
                Rectangle placed = Card.Place(button, work, dpi, totals);
                Assert(work.Contains(placed), "fits on negative-coordinate screen");
                Assert(placed.Bottom <= button.Top - CodexWindow.Scale(31, dpi), "native tooltip clearance");
                using (var bmp = Card.Draw(totals, dpi, false))
                {
                    Assert(bmp.Size == placed.Size && bmp.GetPixel(0,0).A == 0, "alpha and dimensions");
                    if (dpi == 144) bmp.Save(Path.Combine(Artifacts, "hover-preview.png"), ImageFormat.Png);
                }
                var large = new Totals { Today = 12345678, All = 12345678901234L };
                using (var wide = Card.Draw(large, dpi, false))
                {
                    Assert(wide.Size == Card.Place(button, work, dpi, large).Size && wide.Width > placed.Width &&
                        wide.Height == placed.Height, "long totals expand horizontally at a fixed font size");
                }
            }
            Assert(UsageButton.IsName("用量") && !UsageButton.IsName("更新"), "nearby button excluded");
            IntPtr before = CodexWindow.Foreground();
            using (var card = new Popup(IntPtr.Zero))
            {
                Assert((GetWindowLong(card.Handle, -20) & Popup.Styles) == Popup.Styles, "click-through, no activation");
                var off = new Rectangle(SystemInformation.VirtualScreen.Left - 2000, 0, 800, 800);
                card.Present(Card.Place(new Rectangle(off.Left+300, 600, 54, 54), off, 144), 144, totals, false);
                Assert(IsWindowVisible(card.Handle) && !Screen.FromHandle(card.Handle).Bounds.IntersectsWith(off),
                    "layered card visible only outside displays");
                Assert(CodexWindow.Foreground() == before, "presentation does not change active window");
                card.Hide();
                Assert(!IsWindowVisible(card.Handle), "hide on leave");
            }
        }

        private static void Pump(Func<bool> until, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (!until() && sw.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(15); }
        }

        private static bool IsAbove(IntPtr popup, IntPtr desktop)
        {
            // GW_HWNDPREV walks toward the front of the z-order. A window can
            // have WS_VISIBLE set while being completely covered by the app.
            if (popup == IntPtr.Zero || !IsWindowVisible(popup)) return false;
            IntPtr window = desktop;
            for (int i = 0; i < 2048; i++)
            {
                window = GetWindow(window, 3);
                if (window == IntPtr.Zero) break;
                if (window == popup) return true;
            }
            return false;
        }

        private static void Startup()
        {
            Assert(Desktop.IsDesktopPath(@"C:\Package\app\Codex.exe") &&
                !Desktop.IsDesktopPath(@"C:\Package\app\Resources\codex.exe"), "desktop vs bundled CLI");
            using (var host = Process.GetCurrentProcess())
            {
                // Simulate the observed 145 s startup gap and much longer tray sessions.
                foreach (int delay in new [] { 0, 65000, 66000, 145000, 86400000 })
                {
                    int elapsed = 0;
                    Process result = Desktop.WaitForWindow(delegate(out bool running) {
                        running = true;
                        return elapsed >= delay ? host : null;
                    }, ms => { if (ms <= 0) throw new Exception("Busy loop"); elapsed += ms; });
                    Assert(result == host && elapsed >= delay && elapsed < delay + 2000,
                        "attach after " + delay + " ms, including immediate launch");
                }
            }
            foreach (int exit in new [] { 0, 2000, 145000 })
            {
                int elapsed = 0;
                Process result = Desktop.WaitForWindow(delegate(out bool running) {
                    if (elapsed > exit + 2000) throw new Exception("Waiting after desktop exit");
                    running = elapsed < exit;
                    return null;
                }, ms => elapsed += ms);
                Assert(result == null && elapsed < exit + 2000, "stop when desktop exits without a window");
            }
        }

        private static Process DelayedWindow()
        {
            // Hide only the handle returned to this test, never the user's actual window.
            var clock = Stopwatch.StartNew();
            int polls = 0;
            Process app = Desktop.WaitForWindow(delegate(out bool running) {
                if (clock.Elapsed.TotalSeconds > 90) throw new Exception("No visible desktop after test delay");
                bool hidden = clock.Elapsed.TotalSeconds < 70;
                if (hidden) polls++;
                return Desktop.FindWindow(p => hidden ? IntPtr.Zero : p.MainWindowHandle, out running);
            }, Thread.Sleep);
            Assert(app != null && polls > 0 && clock.Elapsed.TotalSeconds >= 70, "real desktop after 70 s hidden");
            Console.WriteLine("Attached after {0} ms, {1} background checks, desktop PID={2}",
                clock.ElapsedMilliseconds, polls, app.Id);
            return app;
        }

        private static void LiveWindow(bool delayed)
        {
            bool running;
            using (Process app = delayed ? DelayedWindow() : Desktop.Running(out running))
            {
                Assert(app != null, "desktop package");
                var h = app.MainWindowHandle;
                Assert(CodexWindow.IsCodex(h), "desktop identity");
                Rectangle area;
                int dpi;
                Assert(CodexWindow.TryBounds(h, out area, out dpi), "desktop bounds");
                var filter = new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "用量"),
                        new PropertyCondition(AutomationElement.NameProperty, "Usage")));
                AutomationElement button = null;
                Pump(delegate {
                    button = AutomationElement.FromHandle(h).FindFirst(TreeScope.Descendants, filter);
                    return button != null;
                }, 3500);
                Assert(button != null, "actual accessible usage button");
                var r = button.Current.BoundingRectangle;
                var center = new Point((int)(r.Left+r.Width/2), (int)(r.Top+r.Height/2));
                Assert(UsageButton.InSidebar(center, area, dpi), "button is in sidebar");
                Console.WriteLine("window={0} dpi={1} button={2} foreground={3}",area,dpi,r,CodexWindow.Foreground()==h);
                if (h != CodexWindow.Foreground()) throw new Exception("Desktop is not active. No focus change attempted.");
                Rectangle actual = UsageButton.Hit(h, center);
                Assert(actual.Contains(center), "real button hit testing");
                Console.WriteLine("card destination={0}",Card.Place(actual,Screen.FromRectangle(actual).WorkingArea,Card.ViewDpi(actual,dpi)));
                var point = center;
                var off = new Rectangle(SystemInformation.VirtualScreen.Left - 2000, 0, 800, 800);
                string dir = Path.Combine(Fixture, "verify");
                using (var overlay = new Hover(app, () => point, unused => off, dir))
                {
                    Pump(() => overlay.Loaded && overlay.Showing, 30000);
                    Assert(overlay.Loaded && overlay.Showing, "live center + off-screen hover show");
                    var account = AccountUsage.Load(dir);
                    Assert(account != null && overlay.Displayed.All >= account.Lifetime, "account baseline received");
                    var shown = overlay.Displayed;
                    DateTime currentDay = DateTime.UtcNow.Date;
                    long history = account.Lifetime, threeDays = 0;
                    for (int i = 0; i < 3; i++)
                    {
                        string key = currentDay.AddDays(-i).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                        long cloud, machine;
                        shown.UtcDays.TryGetValue(key, out machine);
                        bool known = account.Days.TryGetValue(key, out cloud) || String.CompareOrdinal(key, account.Through) > 0;
                        history -= cloud;
                        long counted = known ? Math.Max(cloud, machine) : cloud;
                        threeDays += counted;
                        Console.WriteLine("{0} official={1} local={2} counted={3}", key, cloud, machine, counted);
                    }
                    Assert(history + threeDays == shown.All, "live account history plus exactly three daily maxima");
                    Console.WriteLine("Official through {0}, lifetime={1}, local pending={2}, today={3}, combined={4}",
                        account.Through, account.Lifetime, shown.All - account.Lifetime, shown.Today, shown.All);
                    using (var capture = Card.Draw(shown, Card.ViewDpi(actual, dpi), false))
                        capture.Save(Path.Combine(Artifacts, "combined-preview.png"), ImageFormat.Png);
                    Assert(IsAbove(overlay.PopupHandle, h), "card must appear above the Codex window");
                    Assert(GetWindow(overlay.PopupHandle, 4) == h, "popup belongs to the foreground Codex window");
                    Assert((GetWindowLong(overlay.PopupHandle, -20) & 8) == 0, "no global topmost style");
                    point = new Point(center.X + (int)r.Width + 6, center.Y);
                    Pump(() => !overlay.Showing, 1000);
                    Assert(!overlay.Showing, "off-screen hover leave");
                    Pump(() => overlay.Showing, 700);
                    Assert(!overlay.Showing, "no card over update button");
                    point = center;
                    Pump(() => overlay.Showing, 3500);
                    Assert(overlay.Showing && IsAbove(overlay.PopupHandle, h), "second hover above Codex");
                    Assert(CodexWindow.Foreground() == h, "focus preserved");
                }
            }
        }

        private static void ExitCheck()
        {
            using (var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--short-child") {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }))
            using (var monitor = new Hover(p, () => Point.Empty, r => r, Path.Combine(Fixture, "verify")))
            {
                bool stopped = false;
                monitor.ThreadExit += delegate { stopped = true; };
                Pump(() => stopped, 3500);
                Assert(p.HasExited && stopped, "monitor follows host exit");
            }
        }

        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint command);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [STAThread]
        private static int Main(string[] args)
        {
            if (Array.IndexOf(args, "--short-child") >= 0) { Thread.Sleep(200); return 0; }
            try
            {
                Startup();
                Logs();
                Receipts();
                Speed();
                Reconciliation();
                DelayedAccount();
                Totals render = new Totals { All = 5999888777, Today = 7412982, OutputRate = 48.6 };
                if (Array.IndexOf(args, "--live-data") >= 0)
                {
                    var dir = Path.Combine(Fixture,"verify");
                    var sw = Stopwatch.StartNew();
                    var check = new SessionIndex(SessionIndex.DefaultHome(), dir);
                    render = check.Refresh(DateTime.Now);
                    Console.WriteLine("Read {0} files ({1} compressed), errors={2}, all={3}, today={4}, past={5}, time={6} ms",
                        render.Files, render.Compressed, render.Errors, render.All, render.Today, render.All-render.Today, sw.ElapsedMilliseconds);
                    Assert(render.Files > 0 && render.Errors == 0 && render.All >= render.Today && render.All > 0, "local cold scan");
                    Console.WriteLine("Latest local output: {0}", render.RateCaption());
                    var warm = new SessionIndex(SessionIndex.DefaultHome(), dir).Refresh(DateTime.Now);
                    Assert(warm.Errors == 0 && warm.All-warm.Today == render.All-render.Today, "warm and cold historical sums");
                }
                Layout(render);
                if (Array.IndexOf(args, "--live-window") >= 0)
                {
                    LiveWindow(Array.IndexOf(args, "--delayed-window") >= 0);
                    ExitCheck();
                }
                Console.WriteLine("PASS: {0} assertions", passed);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally
            {
                if (Directory.Exists(Fixture) && Path.GetDirectoryName(Fixture) == Path.GetTempPath().TrimEnd('\\') &&
                    Path.GetFileName(Fixture).StartsWith("cth-")) Directory.Delete(Fixture, true);
            }
        }
    }
}
