using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace OrbitalSIP.Tests;

public class InstallerSchemeTests
{
    private static string InstallerFile(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "installer", name))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "installer", name);
    }

    private static readonly Regex Subkey = new(@"Subkey:\s*""Software\\Classes\\proffi-phone", RegexOptions.IgnoreCase);

    [Fact]
    public void Inno_has_the_four_values_and_the_open_command()
    {
        var text = File.ReadAllText(InstallerFile("OrbitalSIP.iss"));
        Assert.Equal(4, Subkey.Matches(text).Count);
        // Inno doubles every quote inside a string: """{app}\{#MyAppExeName}"" --open ""%1"""
        Assert.Contains("{#MyAppExeName}\"\" --open \"\"%1\"\"\"", text);
        Assert.Contains("uninsdeletekey", text[Subkey.Match(text).Index..]);
        Assert.DoesNotContain("ВПИСАТЬ", text);
        Assert.DoesNotContain("<СГЕНЕРИРОВАННЫЙ", text);
    }

    [Fact]
    public void Wix_is_valid_xml_has_the_four_values_and_a_unique_guid()
    {
        var path = InstallerFile("OrbitalSIP.wxs");
        var doc = XDocument.Load(path);                                     // (b) valid XML
        var component = doc.Descendants().Single(e => e.Name.LocalName == "Component" && (string?)e.Attribute("Id") == "PhoneLinkScheme");
        var values = component.Elements().Where(e => e.Name.LocalName == "RegistryValue").ToList();
        Assert.Equal(4, values.Count);
        Assert.All(values, v => Assert.StartsWith(@"Software\Classes\proffi-phone", (string)v.Attribute("Key")!));
        Assert.Contains(values, v => ((string?)v.Attribute("Value"))!.Contains("--open"));

        Assert.True(Guid.TryParse((string?)component.Attribute("Guid"), out var guid));
        Assert.NotEqual(Guid.Empty, guid);
        var others = doc.Descendants().Where(e => e != component).Select(e => (string?)e.Attribute("Guid")).Where(g => g is not null && g != "*").ToList();
        Assert.DoesNotContain(guid.ToString(), others, StringComparer.OrdinalIgnoreCase);

        Assert.Contains(doc.Descendants(), e => e.Name.LocalName == "ComponentRef" && (string?)e.Attribute("Id") == "PhoneLinkScheme");
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("ВПИСАТЬ", text);
        Assert.DoesNotContain("<СГЕНЕРИРОВАННЫЙ", text);
    }
}
