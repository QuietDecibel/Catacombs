using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Core.Engine;

namespace XTouch.Service.Control;

/// <summary>Passes engine output to every consumer (SignalR, IP controllers, ...). Runs on the engine thread.</summary>
public sealed class StateFanOut(IEnumerable<IStateBroadcaster> observers, ILogger<StateFanOut> log) : IStateBroadcaster
{
    private readonly IStateBroadcaster[] _observers = observers.ToArray();

    public void Publish(SurfaceSnapshot surface, EngineStatus status, IReadOnlyDictionary<string, ParameterValue>? mixerChanges)
    {
        foreach (var o in _observers)
        {
            try { o.Publish(surface, status, mixerChanges); }
            catch (Exception ex) { log.LogWarning(ex, "State observer {Type} failed", o.GetType().Name); }
        }
    }
}
