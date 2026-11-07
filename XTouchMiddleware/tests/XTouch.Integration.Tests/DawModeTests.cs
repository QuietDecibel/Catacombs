using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using XTouch.Abstractions;
using XTouch.Contracts;
using XTouch.Surface.Transport;

namespace XTouch.Integration.Tests;

/// <summary>Full service with the built-in DAW simulator: automatic switch to DAW mode and round trips through the "DAW".</summary>
public sealed class DawModeTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "xtouch-daw-" + Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Surface:Transport", "Virtual");
            b.UseSetting("Targets:X32:Emulator", "true");
            b.UseSetting("Targets:X32:EmulatorPort", "0");
            b.UseSetting("Targets:Daw:Simulator", "true");
            b.UseSetting("Profiles:Directory", _dir);
            b.UseSetting("Serilog:WriteTo:1:Args:path", Path.Combine(_dir, "logs", "x-.log"));
        });
        _http = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static async Task Until(Func<Task<bool>> condition, int timeoutMs = 8000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException();
            await Task.Delay(50);
        }
    }

    private Task<SurfaceDto> Surface() => _http.GetFromJsonAsync<SurfaceDto>("/api/surface")!;

    [Fact]
    public async Task A_daw_appearing_switches_the_surface_to_daw_mode()
    {
        await Until(async () => (await _http.GetFromJsonAsync<StatusDto>("/api/status"))!.IsDawMode);
        await Until(async () => (await Surface()).Strips[0].Top.Trim() == "Trk 1");

        var c = await _http.GetFromJsonAsync<ConnectionsDto>("/api/connections");
        Assert.True(c!.Daw.LinkActive);
        Assert.Equal("Simulated DAW", c.Daw.ActiveDaw);
        Assert.True(c.Daw.Handshake);
        Assert.Equal("Passthrough", c.Mode);
        Assert.Contains(c.Targets, t => t.Id == "daw" && t.Connected && t.DisplayName.Contains("Simulated DAW"));

        var profiles = await _http.GetFromJsonAsync<List<ProfileSummaryDto>>("/api/profiles");
        Assert.Contains(profiles!, p => p.Id == "daw-mcu" && p.IsValid);
    }

    [Fact]
    public async Task Xtouch_buttons_go_through_the_daw_and_its_answer_lights_the_xtouch()
    {
        await Until(async () => (await Surface()).Strips[0].Top.Trim() == "Trk 1");
        var xtouch = (VirtualTransport)((TracingTransport)_factory.Services.GetRequiredService<IMidiTransport>()).Inner;
        xtouch.ClearSent();
        xtouch.Press(0x10);                    // MUTE 1 on the hardware
        await Until(async () => (await Surface()).Strips[0].Mute);
        await Until(() => Task.FromResult(xtouch.Sent.Any(m => m.SequenceEqual(new byte[] { 0x90, 0x10, 0x7F })))); // LED back on the X-Touch

        xtouch.Press(0x2F);                    // BANK RIGHT: the DAW banks
        await Until(async () => (await Surface()).Strips[0].Top.Trim() == "Trk 9");
    }

    [Fact]
    public async Task Ip_controllers_work_in_daw_mode()
    {
        await Until(async () => (await Surface()).Strips[0].Top.Trim() == "Trk 1");
        await _http.PostAsync("/api/control/strips/2/fader?value=0.25", null);
        await Until(async () => Math.Abs((await Surface()).Strips[1].Fader - 0.25) < 0.001);
        await _http.PostAsync("/api/control/buttons/PLAY", null);
        await Until(async () => (await Surface()).Leds[0x5E] != 0);
    }
}
