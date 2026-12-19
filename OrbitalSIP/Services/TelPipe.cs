using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace OrbitalSIP.Services;

public abstract record PipeCommand;
public sealed record OpenWindow : PipeCommand;
public sealed record Dial(string Number) : PipeCommand;

/// <summary>The one-instance pipe: a second launch hands a number (or OPEN) to the running copy of the same user.</summary>
public static class TelPipe
{
    /// <summary>
    /// The user AND the Windows session: the single-instance mutex is per session, so two RDP sessions of one user each
    /// run their own copy, and a pipe named by the user alone would send session 2's `tel:`/OPEN to session 1.
    /// </summary>
    public static string NameFor(string sid, int sessionId) => $"OrbitalSIP_TelPipe_{sid}_s{sessionId}";

    public static string CurrentName()
    {
        var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        try { return NameFor(WindowsIdentity.GetCurrent().User!.Value, session); }
        catch (Exception) { return NameFor(new string(Environment.UserName.Where(char.IsAsciiLetterOrDigit).ToArray()), session); }
    }

    /// <summary>Keeps only dial-relevant characters from a raw URI body (tel:/callto:/sip:, and whatever a pipe line carries).</summary>
    public static string NormalizeNumber(string raw)
    {
        try { raw = Uri.UnescapeDataString(raw); } catch { /* leave as-is */ }
        raw = raw.TrimStart('/');
        var at = raw.IndexOf('@');
        if (at >= 0) raw = raw.Substring(0, at); // strip sip:user@host host part

        var sb = new StringBuilder();
        foreach (var c in raw)
            if (char.IsDigit(c) || c == '+' || c == '*' || c == '#')
                sb.Append(c);
        return sb.ToString();
    }

    public static PipeCommand? ParseLine(string? line, Func<string, string> normalizeNumber)
    {
        if (line is null) return null;
        var t = line.Trim();
        if (t.Length == 0 || t.Length > 256) return null;
        if (t.Equals("OPEN", StringComparison.OrdinalIgnoreCase)) return new OpenWindow();
        var n = normalizeNumber(t);
        return string.IsNullOrEmpty(n) ? null : new Dial(n);
    }

    /// <summary>
    /// The pipe is open to the current user only (<c>CurrentUserOnly</c> checks the owner both on create and on connect).
    /// A short window between the Dispose of the previous instance and the creation of the next (maxInstances = 1): a few retries before giving up.
    /// </summary>
    public static NamedPipeServerStream? TryCreateServer(string name, Func<string, NamedPipeServerStream>? factory = null, int pauseMs = 100)
    {
        factory ??= n => new NamedPipeServerStream(n, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try { return factory(name); }
            catch (IOException) { Thread.Sleep(pauseMs); }
            catch (UnauthorizedAccessException) { return null; }   // somebody else owns it: retries do not help
        }
        return null;
    }

    /// <summary>The client end is CurrentUserOnly too: a dialled number is not handed to a pipe another user created.</summary>
    public static NamedPipeClientStream CreateClient(string name) =>
        new(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);

    /// <summary>What to do for the command line: "open the window" (<c>--open</c> / <c>proffi-phone:</c>) never extracts a number.</summary>
    public static (bool OpenOnly, string? Number) PlanStartup(string[] args, Func<string[], string?> extractTelNumber)
    {
        var open = args.Any(a => a.Equals("--open", StringComparison.OrdinalIgnoreCase)
                              || a.StartsWith("proffi-phone:", StringComparison.OrdinalIgnoreCase));
        return open ? (true, null) : (false, extractTelNumber(args));
    }
}
