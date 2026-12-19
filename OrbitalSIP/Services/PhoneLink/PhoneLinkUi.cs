using OrbitalSIP.Models;

namespace OrbitalSIP.Services.PhoneLink;

/// <summary>What the main window offers the link: dial on the UI thread and transfer with an outcome (not a toast). Null until the window exists.</summary>
public sealed class PhoneLinkUi
{
    public Func<string, Task<bool>> DialOnUi { get; }
    public Func<TransferRequest, CancellationToken, Task<bool>> Transfer { get; }

    public PhoneLinkUi(Func<string, Task<bool>> dialOnUi, Func<TransferRequest, CancellationToken, Task<bool>> transfer)
    {
        DialOnUi = dialOnUi; Transfer = transfer;
    }
}
