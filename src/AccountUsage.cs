using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexUsageOverlay
{
    // The account date has no time of day. Keep the machine's calendar for the
    // "today" row and reconcile whole UTC days separately for the lifetime row.
    internal sealed class AccountUsage
    {
        private const int WindowDays = 3;
        private const string CacheName = "account-v3.json";
        public long Lifetime, CheckedUtc, HighWater;
        public string Through;
        public Dictionary<string, long> Days;
        // Values are whole local day totals, never a delta to be added again.
        public Dictionary<string, long> Pending = new Dictionary<string, long>();
        internal bool Dirty;
        private Dictionary<string, long> older;
        private bool complete;

        private static string DayKey(DateTime day)
        {
            return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        internal sealed class Summary { public long? lifetimeTokens { get; set; } }
        internal sealed class Bucket
        {
            public string startDate { get; set; }
            public long? tokens { get; set; }
        }
        internal sealed class Response
        {
            public Summary summary { get; set; }
            public Bucket[] dailyUsageBuckets { get; set; }
        }

        private static bool Day(string key, out DateTime date)
        {
            return DateTime.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date);
        }

        internal static AccountUsage Parse(Response result, DateTime utc)
        {
            if (result == null || result.summary == null || !result.summary.lifetimeTokens.HasValue ||
                result.summary.lifetimeTokens < 0 || result.dailyUsageBuckets == null) return null;
            var snapshot = new AccountUsage {
                Lifetime = result.summary.lifetimeTokens.Value, CheckedUtc = utc.Ticks,
                Days = new Dictionary<string, long>(), older = new Dictionary<string, long>(), Dirty = true
            };
            DateTime first = utc.Date.AddDays(1 - WindowDays);
            var dates = new HashSet<string>();
            long remaining = snapshot.Lifetime;
            foreach (var bucket in result.dailyUsageBuckets)
            {
                DateTime date;
                if (bucket == null || !Day(bucket.startDate, out date) || !dates.Add(bucket.startDate) ||
                    !bucket.tokens.HasValue || bucket.tokens < 0 || bucket.tokens > remaining) return null;
                if (date > utc.Date)
                {
                    if (bucket.tokens != 0) return null;
                    continue;
                }
                remaining -= bucket.tokens.Value;
                if (date >= first) snapshot.Days.Add(bucket.startDate, bucket.tokens.Value);
                else snapshot.older.Add(bucket.startDate, bucket.tokens.Value);
                if (bucket.tokens > 0 && String.CompareOrdinal(bucket.startDate, snapshot.Through) > 0)
                    snapshot.Through = bucket.startDate;
            }
            if (snapshot.Through == null && snapshot.Lifetime != 0) return null;
            // A complete ledger proves omitted dates are zero. With an incomplete
            // ledger, do not add a missing past day that may already be in Lifetime.
            snapshot.complete = remaining == 0;
            if (snapshot.complete)
                for (int i = 0; i < WindowDays; i++)
                {
                    string key = DayKey(utc.Date.AddDays(-i));
                    if (!snapshot.Days.ContainsKey(key)) snapshot.Days.Add(key, 0);
                }
            return snapshot;
        }

        // Consult older buckets only for dates that were still pending at the
        // previous sync. An unrelated day's publication cannot settle a gap.
        internal void ContinueFrom(AccountUsage previous)
        {
            if (previous == null) return;
            HighWater = previous.HighWater;
            foreach (var entry in previous.Pending)
            {
                long official;
                bool recent = Days.TryGetValue(entry.Key, out official);
                bool known = recent || (older != null && older.TryGetValue(entry.Key, out official)) || complete;
                if (known && official >= entry.Value) continue;
                if (!recent && known) Days[entry.Key] = official;
                Pending[entry.Key] = entry.Value;
            }
            older = null;
            Dirty = true;
        }

        internal Totals Combine(Totals local, DateTime utc)
        {
            // Include the original three-day window while offline, plus all
            // later days, even when the app hasn't run in more than three days.
            string end = DayKey(utc.Date);
            string first = DayKey(new DateTime(CheckedUtc, DateTimeKind.Utc).Date.AddDays(1 - WindowDays));
            bool uncertain = false;
            foreach (var entry in local.UtcDays)
            {
                string key = entry.Key;
                if (String.CompareOrdinal(key, end) > 0) continue;
                bool unpublished = Through != null && String.CompareOrdinal(key, Through) > 0;
                if (String.CompareOrdinal(key, first) < 0 && !unpublished && !Pending.ContainsKey(key)) continue;
                long official, held;
                if (!Days.TryGetValue(key, out official) && String.CompareOrdinal(key, Through) <= 0)
                {
                    uncertain = true;
                    continue;
                }
                Pending.TryGetValue(key, out held);
                if (entry.Value <= Math.Max(official, held)) continue;
                Pending[key] = entry.Value;
                Dirty = true;
            }
            long total = Lifetime;
            foreach (var entry in Pending)
            {
                long official;
                if (!Days.TryGetValue(entry.Key, out official) && String.CompareOrdinal(entry.Key, Through) <= 0)
                {
                    // A truncated ledger may already include this date. Retain
                    // the local amount, but do not blindly add it to the account.
                    uncertain = true;
                    continue;
                }
                total = checked(total + Math.Max(0L, entry.Value - official));
            }
            // The previous display is a floor, not another source of usage.
            if (total > HighWater) { HighWater = total; Dirty = true; }
            return local.WithTotal(HighWater, uncertain || HighWater > Lifetime);
        }

        private sealed class OldCache
        {
            public long Lifetime { get; set; }
            public long CheckedUtc { get; set; }
            public long LastTokens { get; set; }
            public string Through { get; set; }
        }

        // For an offline upgrade, reuse the single known bucket from v1. Never
        // import its computed adjustment, even if the previous run saved one.
        internal static AccountUsage Load(string dir)
        {
            try
            {
                string path = Path.Combine(dir, CacheName);
                var json = new JavaScriptSerializer();
                if (!File.Exists(path)) path = Path.Combine(dir, "account-v2.json");
                if (!File.Exists(path))
                {
                    string legacy = Path.Combine(dir, "account-v1.json");
                    if (!File.Exists(legacy)) return null;
                    var old = json.Deserialize<OldCache>(File.ReadAllText(legacy));
                    if (old == null || old.LastTokens <= 0 || old.CheckedUtc > DateTime.UtcNow.Ticks) return null;
                    return Parse(new Response {
                        summary = new Summary { lifetimeTokens = old.Lifetime },
                        dailyUsageBuckets = new [] { new Bucket { startDate = old.Through, tokens = old.LastTokens } }
                    }, new DateTime(old.CheckedUtc, DateTimeKind.Utc));
                }
                var saved = json.Deserialize<AccountUsage>(File.ReadAllText(path));
                if (saved == null || saved.Days == null || saved.Pending == null || saved.HighWater < 0 ||
                    saved.CheckedUtc <= 0 || saved.CheckedUtc > DateTime.UtcNow.Ticks || saved.Lifetime < 0)
                    return null;
                DateTime end = new DateTime(saved.CheckedUtc, DateTimeKind.Utc).Date;
                DateTime first = end.AddDays(1 - WindowDays), date;
                if (saved.Lifetime > 0 && (!Day(saved.Through, out date) || date > end)) return null;
                long remaining = saved.Lifetime;
                foreach (var pair in saved.Days)
                {
                    if (!Day(pair.Key, out date) || (date < first && !saved.Pending.ContainsKey(pair.Key)) || date > end ||
                        pair.Value < 0 || pair.Value > remaining) return null;
                    remaining -= pair.Value;
                }
                foreach (var pair in saved.Pending)
                    if (!Day(pair.Key, out date) || date > DateTime.UtcNow.Date || pair.Value <= 0) return null;
                return saved;
            }
            catch (Exception) { return null; } // Rebuild from the next successful account read.
        }

        internal void Save(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, CacheName);
                string temp = path + ".tmp";
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                Dirty = false;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static class AccountReader
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(18);

        private static Dictionary<string, object> Reply(Process server, int id, Stopwatch clock)
        {
            var json = new JavaScriptSerializer();
            while (clock.Elapsed < Timeout)
            {
                var line = server.StandardOutput.ReadLineAsync();
                int left = (int)(Timeout - clock.Elapsed).TotalMilliseconds;
                if (left <= 0 || !line.Wait(left)) throw new TimeoutException();
                if (line.Result == null) throw new EndOfStreamException();
                var message = json.Deserialize<Dictionary<string, object>>(line.Result);
                object number;
                if (!message.TryGetValue("id", out number) || !Equals(number, id) ||
                    message.ContainsKey("method")) continue;
                object result;
                if (!message.TryGetValue("result", out result)) throw new InvalidDataException();
                return result as Dictionary<string, object>;
            }
            throw new TimeoutException();
        }

        internal static AccountUsage Read(Process desktop)
        {
            // Resolve from the running package so upgrades don't pin a versioned path.
            if (!CodexWindow.IsPackage((uint)desktop.Id)) return null;
            string dir = Path.GetDirectoryName(desktop.MainModule.FileName);
            string binary = Path.Combine(dir, "resources", "codex.exe");
            if (!File.Exists(binary)) return null;
            var start = new ProcessStartInfo(binary, "app-server --listen stdio://") {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var server = Process.Start(start))
            {
                var clock = Stopwatch.StartNew();
                server.BeginErrorReadLine();
                try
                {
                    server.StandardInput.WriteLine(@"{""method"":""initialize"",""id"":1,""params"":{""clientInfo"":{""name"":""codex_token_hover"",""title"":""Codex Token Hover"",""version"":""1.0.0""},""capabilities"":{""experimentalApi"":true}}}");
                    Reply(server, 1, clock);
                    server.StandardInput.WriteLine(@"{""method"":""initialized"",""params"":{}}");
                    server.StandardInput.WriteLine(@"{""method"":""account/usage/read"",""id"":2}");
                    var result = new JavaScriptSerializer().ConvertToType<AccountUsage.Response>(Reply(server, 2, clock));
                    return AccountUsage.Parse(result, DateTime.UtcNow);
                }
                finally
                {
                    try { server.StandardInput.Close(); }
                    catch (IOException) { }
                    if (!server.WaitForExit(2500)) server.Kill();
                }
            }
        }
    }
}
