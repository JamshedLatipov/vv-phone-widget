using OrbitalSIP.Models;

namespace OrbitalSIP.Services.PhoneLink;

/// <summary>
/// The decision behind a transfer asked for by a CRM tab. A successful transfer ends the operator's own call, so the
/// BYE can beat the HTTP answer: the end of the call may cancel the work only BEFORE the POST is sent. After it the
/// answer is read to the end and a success is a success. null (`no_active_call`) means only "it was never sent".
/// </summary>
public static class LinkTransfer
{
    /// <param name="lookupAndPost">Does the channel lookup and the POST; calls <c>onSent</c> right before the POST goes out; the token cancels the lookup only.</param>
    /// <param name="refer">The REFER fallback for the original call: true done, false failed, null the call is gone.</param>
    /// <param name="callIsCurrent">Whether the call the tab named is still the current one.</param>
    /// <returns>true done, false failed, null not sent because the call is not the one named.</returns>
    public static async Task<bool?> RunAsync(
        TransferTargetKind kind,
        Func<CancellationToken, Action, Task<TransferResult>> lookupAndPost,
        Func<Task<bool?>> refer,
        Func<bool> callIsCurrent,
        CancellationToken beforePost)
    {
        if (!callIsCurrent()) return null;
        var sent = false;
        TransferResult result;
        try { result = await lookupAndPost(beforePost, () => sent = true).ConfigureAwait(false); }
        catch (OperationCanceledException) { return sent ? false : null; }   // after the POST a cancel is a missed deadline, not "no call"

        switch (TransferOutcomePresenter.SelectAction(kind, result.Outcome))
        {
            case TransferOutcomeAction.NotifySuccess:
                return true;                                                 // whatever the call looks like now
            case TransferOutcomeAction.ReferFallback:
                if (sent || !callIsCurrent()) return sent ? false : null;    // REFER only for the original call, only if nothing was posted
                return await refer().ConfigureAwait(false);
            default:
                return false;
        }
    }
}
