// MessagesStore.cs —— messages.json（站内信）；schema：{"version":1,"items":[{id,to,title,body,createdAt,readAt,from}]}。
// 上限：标题 100、正文 1000、每账号 50 条、全局 20000 条；时间 unix 秒，readAt=0 未读，读入按 createdAt 新→旧。
using System.Globalization;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class MessagesStore
{
    internal const int MaxTitleLength = 100;
    internal const int MaxBodyLength = 1000;
    internal const int MaxPerUser = 50;
    internal const int MaxTotal = 20000;

    private const string FileName = "messages.json";

    internal sealed class Message
    {
        public string Id { get; set; } = "";
        public string To { get; set; } = "";
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public long CreatedAt { get; set; }
        public long ReadAt { get; set; }
        public string From { get; set; } = "admin";
        internal bool Unread => ReadAt <= 0;
    }

    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public List<Message> Items { get; set; } = new();
    }

    private readonly IStore _store;
    private readonly ILog _log;
    private readonly object _gate = new();
    private List<Message> _items = new();
    private bool _loaded;

    internal MessagesStore(IStore store, ILog log)
    {
        _store = store;
        _log = log;
    }

    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var text = AdminCommon.StoreRead(_store, FileName);
                if (string.IsNullOrWhiteSpace(text)) return;
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var id = AdminCommon.GetString(el, "id").Trim();
                    if (id.Length == 0 || id.Length > 64 || !seen.Add(id)) continue;
                    var to = AdminCommon.GetString(el, "to").Trim();
                    if (to.Length == 0 || to.Length > 64) continue;
                    var title = AdminCommon.Clip(Clean(AdminCommon.GetString(el, "title"), false).Trim(), MaxTitleLength);
                    if (title.Length == 0) continue;
                    var body = AdminCommon.Clip(Clean(AdminCommon.GetString(el, "body"), true).Trim(), MaxBodyLength);
                    var createdAt = ReadLong(el, "createdAt");
                    var readAt = ReadLong(el, "readAt");
                    if (readAt < 0) readAt = 0;
                    _items.Add(new Message { Id = id, To = to, Title = title, Body = body, CreatedAt = createdAt, ReadAt = readAt, From = "admin" });
                }
                SortDescending(_items);
                var kept = new List<Message>(Math.Min(_items.Count, MaxTotal));
                var perUser = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var m in _items)
                {
                    if (kept.Count >= MaxTotal) break;
                    var count = perUser.TryGetValue(m.To, out var c) ? c : 0;
                    if (count >= MaxPerUser) continue;
                    perUser[m.To] = count + 1;
                    kept.Add(m);
                }
                _items = kept;
            }
            catch (Exception ex)
            {
                _log?.Error("messages.json 读取失败（按空列表处理）: " + ex.Message);
                _items = new List<Message>();
            }
        }
    }

    private bool SaveLocked(out string error)
    {
        error = "";
        try
        {
            SortDescending(_items);
            var json = AdminCommon.ToJson(new FileModel { Version = 1, Items = _items });
            if (!AdminCommon.StoreWrite(_store, FileName, json))
            {
                error = "写入 messages.json 失败";
                _log?.Error(error);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _log?.Error("写入 messages.json 失败: " + ex.Message);
            return false;
        }
    }

    internal List<Message> Snapshot()
    {
        EnsureLoaded();
        lock (_gate) return new List<Message>(_items);
    }

    internal (int Sent, int Skipped, string FailCode, string FailMessage) Send(string[] targets, string title, string body, long now)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var next = new List<Message>(_items);
            var perUser = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var m in next) perUser[m.To] = perUser.TryGetValue(m.To, out var c) ? c + 1 : 1;
            var sent = 0;
            var skipped = 0;
            foreach (var to in targets)
            {
                var count = perUser.TryGetValue(to, out var existing) ? existing : 0;
                if (count >= MaxPerUser) { skipped++; continue; }
                if (next.Count >= MaxTotal) break;
                next.Add(new Message { Id = NewId(), To = to, Title = title, Body = body, CreatedAt = now, ReadAt = 0, From = "admin" });
                perUser[to] = count + 1;
                sent++;
            }
            if (sent == 0)
            {
                var msg = targets.Length == 1
                    ? "该账号站内信已达上限 " + MaxPerUser + " 条，请先删除旧消息"
                    : "所有收件人的站内信都已达上限，未发送任何一条";
                return (0, skipped, "LIMIT_REACHED", msg);
            }
            var backup = _items;
            _items = next;
            if (!SaveLocked(out var err))
            {
                _items = backup;
                return (0, skipped, "STORE_FAILED", "站内信写入失败: " + err);
            }
            return (sent, skipped, "", "");
        }
    }

    internal (bool Deleted, bool NotFound, string FailMessage) Delete(string id)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var next = _items.Where(m => !string.Equals(m.Id, id, StringComparison.Ordinal)).ToList();
            if (next.Count == _items.Count) return (false, true, "");
            var backup = _items;
            _items = next;
            if (!SaveLocked(out var err)) { _items = backup; return (false, false, "站内信写入失败: " + err); }
            return (true, false, "");
        }
    }

    internal (int Marked, bool NotFound, string FailMessage) MarkRead(string username, string id, bool markAll, long now)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var next = new List<Message>(_items);
            var marked = 0;
            var notFound = false;
            if (markAll)
            {
                for (var i = 0; i < next.Count; i++)
                {
                    var m = next[i];
                    if (!m.Unread) continue;
                    if (!string.Equals(m.To, username, StringComparison.Ordinal)) continue;
                    next[i] = CloneWithReadAt(m, now);
                    marked++;
                }
            }
            else
            {
                var index = next.FindIndex(m => string.Equals(m.Id, id, StringComparison.Ordinal) && string.Equals(m.To, username, StringComparison.Ordinal));
                if (index < 0) notFound = true;
                else if (next[index].Unread) { next[index] = CloneWithReadAt(next[index], now); marked = 1; }
            }
            if (marked > 0)
            {
                var backup = _items;
                _items = next;
                if (!SaveLocked(out var err)) { _items = backup; return (0, false, "站内信写入失败: " + err); }
            }
            return (marked, notFound, "");
        }
    }

    private static Message CloneWithReadAt(Message m, long readAt) => new()
    {
        Id = m.Id, To = m.To, Title = m.Title, Body = m.Body, CreatedAt = m.CreatedAt, ReadAt = readAt, From = m.From,
    };

    private static string NewId() => "m" + Guid.NewGuid().ToString("N").Substring(0, 12);

    private static void SortDescending(List<Message> list) =>
        list.Sort((a, b) =>
        {
            var byTime = b.CreatedAt.CompareTo(a.CreatedAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(b.Id, a.Id);
        });

    private static long ReadLong(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    /// <summary>纯文本化：\r 丢弃；\n 保留（正文）或换空格（标题）；\t 换空格；其余控制字符与 Format 类字符剥离。</summary>
    internal static string Clean(string raw, bool keepNewlines)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '\r') continue;
            if (ch == '\n') { sb.Append(keepNewlines ? '\n' : ' '); continue; }
            if (ch == '\t') { sb.Append(' '); continue; }
            if (char.IsControl(ch)) continue;
            if (char.GetUnicodeCategory(ch) == UnicodeCategory.Format) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
