using System.Collections.Concurrent;
using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Core.Engine;

namespace XTouch.Service.Control;

/// <summary>
/// Latest engine state for the IP control interfaces: surface snapshot, status, and the last known value of
/// every target parameter (with a sequence number so each client can ask "what changed since I last looked").
/// </summary>
public sealed class ControlState : IStateBroadcaster
{
    private readonly ConcurrentDictionary<string, (ParameterValue Value, long Seq)> _parameters = new(StringComparer.Ordinal);
    private long _seq;
    private SurfaceSnapshot _surface = SurfaceSnapshot.Blank;
    private EngineStatus _status = EngineStatus.Empty;

    public SurfaceSnapshot Surface => Volatile.Read(ref _surface);
    public EngineStatus Status => Volatile.Read(ref _status);
    public long Sequence => Interlocked.Read(ref _seq);

    public void Publish(SurfaceSnapshot surface, EngineStatus status, IReadOnlyDictionary<string, ParameterValue>? mixerChanges)
    {
        Volatile.Write(ref _surface, surface);
        Volatile.Write(ref _status, status);
        if (mixerChanges is null) return;
        foreach (var (k, v) in mixerChanges) _parameters[k] = (v, Interlocked.Increment(ref _seq));
    }

    public bool TryGetParameter(string address, out ParameterValue value)
    {
        if (_parameters.TryGetValue(address, out var e)) { value = e.Value; return true; }
        value = default;
        return false;
    }

    public IEnumerable<KeyValuePair<string, ParameterValue>> Parameters(string? prefix = null) =>
        _parameters.Where(kv => prefix is null || kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                   .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                   .Select(kv => KeyValuePair.Create(kv.Key, kv.Value.Value));

    /// <summary>Parameters changed after <paramref name="since"/>; returns the new high-water mark in <paramref name="latest"/>.</summary>
    public List<KeyValuePair<string, ParameterValue>> ChangedSince(long since, out long latest)
    {
        latest = Sequence;
        var list = new List<KeyValuePair<string, ParameterValue>>();
        foreach (var (k, e) in _parameters)
            if (e.Seq > since && e.Seq <= latest) list.Add(KeyValuePair.Create(k, e.Value));
        return list;
    }
}
