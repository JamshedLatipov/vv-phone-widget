using System.Text.RegularExpressions;

namespace OrbitalSIP.Services.PhoneLink;

/// <summary>Правила протокола П.5. Любая правка — вместе с CRM (libs/shared/src/types/phone-link.types.ts) и фикстурой.</summary>
public static class PhoneLinkRules
{
    private const RegexOptions Opt = RegexOptions.CultureInvariant;
    private static readonly Regex Dial = new(@"^\+?[0-9]{3,20}\z", Opt);
    private static readonly Regex LinkId = new(@"^[A-Za-z0-9_-]{16,32}\z", Opt);
    private static readonly Regex TokenShape = new(@"^[A-Za-z0-9_-]{4,2048}\.[A-Za-z0-9_-]{4,2048}\.[A-Za-z0-9_-]{4,2048}\z", Opt);
    private static readonly Regex Confirm = new(@"^[A-Za-z0-9_-]{22,64}\z", Opt);
    private static readonly Regex AppVersion = new(@"^[0-9A-Za-z.\-+]{1,32}\z", Opt);
    private static readonly Regex CommandId = new(@"^[A-Za-z0-9_-]{1,64}\z", Opt);
    private static readonly Regex TransferTarget = new(@"^[A-Za-z0-9_.-]{1,64}\z", Opt);

    public static bool IsLinkId(string v) => LinkId.IsMatch(v);
    public static bool IsConfirm(string v) => Confirm.IsMatch(v);
    /// <summary>Три сегмента base64url через точку (JWT), всего не больше 4096 символов — проверка до обращения в CRM.</summary>
    public static bool IsTokenShape(string v) => v.Length <= PhoneLinkConstants.MaxTokenChars && TokenShape.IsMatch(v);
    public static bool IsAppVersion(string v) => AppVersion.IsMatch(v);
    public static bool IsCommandId(string v) => CommandId.IsMatch(v);
    public static bool IsTransferTarget(string v) => TransferTarget.IsMatch(v);

    /// <summary>
    /// Убираются ТОЛЬКО пробел, NBSP, дефис и скобки; остаток обязан целиком быть `^\+?[0-9]{3,20}$`.
    /// Не «чинит» вход (в отличие от Program.NormalizeNumber): `123@evil.example`, `sip:100`, `*123#`, буквы → null.
    /// </summary>
    public static string? NormalizeDialNumber(string input)
    {
        var cleaned = input.Replace(" ", "").Replace("\u00a0", "").Replace("-", "").Replace("(", "").Replace(")", "");
        return Dial.IsMatch(cleaned) ? cleaned : null;
    }

    /// <summary>Точное посимвольное равенство; нет заголовка — отказ. Не StartsWith, не суффикс, не без учёта регистра.</summary>
    public static bool OriginMatches(IReadOnlyCollection<string> allowed, string? origin) =>
        origin is not null && allowed.Any(a => string.Equals(a, origin, StringComparison.Ordinal));

    /// <summary>`127.0.0.1:port` или `localhost:port` без учёта регистра; ничего лишнего.</summary>
    public static bool HostMatches(string? host, int port)
    {
        if (host is null) return false;
        var h = host.ToLowerInvariant();
        return h == $"127.0.0.1:{port}" || h == $"localhost:{port}";
    }

    /// <summary>
    /// "min-max" strictly inside 47810-47829 (the CRM refuses any other port in `register` and the tab does not look
    /// there), min &lt;= max. Anything else is not a usable range.
    /// </summary>
    public static bool TryParsePortRange(string? text, out PortRange range)
    {
        range = PortRange.Default;
        if (text is null) return false;
        var parts = text.Trim().Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var min)
            || !int.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var max)) return false;
        if (min < PhoneLinkConstants.PortMin || max > PhoneLinkConstants.PortMax || min > max) return false;
        range = new PortRange(min, max);
        return true;
    }

    /// <summary>The configured sub-range, or the default one when the text is not usable.</summary>
    public static PortRange ParsePortRange(string? text) => TryParsePortRange(text, out var r) ? r : PortRange.Default;

    /// <summary>-1/0/1 по числовым частям до первого `+`/`-`; null — версия нечитаема.</summary>
    public static int? CompareVersions(string a, string b)
    {
        static int[]? Parts(string v)
        {
            var core = v.Split('+', '-')[0].Split('.');
            return core.All(p => p.Length > 0 && p.All(c => c is >= '0' and <= '9')) ? core.Select(int.Parse).ToArray() : null;
        }
        var x = Parts(a); var y = Parts(b);
        if (x is null || y is null) return null;
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var d = (i < x.Length ? x[i] : 0) - (i < y.Length ? y[i] : 0);
            if (d != 0) return d < 0 ? -1 : 1;
        }
        return 0;
    }
}
