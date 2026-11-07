using Microsoft.Extensions.Options;
using XTouch.Core.Engine;
using XTouch.Core.Profiles;
using XTouch.Service.Control;
using XTouch.Targets.Daw;

namespace XTouch.Service.Workers;

/// <summary>
/// Makes the middleware the DAW's surface automatically: when a DAW starts talking Mackie Control on the virtual
/// ports, switch the surface to the DAW profile; when the DAW closes, go back to the profile that was active before.
/// The switch is not saved, so after a restart the surface starts on the normal profile again.
/// </summary>
public sealed class DawProfileSwitcher(
    DawAdapter daw, IOptions<DawOptions> options, ProfileStore store, EngineChannel engine, ControlState state,
    ILogger<DawProfileSwitcher> log) : IHostedService
{
    private readonly Lock _gate = new();
    private string? _restoreTo;
    private bool _wasActive;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.Value.Enabled && options.Value.AutoSwitch) daw.StateChanged += OnStateChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        daw.StateChanged -= OnStateChanged;
        return Task.CompletedTask;
    }

    private void OnStateChanged()
    {
        lock (_gate)
        {
            bool active = daw.IsConnected;
            if (active == _wasActive) return;
            _wasActive = active;
            var dawProfile = options.Value.Profile;
            var current = state.Status.ProfileId;

            if (active)
            {
                if (string.Equals(current, dawProfile, StringComparison.OrdinalIgnoreCase)) return;
                try
                {
                    var compiled = store.Load(dawProfile);
                    _restoreTo = string.IsNullOrEmpty(current) ? store.ActiveId : current;
                    engine.Post(new ActivateProfile(compiled));
                    log.LogInformation("DAW connected: switched the surface to profile '{Profile}' (was '{Previous}')", dawProfile, _restoreTo);
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "DAW connected but profile '{Profile}' could not be loaded", dawProfile);
                }
            }
            else if (_restoreTo is { } previous)
            {
                _restoreTo = null;
                // Respect a manual change made while the DAW was connected.
                if (!string.Equals(current, dawProfile, StringComparison.OrdinalIgnoreCase)) return;
                try
                {
                    engine.Post(new ActivateProfile(store.Load(previous)));
                    log.LogInformation("DAW disconnected: switched the surface back to profile '{Profile}'", previous);
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "Could not restore profile '{Profile}'", previous);
                }
            }
        }
    }
}
