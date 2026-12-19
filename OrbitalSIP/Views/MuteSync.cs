namespace OrbitalSIP.Views;

/// <summary>The rule behind <c>SyncMute</c> of the call panels, kept pure so it can be tested without Avalonia.</summary>
public static class MuteSync
{
    /// <summary>The value the panel has to switch to, or null when it already agrees with the service (nothing to repaint, and no OnMuteToggled).</summary>
    public static bool? Decide(bool viewMuted, bool serviceMuted) => viewMuted == serviceMuted ? null : serviceMuted;
}
