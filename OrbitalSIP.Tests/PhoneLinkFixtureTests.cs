using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class PhoneLinkFixtureTests
{
    /// <summary>Та же сумма стоит в libs/shared/src/types/phone-link.types.vitest.ts (CRM): расхождение копий краснит обе стороны.</summary>
    private const string FixtureSha256 = "a3744c68b170b33f15c1d28f319fba5888b1a59daded8c19b9e3e9f66adc4573";

    private static readonly string Raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "phone-link-v1.json"));
    private static readonly JsonNode Fixture = JsonNode.Parse(Raw)!;

    public static IEnumerable<object[]> Cases(string group, string kind) =>
        Fixture[group]![kind]!.AsArray().Select(c => new object[] { c!["name"]!.GetValue<string>(), c["frame"]!.ToJsonString() });

    [Fact]
    public void Fixture_is_the_exact_file_both_sides_agree_on()
    {
        var lf = Raw.Replace("\r\n", "\n");
        Assert.Equal(FixtureSha256, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lf))).ToLowerInvariant());
    }

    public static IEnumerable<object[]> ServerValid() => Cases("serverFrames", "valid");
    public static IEnumerable<object[]> ServerInvalid() => Cases("serverFrames", "invalid");
    public static IEnumerable<object[]> ClientValid() => Cases("clientFrames", "valid");
    public static IEnumerable<object[]> ClientInvalid() => Cases("clientFrames", "invalid");

    [Theory, MemberData(nameof(ServerValid))]
    public void Server_frame_survives_parse_and_serialize(string name, string json)
    {
        Assert.True(PhoneLinkProtocol.TryParseServerFrame(json, out var frame), name);
        var again = PhoneLinkProtocol.Serialize(frame!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(again)), $"{name}: {again}");
    }

    [Theory, MemberData(nameof(ServerInvalid))]
    public void Server_frame_that_breaks_the_rules_is_refused(string name, string json) =>
        Assert.False(PhoneLinkProtocol.TryParseServerFrame(json, out _), name);

    [Theory, MemberData(nameof(ClientValid))]
    public void Client_frame_parses(string name, string json) =>
        Assert.True(PhoneLinkProtocol.TryParseClientFrame(json, out var frame, out _) && frame is not null, name);

    [Theory, MemberData(nameof(ClientInvalid))]
    public void Client_frame_that_breaks_the_rules_is_refused(string name, string json) =>
        Assert.False(PhoneLinkProtocol.TryParseClientFrame(json, out _, out _), name);

    [Fact]
    public void Unknown_command_with_a_valid_id_is_classified_so_the_session_can_answer_unsupported()
    {
        Assert.False(PhoneLinkProtocol.TryParseClientFrame("""{"v":1,"type":"cmd.reboot","id":"c-9"}""", out _, out var error));
        Assert.Equal(PhoneLinkParseError.UnknownCommand, error!.Kind);
        Assert.Equal("c-9", error.Id);
    }

    [Fact]
    public void Known_command_with_bad_fields_is_classified_bad_args_and_keeps_its_id()
    {
        Assert.False(PhoneLinkProtocol.TryParseClientFrame("""{"v":1,"type":"cmd.hold","id":"c-2"}""", out _, out var error));
        Assert.Equal(PhoneLinkParseError.BadArgs, error!.Kind);
        Assert.Equal("c-2", error.Id);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"v":2,"type":"ping","t":1}""")]
    [InlineData("""{"v":1,"type":"cmd.hangup","id":"bad id"}""")]
    public void Garbage_is_malformed_and_carries_no_id(string json)
    {
        Assert.False(PhoneLinkProtocol.TryParseClientFrame(json, out _, out var error));
        Assert.Equal(PhoneLinkParseError.Malformed, error!.Kind);
        Assert.Null(error.Id);
    }
}
