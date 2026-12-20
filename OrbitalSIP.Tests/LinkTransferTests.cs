using OrbitalSIP.Models;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

/// <summary>The decision for a CRM-tab transfer: a BYE may cancel the work only before the POST is out.</summary>
public class LinkTransferTests
{
    private static Task<bool?> Run(Func<CancellationToken, Action, Task<TransferResult>> work, Func<bool> current,
        Func<Task<bool?>>? refer = null, TransferTargetKind kind = TransferTargetKind.Extension, CancellationToken ct = default) =>
        LinkTransfer.RunAsync(kind, work, refer ?? (() => Task.FromResult<bool?>(true)), current, ct);

    [Fact]
    public async Task The_call_is_already_another_one_nothing_is_started()
    {
        var started = false;
        var r = await Run((_, _) => { started = true; return Task.FromResult(new TransferResult(TransferOutcome.Ok, null)); }, () => false);
        Assert.Null(r);
        Assert.False(started);
    }

    [Fact]
    public async Task Bye_before_the_POST_means_not_sent_and_null()
    {
        var r = await Run((ct, _) => throw new OperationCanceledException(ct), () => true);   // the lookup is cancelled, onSent never called
        Assert.Null(r);
    }

    [Fact]
    public async Task Bye_after_the_POST_and_a_200_is_a_success_whatever_the_call_looks_like_now()
    {
        var current = true;
        var r = await Run((_, onSent) => { onSent(); current = false; return Task.FromResult(new TransferResult(TransferOutcome.Ok, null)); }, () => current);
        Assert.True(r);
    }

    [Fact]
    public async Task Bye_after_the_POST_and_a_refusal_is_false()
    {
        var current = true;
        var r = await Run((_, onSent) => { onSent(); current = false; return Task.FromResult(new TransferResult(TransferOutcome.Failed, "x")); }, () => current);
        Assert.False(r);
    }

    [Fact]
    public async Task A_deadline_after_the_POST_is_not_null()
    {
        var r = await Run((ct, onSent) => { onSent(); throw new OperationCanceledException(); }, () => false == false);
        Assert.False(r);
    }

    [Fact]
    public async Task Refer_runs_only_when_nothing_was_posted_and_the_call_is_still_the_original()
    {
        var refers = 0;
        Task<bool?> Refer() { refers++; return Task.FromResult<bool?>(true); }
        var unresolved = new TransferResult(TransferOutcome.ChannelUnresolved, null);

        Assert.True(await Run((_, _) => Task.FromResult(unresolved), () => true, Refer));
        Assert.Equal(1, refers);

        var current = true;
        Assert.Null(await Run((_, _) => { current = false; return Task.FromResult(unresolved); }, () => current, Refer));   // the call is gone: no REFER
        Assert.Equal(1, refers);
    }
}
