namespace OrbitalSIP.Services;

/// <summary>
/// The exit has ONE budget. The CRM link, the disposals and the log shutdown take their time from it in turn; whatever is
/// still running when its share ends is abandoned (the link's sockets are aborted), so a hung CRM costs the operator
/// 3 s in all, not 3.2 + 3 + 0.2.
/// </summary>
public static class ExitSequence
{
    /// <summary>What the log shutdown is always left: its own wait cannot be zero or the tail of the log is lost.</summary>
    public static readonly TimeSpan LogReserve = TimeSpan.FromMilliseconds(300);

    public static void Run(
        TimeSpan total,
        Func<Task> stopLink,
        Action abortLink,
        Action disposals,
        Action<TimeSpan> shutdownLog,
        Action<string> log)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan Left() { var l = total - clock.Elapsed; return l < TimeSpan.Zero ? TimeSpan.Zero : l; }
        TimeSpan WorkLeft() { var l = Left() - LogReserve; return l < TimeSpan.Zero ? TimeSpan.Zero : l; }

        try
        {
            var stop = Task.Run(stopLink);
            if (!stop.Wait(WorkLeft())) { log("exit: link stop did not finish in time, aborting its sockets"); try { abortLink(); } catch (Exception) { } }
        }
        catch (Exception ex) { log($"exit: link stop failed ({ex.GetType().Name})"); }

        try
        {
            var rest = Task.Run(disposals);
            if (!rest.Wait(WorkLeft())) log("exit: disposals did not finish within the exit deadline");
        }
        catch (Exception ex) { log($"exit: disposals failed ({ex.GetType().Name})"); }

        shutdownLog(Left());
    }
}
