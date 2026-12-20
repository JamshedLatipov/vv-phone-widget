using OrbitalSIP.Services.PhoneLink;

namespace OrbitalSIP.Services;

/// <summary>What the "About" block of the settings screen shows. Pure: texts come through <c>get(key, russianDefault)</c>.</summary>
public sealed record AboutInfo(string Version, string LinkText, string? TabsText, bool ShowInsecureWarning, string InsecureText)
{
    public static AboutInfo Build(string version, string backendUrl, PhoneLinkStatus link, int? port, int tabs,
        bool linkEnabled, PortRange ports, Func<string, string, string>? get = null)
    {
        get ??= (key, fallback) => I18nService.Instance.Get(key, fallback);
        string T(string key, string fallback, params object[] args) => string.Format(get(key, fallback), args);

        var status = !linkEnabled ? PhoneLinkStatus.Disabled : link;
        string? tabsText = null;
        string text;
        switch (status)
        {
            case PhoneLinkStatus.Running:
                text = T("AboutLinkRunning", "Связь с CRM: работает, порт {0}", port?.ToString() ?? "-");
                tabsText = T("AboutLinkTabs", "Подключено вкладок: {0}", tabs);
                break;
            case PhoneLinkStatus.WaitingForCrm:
                text = T("AboutLinkWaitingCrm", "Связь с CRM: ожидает CRM"); break;
            case PhoneLinkStatus.NoOrigin:
                text = T("AboutLinkNoOrigin", "Связь с CRM: нет адреса CRM — обратитесь к администратору"); break;
            case PhoneLinkStatus.NoFreePort:
                text = T("AboutLinkNoFreePort", "Связь с CRM: нет свободного порта — закройте лишнее ПО или смените диапазон LinkPortRange (сейчас {0}–{1})", ports.Min, ports.Max); break;
            case PhoneLinkStatus.Disabled:
                text = T("AboutLinkDisabled", "Связь с CRM: выключена в настройках приложения"); break;
            default:
                text = T("AboutLinkNotStarted", "Связь с CRM: не запущена"); break;
        }

        return new AboutInfo(
            T("AboutVersion", "Версия: {0}", version), text, tabsText,
            BackendHttp.IsInsecureForOperator(backendUrl),
            get("AboutInsecureWarning", "Адрес сервера задан без шифрования (http://). Пароль и ключи передаются открыто. Свяжитесь с администратором."));
    }
}
