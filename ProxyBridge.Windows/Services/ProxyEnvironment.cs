using System.Net;
using Microsoft.Win32;

namespace ProxyBridge.Windows.Services;

/// <summary>
/// Переменные окружения HTTP_PROXY / HTTPS_PROXY / ALL_PROXY / NO_PROXY для текущего пользователя.
///
/// Зачем это нужно: системный прокси Windows (WinINET) читают браузеры, но не читают
/// Node/Bun/Electron-приложения — opencode, git, npm, docker, pip. Они смотрят только
/// на переменные окружения. Поэтому при подключении мы выставляем их автоматически,
/// а при отключении — возвращаем то, что было до нас.
///
/// Важно про регистр: Bun (на чём написан opencode) читает только НИЖНИЙ регистр
/// (http_proxy / https_proxy) — с HTTP_PROXY он всё равно идёт мимо прокси.
/// Поэтому lowercase — основные, а верхний регистр ставим тоже: его читают git, npm, curl.
///
/// Переменные пишутся в HKCU\Environment, поэтому «зацепить» их может только процесс,
/// запущенный после этого (новый терминал, свежий opencode). Уже запущенные
/// приложения переменные не подхватывают — это особенность Windows, а не ошибка.
/// </summary>
internal static class ProxyEnvironment
{
    private const string EnvironmentKeyPath = @"Environment";
    private const string OwnKeyPath = @"Software\ProxyBridge";
    private const string OwnedEnvValue = "OwnedEnv";
    private const string BackupKeyPath = @"Software\ProxyBridge\EnvBackup";
    private const string BackupSavedValue = "Saved";

    // Порядок важен: сначала нижний регистр (его читает Bun/opencode), потом верхний.
    private static readonly string[] ProxyVariables =
    [
        "http_proxy",
        "https_proxy",
        "all_proxy",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "no_proxy",
        "NO_PROXY",
    ];

    // Что было до нас — чтобы вернуть как было, а не просто стереть.
    // Дублируется в реестре (EnvBackup), чтобы пережить жёсткое завершение процесса.
    private static readonly Dictionary<string, string?> _previous = [];
    private static int _applied;

