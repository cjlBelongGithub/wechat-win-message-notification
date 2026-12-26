using System.Threading.Channels;

namespace WxToastNotifier.Services;

/// <summary>合并数据库文件事件，事件丢失时由监听循环定期核对文件状态。</summary>
internal sealed class DatabaseChangeWatcher : IDisposable
{
    private readonly string _root;
    private readonly Action<string> _log;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private int _needsRepair = 1;
    private bool _disposed;

    public DatabaseChangeWatcher(string root, Action<string> log)
    {
        _root = root;
        _log = log;
        RepairIfNeeded();
    }

    private static bool Relevant(string? name, string db) =>
        string.Equals(name, db, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, db + "-wal", StringComparison.OrdinalIgnoreCase);

    private void Signal() => _signals.Writer.TryWrite(true);

    // 仅由初始化线程或监听循环调用。文件事件回调只发送信号。
    public void RepairIfNeeded()
    {
        if (_disposed || Interlocked.Exchange(ref _needsRepair, 0) == 0) return;
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
        foreach (var (directory, db) in new[] { ("session", "session.db"), ("contact", "contact.db") })
        {
            try
            {
                var watcher = new FileSystemWatcher(Path.Combine(_root, directory))
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    IncludeSubdirectories = false
                };
                watcher.Changed += (_, e) => { if (Relevant(e.Name, db)) Signal(); };
                watcher.Created += (_, e) => { if (Relevant(e.Name, db)) Signal(); };
                watcher.Deleted += (_, e) => { if (Relevant(e.Name, db)) Signal(); };
                watcher.Renamed += (_, e) => { if (Relevant(e.Name, db) || Relevant(e.OldName, db)) Signal(); };
                watcher.Error += (_, _) => { Interlocked.Exchange(ref _needsRepair, 1); Signal(); };
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _needsRepair, 1);
                _log($"文件监听不可用，将定期重试：{directory}，{ex.Message}");
            }
        }
    }

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero) return _signals.Reader.TryRead(out _);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(timeout);
        try
        {
            if (!await _signals.Reader.WaitToReadAsync(timeoutCts.Token).ConfigureAwait(false)) return false;
            Drain();
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    public void Drain()
    {
        while (_signals.Reader.TryRead(out _)) { }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
        _signals.Writer.TryComplete();
    }
}
