using System.Diagnostics;
using OrbitalSIP.Services;
using Xunit;

namespace OrbitalSIP.Tests;

public class ExitSequenceTests
{
    [Fact]
    public void A_link_stop_and_disposals_that_never_answer_still_end_within_one_budget_and_the_log_gets_the_rest()
    {
        var never = new TaskCompletionSource();
        var aborted = false; TimeSpan logJoin = default; var lines = new List<string>();
        var clock = Stopwatch.StartNew();

        ExitSequence.Run(TimeSpan.FromMilliseconds(1500), () => never.Task, () => aborted = true,
            () => Thread.Sleep(Timeout.Infinite), j => logJoin = j, lines.Add);

        Assert.InRange(clock.ElapsedMilliseconds, 1000, 1800);        // 1.5 s in all, not the sum of three waits
        Assert.True(aborted);                                          // the link's sockets were taken down
        Assert.True(logJoin >= TimeSpan.FromMilliseconds(250));        // the log is always left its reserve
        Assert.Contains(lines, l => l.Contains("disposals"));
    }

    [Fact]
    public void A_clean_exit_does_not_wait_for_the_budget()
    {
        var clock = Stopwatch.StartNew();
        var order = new List<string>();
        ExitSequence.Run(TimeSpan.FromSeconds(5), () => { order.Add("link"); return Task.CompletedTask; }, () => order.Add("abort"),
            () => order.Add("dispose"), _ => order.Add("log"), _ => { });
        Assert.Equal(new[] { "link", "dispose", "log" }, order);
        Assert.True(clock.ElapsedMilliseconds < 1000);
    }
}
