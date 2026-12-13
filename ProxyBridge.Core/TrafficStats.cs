using ProxyBridge.Core.Abstractions;

namespace ProxyBridge.Core;

/// <summary>
/// Счётчики трафика: сколько байтов ушло в сеть и сколько вернулось клиенту,
/// сколько соединений сейчас активно и сколько разных устройств подключено.
/// Данные читаются из UI потока.
///
/// Один телефон в точке доступа может обслуживать несколько ноутбуков/устройств
/// одновременно. Поэтому клиенты считаются по IP-адресу: несколько TCP-соединений
/// с одного устройства — это одно устройство, а не несколько.
/// </summary>
public sealed class TrafficStats : IStatsSink
{
    private readonly Lock _sync = new();
    private readonly Dictionary<long, ConnectionState> _connections = [];
    private readonly Dictionary<string, int> _activeClients = [];
    private readonly HashSet<string> _seenClients = [];

    private long _bytesUp;        // клиент → интернет
    private long _bytesDown;      // интернет → клиент
    private long _totalConnections;
    private long _activeConnections;
    private long _errors;

    public void OnConnectionOpened(long connectionId, string host, int port)
    {
        lock (_sync)
        {
            var client = ClientKey(host);

            _connections[connectionId] = new ConnectionState(0, 0, client);

            if (client is not null)
            {
                _seenClients.Add(client);
                _activeClients[client] = _activeClients.GetValueOrDefault(client) + 1;
            }

            _totalConnections++;
            _activeConnections++;
        }
    }

    public void OnBytesTransferred(long connectionId, long bytesFromClient, long bytesToClient)
    {
        lock (_sync)
        {
            _bytesUp += bytesFromClient;
            _bytesDown += bytesToClient;

            if (_connections.TryGetValue(connectionId, out var current))
            {
                _connections[connectionId] = current with
                {
                    FromClient = current.FromClient + bytesFromClient,
                    ToClient = current.ToClient + bytesToClient,
                };
            }
        }
    }

    public void OnConnectionClosed(long connectionId, string? error = null)
    {
        lock (_sync)
        {
            if (_connections.Remove(connectionId, out var state))
            {
                _activeConnections--;

                if (state.Client is not null &&
                    _activeClients.TryGetValue(state.Client, out var count))
                {
                    if (count <= 1)
                        _activeClients.Remove(state.Client);
                    else
                        _activeClients[state.Client] = count - 1;
                }
            }

            if (!string.IsNullOrEmpty(error))
                _errors++;
        }
    }

    /// <summary>
    /// Абсолютные счётчики соединения (для живого обновления во время передачи).
    /// Дельта считается здесь, чтобы не задвоить байты с OnBytesTransferred.
    /// </summary>
    public void ReportAbsolute(long connectionId, long bytesFromClient, long bytesToClient)
    {
        lock (_sync)
        {
            if (!_connections.TryGetValue(connectionId, out var current)) return;

            var addUp = bytesFromClient - current.FromClient;
            var addDown = bytesToClient - current.ToClient;
            if (addUp < 0) addUp = 0;
            if (addDown < 0) addDown = 0;

            _bytesUp += addUp;
            _bytesDown += addDown;
            _connections[connectionId] = current with
            {
                FromClient = current.FromClient + addUp,
                ToClient = current.ToClient + addDown,
            };
        }
    }

    /// <summary>Счётчики трафика, соединений и устройств — для UI.</summary>
    public StatsSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new StatsSnapshot(
                _bytesUp,
                _bytesDown,
                _activeConnections,
                _totalConnections,
                _errors,
                _activeClients.Count,
                _seenClients.Count);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _bytesUp = _bytesDown = _totalConnections = _activeConnections = _errors = 0;
            _connections.Clear();
            _activeClients.Clear();
            _seenClients.Clear();
        }
    }

    /// <summary>
    /// Достаёт IP клиента из строки RemoteEndPoint: "192.168.43.2:54321"
    /// или "[fe80::1]:54321". Для неизвестного адреса возвращает null.
    /// </summary>
    private static string? ClientKey(string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote) || remote == "?") return null;

        var value = remote.Trim();

        if (value.StartsWith('['))
        {
            var end = value.IndexOf(']');
            return end > 1 ? value[1..end] : null;
        }

        var colon = value.LastIndexOf(':');
        return colon > 0 ? value[..colon] : value;
    }

    private readonly record struct ConnectionState(long FromClient, long ToClient, string? Client);

    public readonly record struct StatsSnapshot(
        long BytesUp,
        long BytesDown,
        long ActiveConnections,
        long TotalConnections,
        long Errors,
        int ActiveClients = 0,
        int TotalClients = 0);
}
