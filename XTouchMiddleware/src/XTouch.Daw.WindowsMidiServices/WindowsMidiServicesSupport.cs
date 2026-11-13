using Microsoft.Extensions.Logging;
using Windows.Devices.Midi2;
using Windows.Devices.Midi2.Transports.BasicLoopback;
using Windows.Devices.Midi2.Transports.Virtual;
using XTouch.Abstractions;
using XTouch.Targets.Daw.Platform;

namespace XTouch.Daw.WindowsMidiServices;

/// <summary>Windows MIDI Services features for the DAW link. Loaded by <see cref="DawPlatform.Load"/>.</summary>
public sealed class WindowsMidiServicesSupport(ILoggerFactory loggers) : IDawPlatformSupport
{
    private readonly ILogger _log = loggers.CreateLogger<WindowsMidiServicesSupport>();

    public string Name => "Windows MIDI Services";

    public bool IsAvailable(out string? reason)
    {
        try
        {
            if (!MidiApi.EnsureServiceAvailable())
            {
                reason = "Windows MIDI Services is not running on this PC, or the PC is set to the legacy MIDI mode.";
                return false;
            }
            reason = null;
            return true;
        }
        catch (Exception ex)
        {
            // The SDK runtime is missing or too old (class not registered, DLL not found, ...).
            reason = $"The Windows MIDI Services SDK runtime is not installed or not usable: {ex.Message}";
            _log.LogWarning(ex, "Windows MIDI Services check failed");
            return false;
        }
    }

    public IMidiTransport CreateVirtualDevice(string deviceName) =>
        new VirtualDeviceTransport(deviceName, loggers.CreateLogger<VirtualDeviceTransport>());

    public IDisposable? CreateLoopbackPorts(IReadOnlyList<string> names)
    {
        if (!MidiBasicLoopbackManager.IsTransportAvailable)
        {
            _log.LogWarning("The Windows MIDI Services basic loopback transport is not available on this PC");
            return null;
        }
        return new LoopbackPorts(names, _log);
    }
}

/// <summary>
/// MIDI 1.0 loopback ports created at runtime (like loopMIDI ports): anything sent to the output arrives on the input
/// of the same name, and older WinMM / WinRT MIDI 1.0 applications see them. Removed again on dispose.
/// </summary>
internal sealed class LoopbackPorts : IDisposable
{
    private readonly List<Guid> _created = [];
    private readonly ILogger _log;

    public LoopbackPorts(IReadOnlyList<string> names, ILogger log)
    {
        _log = log;
        foreach (var name in names)
        {
            var uniqueId = UniqueId(name);
            if (MidiBasicLoopbackManager.DoesLoopbackExist(uniqueId))
            {
                _log.LogInformation("MIDI loopback '{Name}' already exists", name);
                continue;
            }
            var definition = new MidiBasicLoopbackEndpointDefinition
            {
                Name = name,
                UniqueId = uniqueId,
                Description = "Created by X-Touch Middleware for the DAW link",
            };
            var response = MidiBasicLoopbackManager.CreateTransientLoopback(new MidiBasicLoopbackCreationConfig(definition));
            if (response.Success) _created.Add(response.CreatedLoopbackEntry.AssociationId);
            else _log.LogWarning("Could not create MIDI loopback '{Name}': {Error} {Message}", name, response.ErrorCode, response.ErrorMessage);
        }
    }

    /// <summary>Short, stable id (32 characters or fewer) so a port left over from a crash is reused, not duplicated.</summary>
    private static string UniqueId(string name)
    {
        var slug = new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        var id = "xtm-" + slug;
        return id.Length <= 32 ? id : id[..32];
    }

    public void Dispose()
    {
        foreach (var id in _created)
        {
            try
            {
                var r = MidiBasicLoopbackManager.RemoveTransientLoopback(new MidiBasicLoopbackRemovalConfig(id));
                if (!r.Success) _log.LogDebug("Removing loopback {Id} failed: {Message}", id, r.ErrorMessage);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Removing loopback {Id} failed", id);
            }
        }
        _created.Clear();
    }
}
