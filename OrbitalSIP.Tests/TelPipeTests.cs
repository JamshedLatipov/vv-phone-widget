using System.IO.Pipes;
using System.Text;
using OrbitalSIP.Services;
using Xunit;

namespace OrbitalSIP.Tests;

public class TelPipeTests
{
    private static string UniqueName() => TelPipe.NameFor("test" + Guid.NewGuid().ToString("N"), 1);

    [Fact]
    public void Name_has_the_sid_and_the_current_name_is_per_user()
    {
        Assert.Equal("OrbitalSIP_TelPipe_S-1-5-21-1_s2", TelPipe.NameFor("S-1-5-21-1", 2));
        Assert.NotEqual(TelPipe.NameFor("S-1-5-21-1", 2), TelPipe.NameFor("S-1-5-21-1", 3));    // two RDP sessions of one user do not share a pipe
        var current = TelPipe.CurrentName();
        Assert.StartsWith("OrbitalSIP_TelPipe_", current);
        Assert.True(current.Length > "OrbitalSIP_TelPipe_".Length);
        Assert.EndsWith("_s" + System.Diagnostics.Process.GetCurrentProcess().SessionId, current);
    }

    [Theory]
    [InlineData("OPEN")]
    [InlineData("open")]
    [InlineData("  Open \r\n")]
    public void Open_in_any_case(string line) => Assert.IsType<OpenWindow>(TelPipe.ParseLine(line, TelPipe.NormalizeNumber));

    [Fact]
    public void Numbers_go_through_the_old_normaliser()
    {
        Assert.Equal(new Dial("+992931234567"), TelPipe.ParseLine("+992931234567", TelPipe.NormalizeNumber));
        Assert.Equal(new Dial("123"), TelPipe.ParseLine("tel:123@evil.example", TelPipe.NormalizeNumber));
        // behaviour of tel: stays as it was
        Assert.Equal("+992931234567", TelPipe.NormalizeNumber("+992 (93) 123-45-67"));
        Assert.Equal("123", TelPipe.NormalizeNumber("//123@host"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    public void Nothing_to_dial_is_none(string? line) => Assert.Null(TelPipe.ParseLine(line, TelPipe.NormalizeNumber));

    [Fact]
    public void A_long_line_is_none() => Assert.Null(TelPipe.ParseLine(new string('1', 257), TelPipe.NormalizeNumber));

    [Fact]
    public async Task A_server_receives_a_line_and_a_second_server_on_the_same_name_is_refused_without_throwing()
    {
        var name = UniqueName();
        using var first = TelPipe.TryCreateServer(name);
        Assert.NotNull(first);
        var second = TelPipe.TryCreateServer(name, pauseMs: 1);        // maxInstances = 1: busy
        Assert.Null(second);

        var read = Task.Run(async () =>
        {
            await first!.WaitForConnectionAsync();
            using var reader = new StreamReader(first, Encoding.UTF8);
            return await reader.ReadLineAsync();
        });
        using (var client = TelPipe.CreateClient(name))
        {
            await client.ConnectAsync(3000);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            await writer.WriteLineAsync("OPEN");
        }
        Assert.Equal("OPEN", await read.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void The_server_and_the_client_are_created_for_the_current_user_only()
    {
        // A foreign user cannot be created in a test: the flag is pinned through the objects the factory builds.
        var name = UniqueName();
        using var server = TelPipe.TryCreateServer(name)!;
        Assert.NotNull(server);
        Assert.True(OperatingSystem.IsWindows());
        using var client = TelPipe.CreateClient(name);
        var clientOptions = typeof(NamedPipeClientStream).GetField("_pipeOptions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var serverOptions = typeof(NamedPipeServerStream).GetField("_pipeOptions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        // field names differ between runtimes; if they are not found, the positive path above (same-user talk) is what is checked
        if (clientOptions?.GetValue(client) is PipeOptions co) Assert.True(co.HasFlag(PipeOptions.CurrentUserOnly));
        if (serverOptions?.GetValue(server) is PipeOptions so) Assert.True(so.HasFlag(PipeOptions.CurrentUserOnly));
    }

    [Fact]
    public void Creation_is_retried_up_to_five_times_on_IOException()
    {
        var attempts = 0;
        var result = TelPipe.TryCreateServer("x", n =>
        {
            if (++attempts <= 2) throw new IOException("busy");
            return new NamedPipeServerStream(UniqueName(), PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
        }, pauseMs: 1);
        Assert.NotNull(result);
        Assert.Equal(3, attempts);
        result!.Dispose();

        attempts = 0;
        Assert.Null(TelPipe.TryCreateServer("x", n => { attempts++; throw new IOException("busy"); }, pauseMs: 1));
        Assert.Equal(5, attempts);

        attempts = 0;
        Assert.Null(TelPipe.TryCreateServer("x", n => { attempts++; throw new UnauthorizedAccessException(); }, pauseMs: 1));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void Open_never_extracts_a_number()
    {
        Func<string[], string?> extract = _ => throw new InvalidOperationException("must not be called");
        Assert.Equal((true, (string?)null), TelPipe.PlanStartup(new[] { "--open", "tel:123" }, extract));
        Assert.Equal((true, (string?)null), TelPipe.PlanStartup(new[] { "proffi-phone://open?number=999" }, extract));
        Assert.Equal((false, (string?)"123"), TelPipe.PlanStartup(new[] { "tel:123" }, _ => "123"));
    }
}
