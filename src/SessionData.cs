// Based on taozicell/codex-usage-overlay's RolloutReader. See LICENSE.
using System;
using System.IO;
using System.Text;
using System.Globalization;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CodexUsageOverlay
{
    internal sealed class Totals
    {
        internal long Today, All;
        internal int Files, Changed, Compressed, Errors;
        internal DateTime Date;
        internal bool Estimated;
        internal readonly Dictionary<string, long> UtcDays = new Dictionary<string, long>();

        internal Totals WithTotal(long count, bool estimated)
        {
            var view = (Totals)MemberwiseClone();
            view.All = count;
            view.Estimated = estimated;
            return view;
        }

        internal string Caption(bool today)
        {
            return (Errors > 0 || !today && Estimated ? "≈ " : "") +
                (today ? Today : All).ToString("N0", CultureInfo.InvariantCulture);
        }
    }

    // Cache numeric counters and file checks only. No raw JSON, prompts, titles or per-turn history.
    internal sealed class Counter
    {
        public long Length, Modified, Offset, Tail, Last, Total, Day, Daily, Pending, LastReceipt;
        public Dictionary<string, long> UtcDays = new Dictionary<string, long>();
        public bool Packed;
        internal Counter Copy()
        {
            var copy = (Counter)MemberwiseClone();
            copy.UtcDays = new Dictionary<string, long>(UtcDays);
            return copy;
        }

        private void Record(DateTimeOffset stamp, long added)
        {
            if (added <= 0) return;
            Total = checked(Total + added);
            long day = stamp.LocalDateTime.Date.Ticks;
            if (day > Day) { Day = day; Daily = 0; }
            if (day == Day) Daily = checked(Daily + added);
            string key = stamp.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            long amount;
            UtcDays.TryGetValue(key, out amount);
            UtcDays[key] = checked(amount + added);
        }

        // A receipt is available before the ordinary token_count snapshot. Compaction
        // has its own receipt but never advances the ordinary cumulative counter.
        internal void Receipt(DateTimeOffset stamp, long amount, long? threadTotal)
        {
            if (amount <= 0 || threadTotal > 0 && threadTotal == LastReceipt) return;
            LastReceipt = threadTotal ?? 0;
            Record(stamp, amount);
            Pending = checked(Pending + amount);
        }

        internal void Add(DateTimeOffset stamp, long cumulative, long? last)
        {
            // A fork or a rotated log can start with a balance inherited from another file.
            // Identical snapshots get emitted repeatedly, occasionally after midnight.
            if (cumulative <= 0 || cumulative == Last) return;
            long added = Last == 0 || cumulative < Last
                ? Math.Min(cumulative, last ?? cumulative)
                : cumulative - Last;
            Last = cumulative;
            Record(stamp, added - Pending);
            Pending = 0;
        }
    }

    internal sealed class RolloutReader
    {
        private readonly byte[] buffer = new byte[256 * 1024];
        private readonly byte[] prefix = new byte[64 * 1024];
        private readonly byte[] tail = new byte[128];
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private static readonly Regex Envelope = new Regex(
            @"^\uFEFF?\s*\{\s*""timestamp""\s*:\s*""[^""]+""\s*,\s*(?:""ordinal""\s*:\s*\d+\s*,\s*)?" +
            @"""type""\s*:\s*(?:""(token_usage_record|compacted)""\s*,|""event_msg""\s*,\s*""payload""\s*:\s*\{\s*""type""\s*:\s*""(token_count)""\s*[,}])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex ThreadId = new Regex(
            @"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private string owner, kind;
        private int used;
        private bool skip;
        private long position;
        private Counter current;

        internal Counter Read(FileInfo file, bool packed, Counter previous)
        {
            current = new Counter();
            owner = ThreadId.Match(file.Name).Value;
            kind = null;
            used = 0;
            skip = false;
            position = 0;
            long length = file.Length;
            if (packed)
            {
                ZstdRollout.Read(file.FullName, buffer, Consume);
                if (used != 0) ParseEvent();
            }
            else
            {
                using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, buffer.Length, FileOptions.SequentialScan))
                {
                    if (previous != null && !previous.Packed && previous.Length < length &&
                        previous.Offset > 0 && previous.Offset <= previous.Length &&
                        Fingerprint(stream, previous.Offset) == previous.Tail)
                    {
                        current = previous.Copy();
                        position = previous.Offset;
                    }
                    stream.Position = position;
                    while (position < length)
                    {
                        int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length - position));
                        if (read == 0) throw new IOException("会话日志正在替换。");
                        Consume(read);
                    }
                    // A line being written at EOF will be re-read once it has a newline.
                    current.Tail = Fingerprint(stream, current.Offset);
                }
            }
            current.Modified = file.LastWriteTimeUtc.Ticks;
            current.Length = length;
            current.Packed = packed;
            return current;
        }

        private long Fingerprint(FileStream stream, long offset)
        {
            int size = (int)Math.Min(offset, tail.Length);
            stream.Position = offset - size;
            if (stream.Read(tail, 0, size) != size) throw new IOException("会话日志已被替换。");
            long hash = 17;
            for (int i = 0; i < size; ++i) hash = unchecked(hash * 31 + tail[i]);
            return hash;
        }

        private void Consume(int count)
        {
            int start = 0;
            while (start < count)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                int stop = end < 0 ? count : end;
                // Keep just the envelope unless it is a token counter.
                int part = start;
                while (!skip && part < stop && used < prefix.Length)
                {
                    int cap = used < 256 ? 256 : prefix.Length;
                    int take = Math.Min(cap - used, stop - part);
                    Buffer.BlockCopy(buffer, part, prefix, used, take);
                    used += take;
                    part += take;
                    if (used == 256) skip = !IsCounter() || kind == "compacted";
                }
                if (end < 0) break;
                if (!skip) ParseEvent();
                else if (kind == "compacted") current.Pending = 0;
                skip = false;
                kind = null;
                used = 0;
                current.Offset = position + end + 1;
                start = end + 1;
            }
            position += count;
        }

        private bool IsCounter()
        {
            if (kind != null) return true;
            if (used < 50) return false;
            // Avoid decoding the text of unrelated events.
            int limit = Math.Min(used, 256);
            for (int i = 0; i <= limit - 11; ++i)
                if (prefix[i] == '"' && ((prefix[i+1] == 't' && prefix[i+2] == 'o' && prefix[i+6] == '_') ||
                    (prefix[i+1] == 'c' && prefix[i+2] == 'o' && prefix[i+10] == '"')))
                {
                    var match = Envelope.Match(Encoding.UTF8.GetString(prefix, 0, limit));
                    if (!match.Success) return false;
                    kind = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                    return true;
                }
            return false;
        }

        private void ParseEvent()
        {
            if (!IsCounter()) return;
            if (kind == "compacted") { current.Pending = 0; return; }
            string text = Encoding.UTF8.GetString(prefix, 0, used).TrimStart('\uFEFF');
            Dictionary<string, object> item;
            try { item = json.DeserializeObject(text) as Dictionary<string, object>; }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            var payload = Map(item, "payload");
            DateTimeOffset stamp;
            if (!DateTimeOffset.TryParse(Field(item, "timestamp") as string, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out stamp)) return;
            if (kind == "token_usage_record")
            {
                string thread = Field(payload, "thread_id") as string;
                if (!String.IsNullOrEmpty(thread) && owner.Length != 0 &&
                    !String.Equals(thread, owner, StringComparison.OrdinalIgnoreCase)) return;
                current.Receipt(stamp, Value(Map(payload, "usage")) ?? 0, Value(Map(payload, "thread_token_usage")));
                return;
            }
            var info = Map(payload, "info");
            long? total = Value(Map(info, "total_token_usage"));
            long? last = Value(Map(info, "last_token_usage"));
            if (total.HasValue) current.Add(stamp, total.Value, last);
        }

        private static long? Value(Dictionary<string, object> map)
        {
            object v = Field(map, "total_tokens");
            if (v is int && (int)v >= 0) return (int)v;
            if (v is long && (long)v >= 0) return (long)v;
            return null;
        }

        private static Dictionary<string, object> Map(Dictionary<string, object> map, string key)
        {
            return Field(map, key) as Dictionary<string, object>;
        }
        private static object Field(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }
    }

    internal sealed class SessionIndex
    {
        private readonly string root, cachePath;
        private readonly RolloutReader reader = new RolloutReader();
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        private Dictionary<string, Counter> cache = new Dictionary<string, Counter>();
        internal static string DataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTokenHover"); }
        }

        internal static string DefaultHome()
        {
            string configured = Environment.GetEnvironmentVariable("CODEX_HOME");
            return !String.IsNullOrWhiteSpace(configured) ? configured :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        internal SessionIndex(string home, string local)
        {
            root = Path.GetFullPath(home);
            string zone = TimeZoneInfo.Local.BaseUtcOffset.Ticks.ToString(CultureInfo.InvariantCulture);
            cachePath = Path.Combine(local, "totals-v2-" + zone + ".json");
            try
            {
                if (File.Exists(cachePath))
                    cache = json.Deserialize<Dictionary<string, Counter>>(File.ReadAllText(cachePath))
                        ?? new Dictionary<string, Counter>();
            }
            catch (Exception) { cache = new Dictionary<string, Counter>(); } // Cache is disposable.
        }

        internal Totals Refresh(DateTime now)
        {
            var totals = new Totals { Date = now.Date };
            var files = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in new [] { "sessions", "archived_sessions" })
            {
                var folder = new DirectoryInfo(Path.Combine(root, dir));
                if (!folder.Exists) continue;
                foreach (FileInfo f in folder.EnumerateFiles("rollout-*.jsonl*", SearchOption.AllDirectories))
                {
                    string name = f.Name;
                    bool packed = name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase);
                    if (packed) name = name.Substring(0, name.Length - 4);
                    if (!name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || name.Length < 42) continue;
                    Guid id;
                    // Rotated segments have a second UUID. Moving or compressing a log keeps its ID.
                    if (!Guid.TryParseExact(name.Substring(name.Length - 42, 36), "D", out id)) continue;
                    string key = id.ToString("N");
                    FileInfo old;
                    if (!files.TryGetValue(key, out old) || old.Extension == ".zst" && !packed ||
                        old.Extension == f.Extension && f.LastWriteTimeUtc > old.LastWriteTimeUtc) files[key] = f;
                }
            }
            if (files.Count == 0 && cache.Count > 0) throw new IOException("未找到本地日志。");
            var updated = new Dictionary<string, Counter>();
            foreach (var pair in files)
            {
                FileInfo file = pair.Value;
                bool packed = file.Extension.Equals(".zst", StringComparison.OrdinalIgnoreCase);
                if (packed) totals.Compressed++;
                Counter c;
                cache.TryGetValue(pair.Key, out c);
                try
                {
                    if (c == null || c.Length != file.Length || c.Modified != file.LastWriteTimeUtc.Ticks ||
                        c.Packed != packed)
                    {
                        c = reader.Read(file, packed, c);
                        totals.Changed++;
                    }
                }
                catch (IOException) { totals.Errors++; }
                catch (UnauthorizedAccessException) { totals.Errors++; }
                if (c == null) continue;
                updated[pair.Key] = c;
                totals.All = checked(totals.All + c.Total);
                if (c.Day == now.Date.Ticks) totals.Today = checked(totals.Today + c.Daily);
                foreach (var entry in c.UtcDays)
                {
                    long prior;
                    totals.UtcDays.TryGetValue(entry.Key, out prior);
                    totals.UtcDays[entry.Key] = checked(prior + entry.Value);
                }
                totals.Files++;
            }
            bool dirty = totals.Changed > 0 || cache.Count != updated.Count;
            cache = updated;
            if (dirty)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
                    string temp = cachePath + ".tmp";
                    File.WriteAllText(temp, json.Serialize(cache));
                    if (File.Exists(cachePath)) File.Replace(temp, cachePath, null);
                    else File.Move(temp, cachePath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return totals;
        }
    }
}
