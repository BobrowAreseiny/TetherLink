using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ProxyBridge.Core;

namespace ProxyBridge.Windows.Services;

/// <summary>
/// Жизненный цикл подключения на ноутбуке. Режим один — телефон в режиме точки доступа.
///
/// Правило, ради которого всё переписано: системный прокси Windows включается
/// ТОЛЬКО после того, как сквозная проверка канала прошла (TCP → SOCKS5 → CONNECT во внешний
/// мир). Пока проверка не прошла, настройки Windows не трогаются вообще, поэтому первый же
/// пакет браузера уходит в работающий туннель, а не в пустоту.
/// </summary>
internal static class ProxySession
{
    private static string _phoneHost = string.Empty;
    private static int _port;
    private static bool _running;
    private static readonly List<string> _log = [];
    private static readonly Lock _sync = new();
    private static int _proxyOwned;      // 1 = системный прокси включили мы
    private static int _ttlOwned;        // 1 = TTL=65 поставили мы и должны откатить
    private static int _envOwned;        // 1 = переменные окружения прокси поставили мы
    private static int _envSuspended;    // 1 = переменные временно сняты (телефон недоступен)
    private static int _proxySuspended;  // 1 = системный прокси временно снят (телефон недоступен)
    private static bool _systemProxyWanted; // пользователь просил ставить системный прокси
    private static int _cleanedUp;
    private static Timer? _watchdog;
    private static int _misses;
    private static int _recovering;

    public static event EventHandler? Changed;

    /// <summary>Переподключаться автоматически, если связь с телефоном пропала.</summary>
    public static bool AutoReconnect { get; set; } = true;

    /// <summary>Прокси включён, но телефон сейчас не отвечает (идёт восстановление).</summary>
    public static bool LinkLost { get; private set; }

    public static bool IsRunning => _running;

    /// <summary>Адрес прокси — ровно то, что попадает в настройки Windows.</summary>
    public static string EndpointHost => _phoneHost;

    public static int Port => _port;

    public static string LogText
    {
        get
        {
            lock (_sync) return string.Join("\n", _log.TakeLast(10));
        }
    }

