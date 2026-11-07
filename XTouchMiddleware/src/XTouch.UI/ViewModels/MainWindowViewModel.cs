using CommunityToolkit.Mvvm.ComponentModel;
using XTouch.Contracts;
using XTouch.UI.Services;

namespace XTouch.UI.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly IServiceClient _client;
    private readonly UiSettings _settings;

    public SurfaceViewModel Surface { get; }
    public ProfilesViewModel Profiles { get; }
    public DiagnosticsViewModel Diagnostics { get; }
    public SettingsViewModel Settings { get; }
    public DevicesViewModel Devices { get; }
    public ConnectionsViewModel Connections { get; }

    [ObservableProperty] private bool _isServiceConnected;
    [ObservableProperty] private bool _isSurfaceConnected;
    [ObservableProperty] private string _surfaceText = "Surface: —";
    [ObservableProperty] private bool _isTargetConnected;
    [ObservableProperty] private string _targetText = "Target: —";
    [ObservableProperty] private string _profileText = "";
    [ObservableProperty] private string _serviceText = "Connecting to service…";
    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private bool _isDawMode;

    public MainWindowViewModel(IServiceClient client, UiSettings settings)
    {
        _client = client;
        _settings = settings;
        Surface = new SurfaceViewModel(client);
        Profiles = new ProfilesViewModel(client);
        Diagnostics = new DiagnosticsViewModel(client);
        Settings = new SettingsViewModel(client, settings, ConnectAsync);
        Devices = new DevicesViewModel(client);
        Connections = new ConnectionsViewModel(client);

        client.SurfaceChanged += s => UiThread.Post(() => Surface.Apply(s));
        client.StatusChanged += s => UiThread.Post(() => ApplyStatus(s));
        client.LogsReceived += l => UiThread.Post(() => Diagnostics.AddLogs(l));
        client.TraceReceived += t => UiThread.Post(() => Diagnostics.AddTrace(t));
        client.ConnectionChanged += c => UiThread.Post(() => OnConnectionChanged(c));
        client.ParametersReceived += p => UiThread.Post(() => Devices.ApplyParameters(p));
    }

    public Task ConnectAsync() => _client.ConnectAsync(_settings);

    private void OnConnectionChanged(bool connected)
    {
        IsServiceConnected = connected;
        ServiceText = connected ? $"Service: {_client.ServiceUrl}" : $"Service offline — retrying {_settings.ServiceUrl}";
        if (!connected) return;
        _ = Diagnostics.OnConnectedAsync();
        _ = Profiles.Refresh();
        _ = Settings.RefreshPorts();
        _ = Devices.Refresh();
        _ = Connections.Refresh();
    }

    private void ApplyStatus(StatusDto s)
    {
        if (s.ApiVersion != ApiInfo.Version)
            ServiceText = $"Service API v{s.ApiVersion} does not match this UI (v{ApiInfo.Version}) — update both.";
        IsSurfaceConnected = s.SurfaceConnected;
        SurfaceText = s.SurfaceConnected ? $"Surface: {s.SurfacePort}" : $"Surface: not connected ({s.SurfaceTransport})";
        // Green when what currently drives the surface is reachable: the DAW in DAW mode, the mixer(s) otherwise.
        var driving = s.IsDawMode ? s.Targets.Where(t => t.Id == "daw") : s.Targets.Where(t => t.Id != "daw");
        IsTargetConnected = driving.Any() && driving.All(t => t.Connected);
        TargetText = s.Targets.Count == 0 ? "Target: none" : string.Join("   ", s.Targets.Select(t =>
            t.Id == "daw" ? t.DisplayName : $"{t.DisplayName}: {(t.Connected ? "online" : "offline")}"));
        var daw = s.Targets.FirstOrDefault(t => t.Id == "daw");
        ProfileText = s.IsDawMode
            ? $"DAW mode · {(daw is { Connected: true } ? daw.DisplayName.Replace("DAW: ", "") : "waiting for a DAW")}"
            : $"Profile: {s.ProfileName}";
        IsDawMode = s.IsDawMode;
        _ = Connections.Refresh();
        Surface.Apply(s);
        Settings.ApplyStatus(s);
        if (Profiles.Profiles.Count > 0 && Profiles.Profiles.FirstOrDefault(p => p.IsActive)?.Id != s.ProfileId) _ = Profiles.Refresh();
    }
}
