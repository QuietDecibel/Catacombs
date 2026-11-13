using System.Reflection;
using Microsoft.Extensions.Logging;
using XTouch.Abstractions;

namespace XTouch.Targets.Daw.Platform;

/// <summary>A transport that can say why it isn't connected.</summary>
public interface ITransportDiagnostics
{
    string? LastError { get; }
}

/// <summary>A transport that knows whether the other application (the DAW) has the device open.</summary>
public interface IPeerAwareTransport
{
    bool PeerConnected { get; }
    event Action<bool>? PeerChanged;
}

/// <summary>
/// OS-specific MIDI features implemented in a separate plug-in assembly (e.g. Windows MIDI Services), so the main
/// service stays cross-platform. Implementations need a public constructor taking an <see cref="ILoggerFactory"/>.
/// </summary>
public interface IDawPlatformSupport
{
    string Name { get; }

    /// <summary>False with a reason when the OS feature is missing (e.g. Windows MIDI Services not installed).</summary>
    bool IsAvailable(out string? reason);

    /// <summary>A MIDI device other applications see under <paramref name="deviceName"/>, owned by this service.</summary>
    IMidiTransport CreateVirtualDevice(string deviceName);

    /// <summary>Creates MIDI 1.0 loopback ports (like loopMIDI) that live until the returned handle is disposed.</summary>
    IDisposable? CreateLoopbackPorts(IReadOnlyList<string> names);
}

public static class DawPlatform
{
    /// <summary>File name of the Windows MIDI Services plug-in, published next to the service.</summary>
    public const string WindowsPluginAssembly = "XTouch.Daw.WindowsMidiServices.dll";

    /// <summary>Loads the platform plug-in if it is installed next to the service; null when there is none.</summary>
    public static IDawPlatformSupport? Load(ILoggerFactory loggers, string? directory = null)
    {
        var log = loggers.CreateLogger(typeof(DawPlatform));
        if (!OperatingSystem.IsWindows()) return null;
        var path = Path.Combine(directory ?? AppContext.BaseDirectory, WindowsPluginAssembly);
        if (!File.Exists(path)) return null;
        try
        {
            var assembly = Assembly.LoadFrom(path);
            var type = assembly.GetTypes().FirstOrDefault(t => typeof(IDawPlatformSupport).IsAssignableFrom(t) && !t.IsAbstract);
            if (type is null) return null;
            return (IDawPlatformSupport?)Activator.CreateInstance(type, loggers);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not load {Plugin}", WindowsPluginAssembly);
            return null;
        }
    }
}

/// <summary>Stand-in when the requested transport cannot be created; always disconnected, with the reason.</summary>
public sealed class UnavailableTransport(string reason) : IMidiTransport, ITransportDiagnostics
{
    public string Name => "unavailable";
    public bool IsConnected => false;
    public string? LastError { get; } = reason;
    public event Action<ReadOnlyMemory<byte>>? MessageReceived { add { } remove { } }
    public event Action<bool>? ConnectionChanged { add { } remove { } }
    public Task ConnectAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
    public void Send(ReadOnlySpan<byte> message) { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
