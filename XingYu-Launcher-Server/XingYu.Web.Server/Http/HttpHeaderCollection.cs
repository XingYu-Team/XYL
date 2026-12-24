// HttpHeaderCollection.cs —— 保持顺序与重复项的请求头集合（名字大小写不敏感）。
namespace XingYu.Web.Server.Http;

/// <summary>请求头集合：保存原始顺序与重复项；Get 按 ", " 合并重复值，GetAll 返回各原始值。</summary>
internal sealed class HttpHeaderCollection
{
    private readonly List<KeyValuePair<string, string>> _items = new();

    public int Count => _items.Count;
    public IReadOnlyList<KeyValuePair<string, string>> Items => _items;

    public void Add(string name, string value)
    {
        _items.Add(new KeyValuePair<string, string>(name, value));
    }

    public string Get(string name)
    {
        string found = null;
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = found is null ? _items[i].Value : found + ", " + _items[i].Value;
            }
        }
        return found ?? "";
    }

    public bool TryGet(string name, out string value)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = _items[i].Value;
                return true;
            }
        }
        value = "";
        return false;
    }

    public List<string> GetAll(string name)
    {
        var list = new List<string>();
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Key, name, StringComparison.OrdinalIgnoreCase)) list.Add(_items[i].Value);
        }
        return list;
    }

    public int CountOf(string name)
    {
        var n = 0;
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Key, name, StringComparison.OrdinalIgnoreCase)) n++;
        }
        return n;
    }

    public Dictionary<string, string> ToDictionary()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _items.Count; i++)
        {
            var name = _items[i].Key;
            var value = _items[i].Value;
            if (dict.TryGetValue(name, out var existing))
            {
                dict[name] = existing + ", " + value;
            }
            else
            {
                dict[name] = value;
            }
        }
        return dict;
    }
}
