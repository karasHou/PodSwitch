namespace PodSwitch.Core;

public enum Category { Media }
public enum SwitchAction { None, Connect }

public sealed record Config(
    bool Enabled,
    IReadOnlySet<Category> EnabledCategories,
    string? TargetDeviceId);

/// <summary>The peer MagicDNS hostname is also the inbound Tailscale IP allowlist.</summary>
public sealed record PeerSettings(bool Enabled, string Host, int Port)
{
    public static PeerSettings Disabled { get; } = new(false, string.Empty, 8765);
}

public sealed record DeviceStatus(bool TargetPaired, bool TargetActiveOutput);

public sealed record PeerCheckResult(bool Success, string Message);

public abstract record SwitchEvent
{
    private SwitchEvent() { }
    public sealed record AudioStarted(Category Category) : SwitchEvent;
    public sealed record SwitchHere : SwitchEvent;
    public sealed record AudioStopped : SwitchEvent;
}
