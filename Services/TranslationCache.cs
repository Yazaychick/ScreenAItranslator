using System.IO;
using System.Text.Json;

namespace ScreenTranslator.Services;

/// <summary>
/// Постоянный LRU-кэш переводов (до 12 000 фраз на диске в %LocalAppData%\ScreenTranslator\translation_cache.json):
/// - Загружается за ~5 мс при старте программы -> все знакомые меню, кнопки и списки переводятся за 0 мс даже после перезагрузки ПК!
/// - Тихо сохраняется в фоне через 1.5 сек после новых записей + при выходе из программы (0 задержки в работе).
/// </summary>
public sealed class TranslationCache : IDisposable
{
    private readonly int _capacity;
    private readonly string _diskPath;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, string Value)>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, string Value)> _lru = new();
    private readonly System.Threading.Timer _saveTimer;
    private bool _dirty;
    private bool _disposed;

    public TranslationCache(int capacity = 12000)
    {
        _capacity = capacity;
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ScreenTranslator");
        Directory.CreateDirectory(dir);
        _diskPath = Path.Combine(dir, "translation_cache.json");

        _saveTimer = new System.Threading.Timer(_ => FlushToDisk(), null, Timeout.Infinite, Timeout.Infinite);
        LoadFromDisk();
    }

    public int Count
    {
        get { lock (_lock) return _map.Count; }
    }

    public bool TryGet(string key, out string value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    public void Put(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                if (string.Equals(existing.Value.Value, value, StringComparison.Ordinal))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                    return;
                }
                _lru.Remove(existing);
                existing.Value = (key, value);
                _lru.AddFirst(existing);
                ScheduleSave();
                return;
            }

            if (_map.Count >= _capacity && _lru.Last is not null)
            {
                var last = _lru.Last;
                _map.Remove(last.Value.Key);
                _lru.RemoveLast();
            }

            var node = new LinkedListNode<(string, string)>((key, value));
            _lru.AddFirst(node);
            _map[key] = node;
            ScheduleSave();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _map.Clear();
            _lru.Clear();
            _dirty = true;
        }
        FlushToDisk();
    }

    private void ScheduleSave()
    {
        if (_disposed) return;
        _dirty = true;
        try { _saveTimer.Change(1500, Timeout.Infinite); } catch { }
    }

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_diskPath)) return;
            var json = File.ReadAllText(_diskPath);
            var items = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (items is null || items.Count == 0) return;

            lock (_lock)
            {
                foreach (var kv in items)
                {
                    if (_map.Count >= _capacity) break;
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                    var node = new LinkedListNode<(string, string)>((kv.Key, kv.Value));
                    _lru.AddLast(node);
                    _map[kv.Key] = node;
                }
            }
        }
        catch
        {
            // Битый файл кэша просто игнорируем
        }
    }

    public void FlushToDisk()
    {
        Dictionary<string, string>? snapshot = null;
        lock (_lock)
        {
            if (!_dirty) return;
            _dirty = false;
            snapshot = new Dictionary<string, string>(_map.Count, StringComparer.Ordinal);
            foreach (var pair in _lru)
                snapshot[pair.Key] = pair.Value;
        }

        try
        {
            var tmp = _diskPath + ".tmp";
            var json = JsonSerializer.Serialize(snapshot);
            File.WriteAllText(tmp, json);
            File.Move(tmp, _diskPath, overwrite: true);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _saveTimer.Dispose(); } catch { }
        FlushToDisk();
    }
}
