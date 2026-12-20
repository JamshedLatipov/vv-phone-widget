namespace OrbitalSIP.Views;

/// <summary>The rule behind the hold button of the call panels: the service is the one source of truth, the panel only mirrors it.</summary>
public static class HoldSync
{
    /// <summary>The value the panel has to switch to, or null when it already agrees with the service.</summary>
    public static bool? Decide(bool viewOnHold, bool serviceOnHold) => viewOnHold == serviceOnHold ? null : serviceOnHold;
}