    /// <summary>
    /// Убирает переменные прокси, оставшиеся от ПРЕДЫДУЩЕГО запуска (например, после
    /// жёсткого taskkill /F — тогда Restore не успел отработать), и возвращает
    /// значения, которые были до нас.
    ///
    /// Без этого opencode и git продолжают стучаться в старый IP телефона, которого
    /// в сети уже нет, и «не подключаются» без видимых причин.
    ///
    /// Точный адрес, который мы выставляли, хранится в HKCU\Software\ProxyBridge\OwnedEnv,
    /// поэтому удаляем только свои значения — даже если порт не 9000. Чужие прокси
    /// (корпоративный, VPN) возвращаются из EnvBackup.
    /// </summary>
    public static bool ClearOrphanedVariables()
    {
        try
        {
            var owned = ReadOwnedEnv();

            using var key = Registry.CurrentUser.OpenSubKey(EnvironmentKeyPath, writable: true);
            if (key is null) return false;

            var changed = false;

            foreach (var name in ProxyVariables)
            {
                var value = key.GetValue(name) as string;
                if (string.IsNullOrWhiteSpace(value)) continue;

                bool isOurs;
                if (name is "no_proxy" or "NO_PROXY")
                {
                    isOurs = IsOurNoProxy(value);
                }
                else if (owned is not null)
                {
                    // Точное совпадение с адресом из прошлой сессии.
                    isOurs = string.Equals(value, owned, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    // Совместимость со старой версией: порт был только 9000,
                    // а адрес — приватный IP телефона.
                    isOurs = LooksLikeOurProxy(value, null);
                }

                if (!isOurs) continue;

                key.DeleteValue(name, throwOnMissingValue: false);
                changed = true;
            }

            // Возвращаем то, что было до нас. Если резервной копии нет — ничего не делаем.
            if (RestoreBackup(key)) changed = true;

            // Запись об адресе больше не нужна — переменные сняты.
            if (owned is not null) SaveOwnedEnv(null);

            if (changed)
            {
                BroadcastEnvironmentChange();
                return true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] ClearOrphanedVariables: {ex.Message}");
        }

        return false;
    }

    private static string? ReadOwnedEnv()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(OwnKeyPath);
            return key?.GetValue(OwnedEnvValue) as string;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveOwnedEnv(string? proxyUrl)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(OwnKeyPath);
            if (key is null) return;

            if (string.IsNullOrWhiteSpace(proxyUrl))
                key.DeleteValue(OwnedEnvValue, throwOnMissingValue: false);
            else
                key.SetValue(OwnedEnvValue, proxyUrl, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] SaveOwnedEnv: {ex.Message}");
        }
    }

    /// <summary>
    /// Ставит переменные прокси для пользователя. Значение должно быть вида http://host:port.
    /// </summary>
    public static void Apply(string host, int port)
    {
        var proxy = $"http://{host}:{port}";
        var noProxy = "localhost,127.0.0.1,::1";

        using var key = Registry.CurrentUser.OpenSubKey(EnvironmentKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть ключ Environment.");

        // Сначала запоминаем исходные значения (в реестре — чтобы пережить crash),
        // только потом затираем их своими.
        SaveBackupOnce(key);

        foreach (var name in ProxyVariables)
        {
            var value = name is "NO_PROXY" or "no_proxy" ? noProxy : proxy;

            // Запоминаем прежнее значение только один раз (при первом применении),
            // иначе повторный Apply перезаписал бы «эталон» на наше же значение.
            if (!_previous.ContainsKey(name))
                _previous[name] = key.GetValue(name) as string;

            key.SetValue(name, value, RegistryValueKind.String);
        }

        Interlocked.Exchange(ref _applied, 1);

        // Запоминаем точный адрес, чтобы после аварийного завершения убрать
        // из окружения именно его, а не любой чужой прокси.
        SaveOwnedEnv(proxy);

        BroadcastEnvironmentChange();
    }

    /// <summary>
    /// Возвращает переменные к состоянию до Apply. Если переменной раньше не было — удаляем её.
    /// </summary>
    public static void Restore()
    {
        var applied = Interlocked.Exchange(ref _applied, 0) == 1;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(EnvironmentKeyPath, writable: true);
            if (key is null) return;

            var restored = RestoreBackup(key);

            if (!restored && applied)
            {
                // Резервная копия недоступна (не смогли записать) — используем память.
                foreach (var (name, previous) in _previous)
                {
                    if (previous is null)
                        key.DeleteValue(name, throwOnMissingValue: false);
                    else
                        key.SetValue(name, previous, RegistryValueKind.String);
                }
            }

            _previous.Clear();
            SaveOwnedEnv(null);

            if (applied || restored) BroadcastEnvironmentChange();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] ProxyEnvironment.Restore: {ex.Message}");
        }
    }

    /// <summary>
    /// ПРИНУДИТЕЛЬНАЯ очистка переменных прокси из HKCU\Environment — независимо от
    /// того, ставили ли мы их в этом запуске. Это «красная кнопка» для кнопки сброса:
    /// работает даже если приложение было перезапущено, убито или переменные
    /// остались от прошлой сессии с телефоном. Прежние значения возвращаются из EnvBackup.
    ///
    /// expectedProxy != null — удаляем только это точное значение (наш текущий адрес),
    /// чтобы не стереть чужой корпоративный прокси. null — удаляем только наши значения
    /// (OwnedEnv или легаси http://&lt;private-ip&gt;:9000); чужие прокси не трогаем.
    ///
    /// Возвращает число удалённых наших переменных.
    /// </summary>
    public static int ForceClear(string? expectedProxy = null)
    {
        var removed = 0;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(EnvironmentKeyPath, writable: true);
            if (key is null) return 0;

            var owned = ReadOwnedEnv();

            foreach (var name in ProxyVariables)
            {
                // no_proxy — это список исключений, а не адрес: убираем тоже,
                // но только если он совпадает с нашим шаблоном.
                var value = key.GetValue(name) as string;
                if (string.IsNullOrWhiteSpace(value)) continue;

                bool isOurs;
                if (name is "no_proxy" or "NO_PROXY")
                {
                    isOurs = IsOurNoProxy(value);
                }
                else if (expectedProxy is not null)
                {
                    isOurs = string.Equals(value, expectedProxy, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    isOurs = LooksLikeOurProxy(value, owned);
                }

                if (!isOurs) continue;

                key.DeleteValue(name, throwOnMissingValue: false);
                removed++;
            }

            var restored = RestoreBackup(key);

            _previous.Clear();
            Interlocked.Exchange(ref _applied, 0);

            if (removed > 0 || restored)
            {
                SaveOwnedEnv(null);
                BroadcastEnvironmentChange();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] ForceClear: {ex.Message}");
        }

        return removed;
    }

    /// <summary>
    /// Сохраняет исходные значения всех наших переменных один раз — до первой записи.
    /// Повторный Apply не должен затирать резервную копию нашими же значениями.
    /// </summary>
    private static void SaveBackupOnce(RegistryKey environmentKey)
    {
        try
        {
            using var backup = Registry.CurrentUser.CreateSubKey(BackupKeyPath);
            if (backup is null) return;

            if (backup.GetValue(BackupSavedValue) is int saved && saved == 1) return;

            foreach (var name in ProxyVariables)
            {
                if (environmentKey.GetValue(name) is string value)
                    backup.SetValue(name, value, RegistryValueKind.String);
                else
                    backup.DeleteValue(name, throwOnMissingValue: false);
            }

            // Маркер — последним: неполная копия не должна считаться готовой.
            backup.SetValue(BackupSavedValue, 1, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] SaveBackupOnce: {ex.Message}");
        }
    }

    /// <summary>
    /// Возвращает значения из EnvBackup и удаляет резервную копию. false — копии нет.
    /// </summary>
    private static bool RestoreBackup(RegistryKey environmentKey)
    {
        try
        {
            var exists = false;

            using (var backup = Registry.CurrentUser.OpenSubKey(BackupKeyPath))
            {
                if (backup?.GetValue(BackupSavedValue) is not int saved || saved != 1)
                    return false;

                exists = true;

                foreach (var name in ProxyVariables)
                {
                    if (backup.GetValue(name) is string value)
                        environmentKey.SetValue(name, value, RegistryValueKind.String);
                    else
                        environmentKey.DeleteValue(name, throwOnMissingValue: false);
                }
            }

            if (exists)
                Registry.CurrentUser.DeleteSubKeyTree(BackupKeyPath, throwOnMissingSubKey: false);

            return exists;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] RestoreBackup: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Похоже ли значение на наш прокси: точное совпадение с OwnedEnv или
    /// легаси-адрес http://&lt;private-ip&gt;:9000 от старых сборок.
    /// Чужой корпоративный прокси (обычно 8080/3128) под это не попадает.
    /// </summary>
    private static bool LooksLikeOurProxy(string value, string? owned)
    {
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(owned) && string.Equals(value, owned, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.Port != 9000) return false;
        if (!IPAddress.TryParse(uri.Host, out var ip)) return false;

        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;

        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>
    /// true — значение no_proxy выставлено нами. Кроме актуального списка исключений
    /// распознаём кривое значение "://:" от старых сборок, иначе оно остаётся навсегда.
    /// </summary>
    private static bool IsOurNoProxy(string value) =>
        value == "localhost,127.0.0.1,::1" || value == "://:";

    /// <summary>
    /// Сообщает запущенным программам, что окружение изменилось (WM_SETTINGCHANGE).
    /// Уже запущенные процессы это всё равно не подхватывают, но новые — да.
    /// </summary>
    private static void BroadcastEnvironmentChange()
    {
        try
        {
            NativeMethods.SendMessageTimeout(
                new IntPtr(0xffff), // HWND_BROADCAST
                0x001A,            // WM_SETTINGCHANGE
                new IntPtr(0),
                "Environment",
                0x0002,            // SMTO_ABORTIFHUNG
                2000,
                out _);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ProxyBridge] BroadcastEnvironmentChange: {ex.Message}");
        }
    }
}
