namespace WxToastNotifier.Models;

/// <summary>统计已通过过滤的消息。调用方负责同步访问。</summary>
public sealed class MessageOverview
{
    private readonly Dictionary<string, OverviewEntry> _entries = new(StringComparer.Ordinal);
    private long _sequence;
    public int Total { get; private set; }

    public void Add(NewMessage message)
    {
        _entries.TryGetValue(message.Username, out var previous);
        var label = message.GroupName == null
            ? message.DisplayName : $"{message.GroupName} / {message.DisplayName}";
        _entries[message.Username] = new OverviewEntry(message.Username, label, message.Content,
            (previous?.Count ?? 0) + 1, ++_sequence);
        Total++;
    }

    public IReadOnlyList<OverviewEntry> Recent(int count = 5) =>
        _entries.Values.OrderByDescending(e => e.Sequence).Take(count).ToList();

    public void Clear()
    {
        _entries.Clear();
        Total = 0;
        _sequence = 0;
    }
}
