using System.Text.Json.Nodes;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class PhoneLinkRulesTests
{
    private static readonly JsonNode Fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "phone-link-v1.json")))!;
    private static IEnumerable<object[]> Rows(string section) =>
        Fixture[section]!.AsArray().Select((n, i) => new object[] { i, n!.ToJsonString() });

    public static IEnumerable<object[]> Dial() => Rows("dialNumbers");
    public static IEnumerable<object[]> Origins() => Rows("origins");
    public static IEnumerable<object[]> Hosts() => Rows("hosts");
    public static IEnumerable<object[]> Versions() => Rows("appVersions");

    [Theory, MemberData(nameof(Dial))]
    public void Dial_number_is_normalized_strictly(int _, string row)
    {
        var n = JsonNode.Parse(row)!;
        Assert.Equal(n["normalized"]?.GetValue<string>(), PhoneLinkRules.NormalizeDialNumber(n["input"]!.GetValue<string>()));
    }

    [Theory, MemberData(nameof(Origins))]
    public void Origin_is_compared_exactly(int _, string row)
    {
        var n = JsonNode.Parse(row)!;
        var allowed = n["allowed"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        Assert.Equal(n["match"]!.GetValue<bool>(), PhoneLinkRules.OriginMatches(allowed, n["origin"]?.GetValue<string>()));
    }

    [Theory, MemberData(nameof(Hosts))]
    public void Host_must_be_loopback_with_our_port(int _, string row) // строки с пробелом по краям проверяются ТОЛЬКО здесь: рукопожатие обрезает значение заголовка (OWS), см. 4.1
    {
        var n = JsonNode.Parse(row)!;
        Assert.Equal(n["ok"]!.GetValue<bool>(), PhoneLinkRules.HostMatches(n["host"]?.GetValue<string>(), n["port"]!.GetValue<int>()));
    }

    [Theory, MemberData(nameof(Versions))]
    public void Versions_compare_by_numeric_parts(int _, string row)
    {
        var n = JsonNode.Parse(row)!;
        Assert.Equal(n["cmp"]?.GetValue<int>(), PhoneLinkRules.CompareVersions(n["a"]!.GetValue<string>(), n["b"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("1234567\n")]            // .NET `$` совпал бы перед завершающим \n — нужен \z
    [InlineData("١٢٣٤٥٦٧٨")]            // `\d` в .NET принимает арабо-индийские цифры — нужен [0-9]
    [InlineData("+992\u2003931234567")]  // другие пробельные символы не снимаются
    public void Dial_traps_stay_closed(string input) => Assert.Null(PhoneLinkRules.NormalizeDialNumber(input));

    [Fact]
    public void Origin_comparison_is_ordinal_not_culture_sensitive() =>
        Assert.False(PhoneLinkRules.OriginMatches(new[] { "https://crm.example.tj" }, "https://CRM.example.tj"));

    [Theory]
    [InlineData("Qm9v1k2L3m4N5o6P7q8R9s", true)]
    [InlineData("short", false)]
    [InlineData("has space 0123456789ab", false)]
    [InlineData("0123456789012345678901234567890123", false)]
    public void LinkId_shape(string value, bool ok) => Assert.Equal(ok, PhoneLinkRules.IsLinkId(value));

    [Theory]
    [InlineData("Zk3pQ7wX9mB2nV5cL8dH1a", true)]
    [InlineData("short", false)]
    [InlineData("has space 0123456789abcdef", false)]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123456789", false)]
    public void Confirm_shape(string value, bool ok) => Assert.Equal(ok, PhoneLinkRules.IsConfirm(value));

    [Theory]
    [InlineData("aaaa.bbbb.cccc", true)]
    [InlineData("a.b.c", false)]
    [InlineData("aaaa.bbbb.cccc.dddd", false)]
    [InlineData("aaaa.bbbb.cccc\n", false)]
    [InlineData("aaaa bbbb.cccc.dddd", false)]
    [InlineData("", false)]
    public void Token_shape(string value, bool ok) => Assert.Equal(ok, PhoneLinkRules.IsTokenShape(value));

    [Theory]
    [InlineData("op-34", true)] [InlineData("support", true)] [InlineData("a.b_c-d", true)]
    [InlineData("op-34@evil.example", false)] [InlineData("", false)] [InlineData("a b", false)]
    public void Transfer_target_shape(string value, bool ok) => Assert.Equal(ok, PhoneLinkRules.IsTransferTarget(value));
}
