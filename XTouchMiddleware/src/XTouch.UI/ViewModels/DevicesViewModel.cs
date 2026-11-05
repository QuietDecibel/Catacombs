using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XTouch.Contracts;
using XTouch.UI.Services;

namespace XTouch.UI.ViewModels;

/// <summary>One controllable value of an IoT device (power switch, brightness, ...).</summary>
public sealed partial class DeviceParameterViewModel(string address, string name, string kind, IServiceClient client) : ObservableObject
{
    private bool _applying;

    public string Address { get; } = address;
    public string Name { get; } = name;
    public bool IsToggle => kind == "Toggle";
    public bool IsContinuous => kind == "Continuous";
    public bool IsText => kind == "Text";

    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private double _level;
    [ObservableProperty] private string _text = "";

    public string LevelText => $"{Level * 100:0}%";

    partial void OnIsOnChanged(bool value)
    {
        if (!_applying) _ = client.SetParameterAsync(Address, value ? 1 : 0);
    }

    partial void OnLevelChanged(double value)
    {
        OnPropertyChanged(nameof(LevelText));
        if (!_applying) _ = client.SetParameterAsync(Address, Math.Round(value, 3));
    }

    [RelayCommand]
    private Task SendText() => client.SetParameterAsync(Address, null, Text);

    /// <summary>Shows a value reported by the service without sending it back.</summary>
    public void Apply(double? number, string? text)
    {
        _applying = true;
        try
        {
            if (number is { } n)
            {
                if (IsToggle) IsOn = n >= 0.5;
                else if (IsContinuous) Level = n;
            }
            if (text is not null && IsText) Text = text;
        }
        finally { _applying = false; }
    }
}

public sealed partial class DeviceViewModel : ObservableObject
{
    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public ObservableCollection<DeviceParameterViewModel> Parameters { get; } = [];
    [ObservableProperty] private bool _online;
    [ObservableProperty] private string? _lastError;

    public DeviceViewModel(IotDeviceDto d, IServiceClient client)
    {
        Id = d.Id;
        Name = d.Name;
        Description = d.Preset is { Length: > 0 } preset ? $"{d.Driver} · {preset} · iot:{d.Id}" : $"{d.Driver} · iot:{d.Id}";
        foreach (var p in d.Parameters)
        {
            var vm = new DeviceParameterViewModel($"iot:{d.Id}/{p.Key}", p.Name, p.Kind, client);
            vm.Apply(p.Value, p.Text);
            Parameters.Add(vm);
        }
        Online = d.Online;
        LastError = d.LastError;
    }
}

/// <summary>IoT devices configured in the service (Targets:Iot), with live state and direct control.</summary>
public sealed partial class DevicesViewModel(IServiceClient client) : ObservableObject
{
    public ObservableCollection<DeviceViewModel> Devices { get; } = [];
    [ObservableProperty] private string _message = "";

    public bool IsEmpty => Devices.Count == 0;

    [RelayCommand]
    public async Task Refresh()
    {
        if (!client.IsConnected) return;
        try
        {
            var list = await client.GetIotDevicesAsync();
            Devices.Clear();
            foreach (var d in list) Devices.Add(new DeviceViewModel(d, client));
            Message = list.Count == 0 ? "No IoT devices are configured. Add them under Targets:Iot:Devices in the service's appsettings.Local.json (see README)." : "";
            OnPropertyChanged(nameof(IsEmpty));
            await client.SubscribeParametersAsync(true);
        }
        catch (Exception ex)
        {
            Message = ex.Message;
        }
    }

    public void ApplyParameters(IEnumerable<ParameterDto> changes)
    {
        foreach (var c in changes)
        {
            if (!c.Address.StartsWith("iot:", StringComparison.Ordinal)) continue;
            foreach (var d in Devices)
                foreach (var p in d.Parameters)
                    if (p.Address == c.Address) p.Apply(c.Number, c.Text);
        }
    }
}
