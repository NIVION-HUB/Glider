using System.Collections.Concurrent;

namespace Glider.Core;

/// <summary>
/// Tracks executed cmd_ids per session so transport retries never run the same command twice
/// (Plan Section 5.4 Command Ledger).
/// </summary>
public sealed class CommandLedger
{
    private readonly ConcurrentDictionary<string, byte> _seen = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();
    private readonly int _capacity;

    public CommandLedger(int capacity = 2048) => _capacity = capacity;

    public bool TryClaim(string cmdId)
    {
        if (string.IsNullOrEmpty(cmdId))
        {
            return false;
        }

        if (!_seen.TryAdd(cmdId, 0))
        {
            return false;
        }

        _order.Enqueue(cmdId);
        while (_order.Count > _capacity && _order.TryDequeue(out var oldest))
        {
            _seen.TryRemove(oldest, out _);
        }

        return true;
    }

    public void Clear()
    {
        _seen.Clear();
        while (_order.TryDequeue(out _))
        {
        }
    }
}