    /// <summary>
    /// Подключение к точке доступа телефона.
    /// Возвращает (ok, сообщение). Пока ok = false, системный прокси не изменён ни на байт.
    /// </summary>
    public static async Task<(bool Ok, string Message)> StartAsync(
        int port,
        string phoneHost,
        bool setSystemProxy,
        bool setEnvironmentProxy = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (_running) return (true, "Соединение уже установлено");

        // Ждём, пока канал реально заработает: телефон мог ещё поднимать точку доступа
        // или приложение на нём ещё не нажало кольцо.
        //
        // Главная хитрость: адрес телефона НЕ фиксирован. Samsung при подключении клиента
        // к точке доступа может сменить и подсеть, и адрес (у вас это 10.185.189.x),
        // а старый адрес из поля ввода остаётся в приложении навсегда. Поэтому во время
        // ожидания мы каждый раз заново ищем актуальный адрес и пробуем именно его —
        // иначе приходится нажимать «Подключить» по десять раз.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        var ready = false;
        var lastMessage = "Телефон не отвечает";
        var attempt = 0;
        var host = string.Empty;

        // Кандидаты на проверку: сначала то, что ввёл пользователь, потом — найденные сами.
        var candidates = new List<string>();

        void AddCandidate(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var trimmed = value.Trim();
            if (!IPAddress.TryParse(trimmed, out var ip)) return;
            if (ip.Equals(IPAddress.Any) || IPAddress.IsLoopback(ip)) return;
            if (!candidates.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                candidates.Add(trimmed);
        }

        AddCandidate(phoneHost);
        AddCandidate(GatewayProbe.DetectPhoneAddress());

        while (true)
        {
            attempt++;

            // На каждой попытке узнаём актуальный адрес телефона заново: подсеть могла смениться.
            AddCandidate(GatewayProbe.DetectPhoneAddress());

            if (candidates.Count == 0)
                lastMessage = "IP-адрес телефона не найден. Подключите ноутбук к точке доступа телефона.";

            // Проверяем ВСЕ известные адреса, а не только первый. Раньше здесь
            // брался candidates[0], и если в поле оставался заводской 192.168.43.1,
            // рабочий адрес шлюза (10.x.x.x у Samsung) даже не проверялся —
            // приходилось вручную стирать поле. Теперь перебираем кандидатов.
            var testedThisRound = new List<string>();
            foreach (var candidate in candidates.ToArray())
            {
                if (string.IsNullOrWhiteSpace(candidate) || testedThisRound.Contains(candidate))
                    continue;

                testedThisRound.Add(candidate);

                if (DateTime.UtcNow >= deadline) break;

                try
                {
                    var (ok, message) = await ProxyProbe
                        .CheckEndToEndAsync(candidate, port, ct)
                        .ConfigureAwait(false);

                    lastMessage = message;

                    if (ok)
                    {
                        host = candidate;
                        ready = true;
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    AppendLog("Подключение отменено");
                    return (false, "Подключение отменено");
                }
            }

            if (ready) break;

            // Шлюз может указывать не туда (ноутбук ещё переподключается к сети телефона),
            // а адрес телефона — уже новый. Тогда ищем прокси перебором по подсети.
            if (attempt == 2 || (attempt > 2 && attempt % 3 == 0))
            {
                progress?.Report("Поиск телефона в сети");

                try
                {
                    var found = await GatewayProbe.ScanSubnetForProxyAsync(port, ct).ConfigureAwait(false);
                    if (found is not null && !candidates.Contains(found, StringComparer.OrdinalIgnoreCase))
                    {
                        AppendLog($"Телефон обнаружен в сети: {found}");
                        candidates.Clear();
                        AddCandidate(found);
                    }
                }
                catch (OperationCanceledException)
                {
                    AppendLog("Подключение отменено");
                    return (false, "Подключение отменено");
                }
            }

            progress?.Report($"{lastMessage} (попытка {attempt})");

            if (DateTime.UtcNow >= deadline) break;

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                AppendLog("Подключение отменено");
                return (false, "Подключение отменено");
            }
        }

        if (!ready)
        {
            AppendLog($"Соединение не готово: {lastMessage}");
            return (false, lastMessage);
        }

        // Проверяем стелс-маскировку: если недоступна, просто логируем предупреждение.
        // Подключение продолжается, но оператор может обнаружить трафик ноутбука.
        if (!CarrierStealthFilter.VerifyStealthEnvironment())
        {
            AppendLog("Внимание: маскировка трафика недоступна (требуются права администратора).");
        }

        // Вот здесь и только здесь — момент, когда можно отдавать трафик в туннель.
        _phoneHost = host;
        _port = port;
        _running = true;
        LinkLost = false;
        _systemProxyWanted = setSystemProxy;
        Interlocked.Exchange(ref _proxySuspended, 0);
        AppendLog($"Соединение проверено: {lastMessage}");

        if (setSystemProxy)
        {
            try
            {
                var server = ProxyFormat.BuildServerString(host, port);
                WindowsProxy.Enable(server);
                Interlocked.Exchange(ref _proxyOwned, 1);
                WindowsProxy.SaveOwned(server, null);
                AppendLog($"Системный прокси Windows включён на {host}:{port}");

                // Активируем защиту от обнаружения оператором (TTL = 65)
                // Требует запуска приложения от имени Администратора!
                if (WindowsTtlProtector.EnableCarrierStealthTtl())
                {
                    Interlocked.Exchange(ref _ttlOwned, 1);
                    AppendLog("Маскировка TTL (65) включена.");
                }
                else
                {
                    AppendLog("Внимание: не удалось установить TTL 65. Запустите приложение от имени администратора.");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Системный прокси не изменён: {ex.Message}");
            }
        }

        // Переменные окружения — для приложений, которые не читают системный прокси
        // Windows: opencode (Bun), git, npm, docker, pip. Без них они идут мимо туннеля.
        if (setEnvironmentProxy)
        {
            try
            {
                ProxyEnvironment.Apply(host, port);
                Interlocked.Exchange(ref _envOwned, 1);
                AppendLog($"Переменные прокси установлены: HTTP_PROXY/HTTPS_PROXY = http://{host}:{port}");

                // OpenCode читает переменные только при старте. Если он уже запущен,
                // завершаем сессию — иначе запросы уйдут по старым настройкам.
                if (OpencodeSession.TerminateIfRunning("включён прокси-сервер телефона"))
                    AppendLog("Сеанс OpenCode завершён. При следующем запуске будет использован прокси-сервер телефона.");
                else if (OpencodeSession.IsRunning)
                    AppendLog("OpenCode запущен; автоматическое завершение отключено. Перезапустите приложение вручную.");
            }
            catch (Exception ex)
            {
                AppendLog($"Не удалось задать переменные окружения: {ex.Message}");
            }
        }

        StartWatchdog(port);
        AppendLog($"Подключение установлено через точку доступа {host}:{port}");
        RaiseChanged();

        return (true, $"Соединение установлено: {host}:{port}");
    }

    /// <summary>
    /// Проверка «есть ли смысл пробовать»: живое SOCKS5-рукопожатие без выхода в интернет.
    /// Используется кнопкой «Проверить» в интерфейсе.
    /// </summary>
    public static Task<(bool Ok, string Message)> ProbeProxyAsync(string host, int port)
        => ProxyProbe.CheckAsync(host, port);

    /// <summary>
    /// Если прошлый запуск завершился аварийно (kill), системный прокси мог остаться включённым.
    /// Проверяем: живёт ли за ним туннель на телефоне, если нет — выключаем.
    /// Важно: прокси-сервер НЕ локальный — он живёт на телефоне в точке доступа.
    /// Поэтому IsPortListening(localPort) не работает; нужна TCP-попытка к адресу телефона.
    /// </summary>
    public static void HealStaleState()
    {
        try
        {
            if (!WindowsProxy.IsOursActive())
            {
                // Прокси не наш, но могла остаться резервная копия от прошлой
                // аварийной сессии. Возвращаем настройки, которые были до нас.
                if (WindowsProxy.HasSavedPrevious)
                {
                    WindowsProxy.RestorePrevious();
                    AppendLog("Восстановлены параметры системного прокси предыдущего запуска.");
                }
                return;
            }

            var host = WindowsProxy.ServerHost;
            var port = WindowsProxy.ServerPort;

            if (port > 0 && !string.IsNullOrWhiteSpace(host) && IsReachable(host, port))
            {
                // Прокси живой — восстанавливаем рабочее состояние без лишнего подключения.
                // Регистрируем хост/порт в сессии, запускаем watchdog, пользователю ничего делать не надо.
                _phoneHost = host;
                _port = port;
                _running = true;
                _systemProxyWanted = true;
                Interlocked.Exchange(ref _proxyOwned, 1);
                StartWatchdog(port);
                AppendLog($"Соединение восстановлено: прокси-сервер {host}:{port} доступен.");

                // Переменные окружения тоже могли остаться с прошлого раза —
                // восстанавливаем их, чтобы адрес соответствовал текущей точке доступа.
                try
                {
                    ProxyEnvironment.Apply(host, port);
                    Interlocked.Exchange(ref _envOwned, 1);
                    AppendLog($"Переменные прокси восстановлены: http://{host}:{port}");
                }
                catch (Exception ex)
                {
                    AppendLog($"Переменные окружения не восстановлены: {ex.Message}");
                }
                return;
            }

            // Прокси не отвечает — возвращаем настройки, которые были до нас
            // (или просто выключаем, если прежних не было).
            WindowsProxy.RestorePrevious();
            AppendLog($"Обнаружены параметры прокси предыдущего запуска ({host}:{port}). Параметры восстановлены.");
        }
        catch (Exception ex)
        {
            AppendLog($"Проверка предыдущего запуска: {ex.Message}");
        }
    }

    private static void StartWatchdog(int port)
    {
        StopWatchdog();
        Interlocked.Exchange(ref _misses, 0);
        _watchdog = new Timer(_ => WatchdogTick(port), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    private static void StopWatchdog()
    {
        var timer = _watchdog;
        _watchdog = null;
        timer?.Dispose();
    }

    /// <summary>
    /// Телефон ушёл в сон, точка доступа перезагрузилась, Wi-Fi моргнул.
    /// Связь помечаем потерянной, системный прокси не снимаем: как только телефон
    /// вернётся, всё заработает само.
    ///
    /// ВАЖНО: если ноутбук ушёл в другую сеть (например на домашний Wi-Fi),
    /// переменные HTTP_PROXY продолжают указывать на недостижимый адрес телефона.
    /// Тогда opencode/git/npm бесконечно пытаются подключиться к пустоте.
    /// Поэтому при длительной потере связи переменные окружения снимаем,
    /// а при восстановлении — ставим заново, с актуальным адресом.
    /// </summary>
    private static void WatchdogTick(int port)
    {
        if (!_running) return;

        if (IsReachable(_phoneHost, port))
        {
            Interlocked.Exchange(ref _misses, 0);

            if (LinkLost)
            {
                LinkLost = false;
                AppendLog("Связь с телефоном восстановлена.");
                RaiseChanged();
            }

            // Телефон снова в сети — возвращаем системный прокси и переменные,
            // если снимали их из-за длительной потери связи.
            ResumeAfterLink();

            return;
        }

        var misses = Interlocked.Increment(ref _misses);

        if (!LinkLost)
        {
            LinkLost = true;
            AppendLog("Связь с телефоном потеряна. Выполняется восстановление.");
            RaiseChanged();
        }

        // Длительная потеря связи (~15 секунд) — скорее всего ноутбук ушёл
        // в другую сеть. Снимаем системный прокси и переменные окружения,
        // чтобы интернет в новой сети работал напрямую, а не висел в пустоте.
        if (misses >= 5)
            SuspendForLostLink();

        if (misses >= 2 && AutoReconnect) _ = RecoverAsync(port);
    }

    /// <summary>
    /// Временно снимает системный прокси и переменные окружения, пока телефон
    /// недоступен. Это критично, когда ноутбук переключился на другую сеть:
    /// WinINET-прокси и HTTP_PROXY продолжают указывать на старый адрес телефона,
    /// и интернет «пропадает» во всех приложениях. После восстановления связи
    /// настройки возвращаются автоматически.
    /// </summary>
    private static void SuspendForLostLink()
    {
        if (Interlocked.CompareExchange(ref _proxySuspended, 1, 0) == 1) return;

        try
        {
            // 1. Переменные окружения — принудительно, но только если они указывают
            //    на текущий адрес телефона (чужие прокси не трогаем).
            var removed = ProxyEnvironment.ForceClear($"http://{_phoneHost}:{_port}");
            Interlocked.Exchange(ref _envSuspended, 1);
            if (removed > 0)
                AppendLog($"Переменные прокси восстановлены: телефон недоступен, OpenCode и git не будут обращаться к недоступному прокси.");

            // 2. Системный прокси Windows — только если включали его мы.
            if (_systemProxyWanted)
            {
                var owned = Interlocked.Exchange(ref _proxyOwned, 0) == 1;
                if (owned || WindowsProxy.IsOursActive())
                {
                    WindowsProxy.RestorePrevious();
                    AppendLog("Телефон недоступен. Системный прокси Windows возвращён в предыдущее состояние.");
                }
            }

            // OpenCode сейчас работал через мёртвый прокси — завершаем сессию,
            // чтобы следующий запуск прочитал актуальные настройки.
            OpencodeSession.TerminateIfRunning("телефон недоступен");
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось временно отключить прокси: {ex.Message}");
        }
    }

    /// <summary>
    /// Возвращает системный прокси и переменные окружения после восстановления связи.
    /// </summary>
    private static void ResumeAfterLink()
    {
        if (Interlocked.Exchange(ref _proxySuspended, 0) == 0) return;
        if (string.IsNullOrWhiteSpace(_phoneHost) || _port <= 0) return;

        try
        {
            if (_systemProxyWanted)
            {
                var server = ProxyFormat.BuildServerString(_phoneHost, _port);
                WindowsProxy.Enable(server);
                Interlocked.Exchange(ref _proxyOwned, 1);
                WindowsProxy.SaveOwned(server, null);
                AppendLog($"Системный прокси Windows снова включён на {_phoneHost}:{_port}");
            }

            if (Interlocked.Exchange(ref _envSuspended, 0) == 1)
            {
                ProxyEnvironment.Apply(_phoneHost, _port);
                Interlocked.Exchange(ref _envOwned, 1);
                AppendLog($"Переменные прокси восстановлены: http://{_phoneHost}:{_port}");
            }

            // Пока телефон был недоступен, OpenCode мог быть закрыт — следующий
            // запуск подхватит актуальные настройки. Если остался жив — закрываем.
            OpencodeSession.TerminateIfRunning("связь с телефоном восстановлена");
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось восстановить прокси: {ex.Message}");
        }
    }

    /// <summary>Пробуем вернуть канал: телефон мог получить новый адрес,
    /// переподключиться к Wi-Fi или подняться заново. Перебираем старые адреса,
    /// ищем шлюз Wi-Fi заново и, если надо, сканируем подсеть.</summary>
    private static async Task RecoverAsync(int port)
    {
        if (Interlocked.Exchange(ref _recovering, 1) == 1) return;

        try
        {
            var attemptsTotal = 6;
            var scanTriggered = false;

            for (var attempt = 1; attempt <= attemptsTotal && _running; attempt++)
            {
                // 1) Пробуем старые адреса: телефон мог вернуться на тот же IP.
                if (IsReachable(_phoneHost, port))
                {
                    LinkLostAfterRecovery();
                    return;
                }

                // 2) Ищем шлюз Wi-Fi заново: Samsung часто меняет подсеть/адрес при
                //    переподключении точки доступа, и старый IP уже не валиден.
                var gateway = GatewayProbe.DetectPhoneAddress();
                if (!string.IsNullOrWhiteSpace(gateway) &&
                    !string.Equals(gateway, _phoneHost, StringComparison.OrdinalIgnoreCase) &&
                    IsReachable(gateway, port))
                {
                    AppendLog($"Телефон доступен по адресу {gateway} (ранее {_phoneHost}).");
                    _phoneHost = gateway;
                    ApplyEnvironmentProxyIfOwned(gateway, port);
                    LinkLostAfterRecovery();
                    return;
                }

                // 3) На второй и четвёртой попытке — скан подсети, на случай если
                //    шлюз ещё не переключился или DHCP на ноутбуке ещё не обновился.
                if (!scanTriggered && attempt >= 2)
                {
                    scanTriggered = true;
                    try
                    {
                        var found = await GatewayProbe
                            .ScanSubnetForProxyAsync(port)
                            .ConfigureAwait(false);

                        if (found is not null && IsReachable(found, port))
                        {
                            AppendLog($"Телефон обнаружен в сети: {found}");
                            _phoneHost = found;
                            ApplyEnvironmentProxyIfOwned(found, port);
                            LinkLostAfterRecovery();
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"Не удалось выполнить сканирование подсети: {ex.Message}");
                    }
                }

                if (attempt < attemptsTotal)
                    await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }

            AppendLog("Связь не восстановлена. Проверьте точку доступа и приложение на телефоне.");
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось выполнить переподключение: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _recovering, 0);
        }
    }

    private static void LinkLostAfterRecovery()
    {
        LinkLost = false;
        ResumeAfterLink();
        AppendLog("Соединение восстановлено.");
        RaiseChanged();
    }

    /// <summary>
    /// Обновляет переменные окружения с новым адресом телефона, если мы их ставили.
    /// </summary>
    private static void ApplyEnvironmentProxyIfOwned(string host, int port)
    {
        if (Interlocked.Exchange(ref _envOwned, 0) == 0) return;

        try
        {
            ProxyEnvironment.Apply(host, port);
            Interlocked.Exchange(ref _envOwned, 1);
            Interlocked.Exchange(ref _envSuspended, 0);
            AppendLog($"Переменные прокси обновлены: http://{host}:{port}");

            // Адрес телефона сменился — OpenCode обязан перечитать переменные.
            OpencodeSession.TerminateIfRunning($"адрес телефона сменился на {host}");
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось обновить переменные прокси: {ex.Message}");
        }
    }

    private static bool IsReachable(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(host, port);
            return task.Wait(TimeSpan.FromMilliseconds(1500)) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Полный откат: системный прокси снимается, TTL восстанавливается, состояние сбрасывается.</summary>
    public static Task StopAsync()
    {
        _running = false;
        _phoneHost = string.Empty;
        _port = 0;
        LinkLost = false;
        _systemProxyWanted = false;
        Interlocked.Exchange(ref _proxySuspended, 0);
        Interlocked.Exchange(ref _envSuspended, 0);
        StopWatchdog();

        ReleaseSystemProxy();
        RestoreEnvironmentProxy();
        RestoreTtl();

        AppendLog("Отключено. Параметры Windows восстановлены.");
        RaiseChanged();
        return Task.CompletedTask;
    }

    /// <summary>
    /// «Красная кнопка» — полный сброс сети к стандартному состоянию. Для случаев,
    /// когда после раздачи интернета «всё сломалось» и непонятно, что крутить:
    ///
    ///   • возвращает системный прокси WinINET в состояние до подключения
    ///     (даже если включал не мы, но адрес наш/локальный);
    ///   • убирает PAC-автонастройку, если её ставили мы;
    ///   • возвращает переменные HTTP_PROXY/HTTPS_PROXY из HKCU\Environment
    ///     в состояние до подключения — в том числе после taskkill или перезагрузки;
    ///   • сбрасывает содержимое DNS-кэша (ipconfig /flushdns) — иначе браузеры ещё
    ///     долго ходят по старым адресам;
    ///   • останавливает сессию и watchdog, если они работали.
    ///
    /// Ничего чужого не трогает: переменные/прокси удаляются только с нашими значениями.
    /// Возвращает человекочитаемый отчёт о том, что именно было сброшено.
    /// </summary>
    public static string ResetNetworkToDefaults()
    {
        var actions = new List<string>();

        // 1. Останавливаем активную сессию (если была).
        var wasRunning = _running;
        _running = false;
        _phoneHost = string.Empty;
        _port = 0;
        LinkLost = false;
        _systemProxyWanted = false;
        Interlocked.Exchange(ref _proxySuspended, 0);
        Interlocked.Exchange(ref _envSuspended, 0);
        StopWatchdog();

        // 2. Системный прокси WinINET.
        try
        {
            if (WindowsProxy.HasSavedPrevious || WindowsProxy.IsOursActive() || WindowsProxy.LooksLikeOurs)
            {
                WindowsProxy.RestorePrevious();
                actions.Add("системный прокси Windows возвращён в состояние до подключения");
            }
            else if (WindowsProxy.IsEnabled || WindowsProxy.PacEnabled)
            {
                // Чужой прокси (корпоративный, VPN) не трогаем — сброс чинит только наши следы.
                actions.Add("системный прокси Windows не принадлежит приложению и оставлен без изменений");
            }
        }
        catch (Exception ex)
        {
            actions.Add($"системный прокси: ошибка ({ex.Message})");
        }

        // 3. Переменные окружения — принудительно, независимо от того, кто их ставил в этом запуске.
        try
        {
            var removed = ProxyEnvironment.ForceClear();
            Interlocked.Exchange(ref _envOwned, 0);
            Interlocked.Exchange(ref _envSuspended, 0);
            if (removed > 0)
            {
                actions.Add($"переменные прокси восстановлены (удалено записей: {removed})");

                // OpenCode стучался в мёртвый прокси — завершаем сессию,
                // следующий запуск прочитает чистое окружение.
                if (OpencodeSession.TerminateIfRunning("сброс сетевых параметров"))
                    actions.Add("сеанс OpenCode завершён");
            }
        }
        catch (Exception ex)
        {
            actions.Add($"переменные прокси: ошибка ({ex.Message})");
        }

        // 4. TTL обратно в 128, если меняли мы.
        if (Interlocked.Exchange(ref _ttlOwned, 0) == 1)
        {
            try
            {
                if (WindowsTtlProtector.RestoreDefaultTtl())
                    actions.Add("TTL восстановлен до 128.");
            }
            catch
            {
                // не критично
            }
        }

        // 5. DNS-кэш: старые записи могут указывать на телефон-шлюз.
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ipconfig",
                Arguments = "/flushdns",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            proc?.WaitForExit(5000);
            actions.Add("кэш DNS очищен");
        }
        catch
        {
            // flushdns не критичен
        }

        if (wasRunning) actions.Insert(0, "сеанс остановлен");

        var report = actions.Count > 0
            ? string.Join("; ", actions)
            : "сброс не требуется: сетевые параметры уже стандартные";

        AppendLog($"Сброс сетевых параметров: {report}");
        RaiseChanged();

        return report;
    }

    /// <summary>
    /// Синхронная аварийная уборка на выходе из приложения (закрытие окна, выгрузка процесса).
    /// </summary>
    public static void CleanupBlocking()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) == 1) return;

        _running = false;
        _phoneHost = string.Empty;
        _port = 0;
        LinkLost = false;
        _systemProxyWanted = false;
        Interlocked.Exchange(ref _proxySuspended, 0);
        Interlocked.Exchange(ref _envSuspended, 0);
        StopWatchdog();

        ReleaseSystemProxy();
        RestoreEnvironmentProxy();
        RestoreTtl();
    }

