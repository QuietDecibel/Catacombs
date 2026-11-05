namespace XTouch.Service.Control;

/// <summary>Network control interfaces for third-party IP controllers. All are off by default.</summary>
public sealed class ControlOptions
{
    public OscControlOptions Osc { get; set; } = new();
    public TcpControlOptions Tcp { get; set; } = new();
}

public sealed class OscControlOptions
{
    public bool Enabled { get; set; }

    /// <summary>Address to listen on. "0.0.0.0" = all interfaces, "127.0.0.1" = this computer only.</summary>
    public string Bind { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 9000;

    /// <summary>Port feedback is sent to on each client. 0 = reply to the port the client sent from.</summary>
    public int ReplyPort { get; set; }

    /// <summary>Extra "host:port" destinations that always receive feedback (e.g. a tablet that never sends first).</summary>
    public List<string> FeedbackTargets { get; set; } = [];

    /// <summary>If not empty, only these client IP addresses are accepted.</summary>
    public List<string> AllowedClients { get; set; } = [];

    public bool SendMeters { get; set; } = true;

    /// <summary>Clients that have not sent anything for this long stop receiving feedback.</summary>
    public TimeSpan ClientTimeout { get; set; } = TimeSpan.FromMinutes(30);
}

public sealed class TcpControlOptions
{
    public bool Enabled { get; set; }
    public string Bind { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 9100;

    /// <summary>If set, clients must send "AUTH &lt;token&gt;" before any other command.</summary>
    public string? Token { get; set; }

    public List<string> AllowedClients { get; set; } = [];
    public int MaxClients { get; set; } = 16;
}
