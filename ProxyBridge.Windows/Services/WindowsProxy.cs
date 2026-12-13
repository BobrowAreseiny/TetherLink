using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ProxyBridge.Windows.Services;

/// <summary>
/// Системный прокси Windows (HKCU\...\Internet Settings) + немедленное уведомление WinINet.
/// HKCU — без прав администратора.
///
/// Перед включением нашего прокси сохраняем прежние настройки в HKCU\Software\ProxyBridge.
/// При отключении возвращаем их: если у пользователя был корпоративный прокси или PAC,
/// он не должен потеряться после раздачи интернета с телефона.
/// </summary>
internal static class WindowsProxy
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string Override = "<local>;localhost;127.*;10.*;172.16.*;192.168.*";

    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    /// <summary>Включён ли системный прокси WinINET прямо сейчас.</summary>
    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue("ProxyEnable") is int v && v == 1;
        }
    }

    /// <summary>Задан ли PAC-файл (режим автонастройки).</summary>
    public static bool PacEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return !string.IsNullOrWhiteSpace(key?.GetValue("AutoConfigURL") as string);
        }
    }

    /// <summary>Порт системного прокси (0, если не настроен или это PAC).</summary>
    public static int ServerPort
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key?.GetValue("ProxyServer") is not string server) return 0;

            foreach (var part in server.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var value = part.Contains('=') ? part[(part.IndexOf('=') + 1)..] : part;
                var colon = value.LastIndexOf(':');
                if (colon > 0 && int.TryParse(value[(colon + 1)..], out var port)) return port;
            }

            return 0;
        }
    }

    /// <summary>
    /// Хост системного прокси (пусто, если не настроен или это PAC).
    /// Важно: прокси живёт на телефоне в точке доступа, поэтому хост — не 127.0.0.1,
    /// и проверять доступность нужно именно по нему.
    /// </summary>
    public static string ServerHost
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key?.GetValue("ProxyServer") is not string server) return string.Empty;

            foreach (var part in server.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var value = part.Contains('=') ? part[(part.IndexOf('=') + 1)..] : part;
                var colon = value.LastIndexOf(':');
                var host = colon > 0 ? value[..colon] : value;
                if (!string.IsNullOrWhiteSpace(host)) return host.Trim();
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// Есть ли сохранённые настройки, которые были до нас.
    /// </summary>
    public static bool HasSavedPrevious
    {
        get
        {
            using var own = Registry.CurrentUser.OpenSubKey(OwnKeyPath);
            return own?.GetValue(PreviousSavedValue) is int saved && saved == 1;
        }
    }

    /// <summary>Включает статический прокси. Хост может быть не только 127.0.0.1 (например, IP телефона в сети).</summary>
    public static void Enable(string proxyServer)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть ключ Internet Settings.");

        // Если наш прокси не активен, любые сохранённые «прежние» настройки — от
        // прошлой сессии и уже неактуальны. Не перезаписываем ими текущее состояние.
        if (!IsOursActive())
            ClearPrevious();

        SavePreviousOnce(key);

        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", proxyServer, RegistryValueKind.String);
        key.SetValue("ProxyOverride", Override, RegistryValueKind.String);
        ClearPac(key);
        Refresh();
    }

    /// <summary>Выключает системный прокси и убирает PAC, не трогая сохранённые прежние настройки.</summary>
    public static void Disable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть ключ Internet Settings.");

        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        ClearPac(key);
        Refresh();
    }

    /// <summary>
    /// Возвращает системный прокси к состоянию до нашего включения. Если прежних
    /// настроек нет (первый запуск), просто выключает прокси — как раньше.
    /// </summary>
    public static void RestorePrevious()
    {
        try
        {
            using (var own = Registry.CurrentUser.OpenSubKey(OwnKeyPath, writable: true))
            using (var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true))
            {
                if (key is not null)
                {
                    if (own?.GetValue(PreviousSavedValue) is int saved && saved == 1)
                        ApplyPrevious(own, key);
                    else
                        DisableCore(key);
                }
            }

            ClearOwned();
            Refresh();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] RestorePrevious: {ex.Message}");

            // Даже если реестр не дал восстановить прежние значения, прокси
            // не должен остаться включённым на мёртвый адрес телефона.
            try
            {
                Disable();
                ClearOwned();
            }
            catch
            {
                // ничего больше сделать нельзя
            }
        }
    }

    // ---- Память о том, что включили именно мы ----
    // Нужна, чтобы после аварийного завершения (taskkill) вернуть настройки,
    // даже если прокси указывал не на 127.0.0.1, а на телефон в сети.

    private const string OwnKeyPath = @"Software\ProxyBridge";
    private const string OwnedProxyValue = "OwnedProxy";
    private const string OwnedPacValue = "OwnedPac";

    private const string PreviousSavedValue = "PreviousSaved";
    private const string PreviousEnableValue = "PreviousProxyEnable";
    private const string PreviousServerValue = "PreviousProxyServer";
    private const string PreviousOverrideValue = "PreviousProxyOverride";
    private const string PreviousPacValue = "PreviousAutoConfigUrl";

    /// <summary>Запоминает включённый нами прокси, чтобы потом откатить его при аварии.</summary>
    public static void SaveOwned(string? proxyServer, string? pacUrl)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(OwnKeyPath);
            if (key is null) return;

            if (string.IsNullOrWhiteSpace(proxyServer)) key.DeleteValue(OwnedProxyValue, throwOnMissingValue: false);
            else key.SetValue(OwnedProxyValue, proxyServer, RegistryValueKind.String);

            if (string.IsNullOrWhiteSpace(pacUrl)) key.DeleteValue(OwnedPacValue, throwOnMissingValue: false);
            else key.SetValue(OwnedPacValue, pacUrl, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] SaveOwned: {ex.Message}");
        }
    }

    /// <summary>Забывает про наши настройки и сохранённое прежнее состояние.</summary>
    public static void ClearOwned()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(OwnKeyPath, writable: true);
            if (key is null) return;

            foreach (var name in new[]
                     {
                         OwnedProxyValue, OwnedPacValue, PreviousSavedValue, PreviousEnableValue,
                         PreviousServerValue, PreviousOverrideValue, PreviousPacValue,
                     })
                key.DeleteValue(name, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] ClearOwned: {ex.Message}");
        }
    }

    /// <summary>
    /// Включён ли сейчас ровно тот прокси/PAC, который включали мы сами.
    /// true — значит его можно безопасно выключить (наши настройки, а не чужие).
    /// </summary>
    public static bool IsOursActive()
    {
        try
        {
            using var own = Registry.CurrentUser.OpenSubKey(OwnKeyPath);
            if (own is null) return false;

            var ownedProxy = own.GetValue(OwnedProxyValue) as string;
            var ownedPac = own.GetValue(OwnedPacValue) as string;

            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key is null) return false;

            var currentProxy = key.GetValue("ProxyServer") as string;
            var currentPac = key.GetValue("AutoConfigURL") as string;
            var enabled = key.GetValue("ProxyEnable") is int v && v == 1;

            if (!string.IsNullOrWhiteSpace(ownedPac) && string.Equals(currentPac, ownedPac, StringComparison.OrdinalIgnoreCase))
                return true;

            return enabled
                && !string.IsNullOrWhiteSpace(ownedProxy)
                && string.Equals(currentProxy, ownedProxy, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] IsOursActive: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Похоже ли текущее включённое прокси на наше, даже если запись OwnedProxy
    /// потерялась (старая версия, ручной сброс реестра). Нужно только для «красной
    /// кнопки»: чужой корпоративный прокси она не должна выключать.
    /// </summary>
    public static bool LooksLikeOurs
    {
        get
        {
            try
            {
                if (!IsEnabled) return false;
                if (ServerPort != 9000) return false;
                if (!IPAddress.TryParse(ServerHost, out var ip) || !IsPrivate(ip)) return false;

                using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
                return string.Equals(key?.GetValue("ProxyOverride") as string, Override,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    private static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length != 4) return false;

        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>Сохраняет текущие настройки один раз — до первой записи нашего прокси.</summary>
    private static void SavePreviousOnce(RegistryKey currentKey)
    {
        using var own = Registry.CurrentUser.CreateSubKey(OwnKeyPath);
        if (own is null) return;

        if (own.GetValue(PreviousSavedValue) is int saved && saved == 1) return;

        Copy(currentKey, own, "ProxyEnable", PreviousEnableValue, RegistryValueKind.DWord);
        Copy(currentKey, own, "ProxyServer", PreviousServerValue, RegistryValueKind.String);
        Copy(currentKey, own, "ProxyOverride", PreviousOverrideValue, RegistryValueKind.String);
        Copy(currentKey, own, "AutoConfigURL", PreviousPacValue, RegistryValueKind.String);

        // Маркер ставим последним: если процесс умрёт посреди копирования,
        // неполная копия не будет принята за готовую.
        own.SetValue(PreviousSavedValue, 1, RegistryValueKind.DWord);
    }

    private static void Copy(RegistryKey source, RegistryKey target, string sourceName, string targetName, RegistryValueKind kind)
    {
        if (source.GetValue(sourceName) is null)
            target.DeleteValue(targetName, throwOnMissingValue: false);
        else if (source.GetValue(sourceName) is string text)
            target.SetValue(targetName, text, kind);
        else if (source.GetValue(sourceName) is int number)
            target.SetValue(targetName, number, kind);
    }

    /// <summary>Восстанавливает настройки, сохранённые SavePreviousOnce.</summary>
    private static void ApplyPrevious(RegistryKey own, RegistryKey key)
    {
        // Сначала адрес/исключения/PAC, и только потом флаг включения:
        // если процесс умрёт посреди восстановления, прокси не включится
        // на недонастроенный адрес.
        RestoreString(own, key, PreviousServerValue, "ProxyServer");
        RestoreString(own, key, PreviousOverrideValue, "ProxyOverride");
        RestoreString(own, key, PreviousPacValue, "AutoConfigURL");

        key.SetValue("ProxyEnable",
            own.GetValue(PreviousEnableValue) is int enabled ? enabled : 0,
            RegistryValueKind.DWord);
    }

    private static void RestoreString(RegistryKey own, RegistryKey key, string savedName, string keyName)
    {
        if (own.GetValue(savedName) is string value)
            key.SetValue(keyName, value, RegistryValueKind.String);
        else
            key.DeleteValue(keyName, throwOnMissingValue: false);
    }

    /// <summary>Убирает только сохранённое прежнее состояние, не трогая OwnedProxy/OwnedPac.</summary>
    private static void ClearPrevious()
    {
        try
        {
            using var own = Registry.CurrentUser.OpenSubKey(OwnKeyPath, writable: true);
            if (own is null) return;

            foreach (var name in new[]
                     {
                         PreviousSavedValue, PreviousEnableValue, PreviousServerValue,
                         PreviousOverrideValue, PreviousPacValue,
                     })
                own.DeleteValue(name, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] ClearPrevious: {ex.Message}");
        }
    }

    private static void DisableCore(RegistryKey key)
    {
        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        ClearPac(key);
    }

    private static void ClearPac(RegistryKey key)
    {
        if (key.GetValue("AutoConfigURL") is not null)
            key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
    }

    private static void Refresh()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
}
