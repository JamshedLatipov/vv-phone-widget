using OrbitalSIP.Models;

namespace OrbitalSIP.Services.PhoneLink;

/// <summary>What the main window offers the link. Null until the window exists.</summary>
public sealed class PhoneLinkUi
{
    /// <summary>Dial on the UI thread; true only when the SIP layer took the call to start. The token reaches the UI thread: a dial that outlived its ack is not started.</summary>
    public Func<string, CancellationToken, Task<bool>> DialOnUi { get; }
    /// <summary>(callId, request, ct) -> true done, false failed, null the call is not the current one any more.</summary>
    public Func<string, TransferRequest, CancellationToken, Task<bool?>> Transfer { get; }

    public PhoneLinkUi(Func<string, CancellationToken, Task<bool>> dialOnUi, Func<string, TransferRequest, CancellationToken, Task<bool?>> transfer)
    {
        DialOnUi = dialOnUi; Transfer = transfer;
    }
}
