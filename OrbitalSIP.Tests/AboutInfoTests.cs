using OrbitalSIP.Services;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class AboutInfoTests
{
    private static readonly PortRange Ports = new(47810, 47829);
    private static AboutInfo Build(PhoneLinkStatus s, int? port = null, int tabs = 0, bool enabled = true, string url = "https://crm.example.tj") =>
        AboutInfo.Build("1.0.39.0", url, s, port, tabs, enabled, Ports, (_, fallback) => fallback);

    [Theory]
    [InlineData("http://crm.example.tj", true)]
    [InlineData("HTTP://crm.example.tj", true)]
    [InlineData("https://crm.example.tj", false)]
    [InlineData("http://localhost:3000", false)]
    [InlineData("http://127.0.0.1:3000", false)]
    [InlineData("http://[::1]:3000", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("http://", false)]
    [InlineData("not a url", false)]
    public void Insecure_for_the_operator_skips_loopback_and_garbage(string? url, bool expected) =>
        Assert.Equal(expected, BackendHttp.IsInsecureForOperator(url));

    [Fact]
    public void The_log_rule_is_unchanged_and_the_divergence_is_explicit()
    {
        Assert.True(BackendHttp.IsInsecure("http://localhost:3000"));
        Assert.False(BackendHttp.IsInsecureForOperator("http://localhost:3000"));
    }

    [Fact]
    public void Running_shows_port_and_tab_count()
    {
        var a = Build(PhoneLinkStatus.Running, 47811, 2);
        Assert.Contains("работает", a.LinkText);
        Assert.Contains("47811", a.LinkText);
        Assert.Equal("Подключено вкладок: 2", a.TabsText);
    }

    [Theory]
    [InlineData(PhoneLinkStatus.NotStarted, "не запущена")]
    [InlineData(PhoneLinkStatus.WaitingForCrm, "ожидает CRM")]
    [InlineData(PhoneLinkStatus.NoOrigin, "адреса CRM")]
    [InlineData(PhoneLinkStatus.NoFreePort, "нет свободного порта")]
    [InlineData(PhoneLinkStatus.Disabled, "выключена")]
    public void Each_state_has_its_own_text(PhoneLinkStatus s, string fragment)
    {
        var a = Build(s);
        Assert.Contains(fragment, a.LinkText);
        Assert.Null(a.TabsText);
    }

    [Fact]
    public void No_free_port_names_the_range()
    {
        var a = Build(PhoneLinkStatus.NoFreePort);
        Assert.Contains("LinkPortRange", a.LinkText);
        Assert.Contains("47810", a.LinkText);
        Assert.Contains("47829", a.LinkText);
    }

    [Fact]
    public void Disabled_in_settings_wins_over_whatever_the_service_says() =>
        Assert.Contains("выключена", Build(PhoneLinkStatus.NotStarted, enabled: false).LinkText);

    [Fact]
    public void Version_is_shown_as_is_and_the_warning_follows_the_url()
    {
        Assert.Equal("Версия: 1.0.39.0", Build(PhoneLinkStatus.Running, 1).Version);
        Assert.False(Build(PhoneLinkStatus.Running, 1).ShowInsecureWarning);
        var bad = Build(PhoneLinkStatus.Running, 1, url: "http://crm.example.tj");
        Assert.True(bad.ShowInsecureWarning);
        Assert.Contains("без шифрования", bad.InsecureText);
    }
}