    /// <summary>Выключаем прокси только если включали его мы.</summary>
    private static void ReleaseSystemProxy()
    {
        try
        {
            var owned = Interlocked.Exchange(ref _proxyOwned, 0) == 1;
            if (owned || WindowsProxy.IsOursActive())
            {
                WindowsProxy.RestorePrevious();
                AppendLog("Системный прокси Windows возвращён в прежнее состояние");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось отключить системный прокси: {ex.Message}");
        }
    }

    /// <summary>Возвращаем переменные окружения к состоянию до подключения.</summary>
    private static void RestoreEnvironmentProxy()
    {
        if (Interlocked.Exchange(ref _envOwned, 0) == 0) return;

        try
        {
            ProxyEnvironment.Restore();
            AppendLog("Переменные HTTP_PROXY и HTTPS_PROXY восстановлены.");

            // OpenCode работал через прокси телефона — теперь телефон не в канале,
            // завершаем сессию, чтобы следующий запуск пошёл напрямую (VPN/домашняя сеть).
            OpencodeSession.TerminateIfRunning("прокси-сервер отключён");
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось восстановить переменные прокси: {ex.Message}");
        }
    }

    /// <summary>Откатываем TTL обратно в 128 (Windows default), только если TTL ставили мы.</summary>
    private static void RestoreTtl()
    {
        if (Interlocked.Exchange(ref _ttlOwned, 0) == 1)
        {
            if (WindowsTtlProtector.RestoreDefaultTtl())
                AppendLog("TTL восстановлен до 128.");
        }
    }

    public static void AppendLog(string message)
    {
        lock (_sync)
        {
            _log.Add($"{DateTime.Now:HH:mm:ss}  {message}");
            if (_log.Count > 300) _log.RemoveRange(0, _log.Count - 300);
        }

        RaiseChanged();
    }

    private static void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(null, EventArgs.Empty);
        }
        catch
        {
            // обработчики интерфейса не должны ронять сессию
        }
    }
}
