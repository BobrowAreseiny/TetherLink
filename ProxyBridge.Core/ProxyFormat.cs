using System.Net;

namespace ProxyBridge.Core;

/// <summary>
/// Формирование строки системного прокси и проверка адреса.
///
/// Зачем отдельный класс: раньше в реестр Windows попадала строка
/// «http=127.0.0.1 (через adb):9000» — в настройки уезжал текст для интерфейса.
/// Chromium разбирал «127.0.0.1 (через adb)» как имя хоста, DNS не находил его,
/// и пользователь видел «хост неизвестен». Теперь адрес проверяется до записи.
/// </summary>
public static class ProxyFormat
{
    /// <summary>Строка для HKCU\...\Internet Settings\ProxyServer.</summary>
    public static string BuildServerString(string host, int port)
    {
        if (!IsValidHost(host))
            throw new ArgumentException($"Некорректный адрес прокси: «{host}»", nameof(host));

        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), $"Некорректный порт: {port}");

        return $"http={host}:{port};https={host}:{port}";
    }

    /// <summary>
    /// Годится ли строка как адрес прокси: IPv4/IPv6 или доменное имя.
    /// Пробелы, скобки и прочие пояснения — недопустимы.
    /// </summary>
    public static bool IsValidHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        var value = host.Trim();
        if (value.Length == 0) return false;

        // Никаких пробелов и скобок: это уже не адрес, а подпись для человека.
        if (value.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or ';' or '=')) return false;

        if (IPAddress.TryParse(value, out _)) return true;

        // Доменное имя: буквы/цифры/дефис/точки, без ведущего/хвостового дефиса.
        if (!value.Contains('.')) return false;
        foreach (var label in value.Split('.'))
        {
            if (label.Length is 0 or > 63) return false;
            if (label.StartsWith('-') || label.EndsWith('-')) return false;
            if (label.Any(c => !char.IsLetterOrDigit(c) && c != '-')) return false;
        }

        return true;
    }
}
