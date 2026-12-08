using System.Collections.Concurrent;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OddSockets.Models;
using OddSockets.Exceptions;
using SocketIOClient;

namespace OddSockets;

/// <summary>
/// Main OddSockets client for real-time messaging.
/// 
/// This class provides the primary interface for connecting to OddSockets
/// and managing channels. It follows the same API pattern as our other SDKs
/// for consistency across programming languages.
/// </summary>
public class OddSocketsClient : IDisposable
{
    private readonly OddSocketsConfig _config;
    private readonly ILogger<OddSocketsClient> _logger;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, OddSocketsChannel> _channels;
    private readonly ConcurrentDictionary<EventType, List<Func<object?, Task>>> _eventHandlers;
    private readonly SemaphoreSlim _connectionSemaphore;
    private readonly Timer? _heartbeatTimer;

    // Correlates a request (subscribe/publish/get_presence/...) with its worker
    // response event, keyed "responseEvent:channel".
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRequests = new();
    // The same requests keyed "requestEvent:channel" -> their _pendingRequests key,
    // so a worker "error" naming {event, channel} fails the matching request now
    // instead of letting it time out (e.g. a rate-limited publish).
    private readonly ConcurrentDictionary<string, string> _pendingByRequest = new();
    // Raw named-event listeners for the Socket.IO surface (enhanced broadcasts,
    // request/response events consumed by EnhancedFeatures).
    private readonly ConcurrentDictionary<string, List<Action<JsonElement>>> _rawListeners = new();
    private readonly ConcurrentDictionary<string, List<Action<JsonElement>>> _rawOnceListeners = new();

    private SocketIOClient.SocketIO? _socket;
    private string? _workerUrl;
    private string? _workerId;
    private ConnectionState _connectionState;
    private int _reconnectAttempts;
    // Set by DisconnectAsync: a connection the app closed is not reconnected.
    private volatile bool _manualDisconnect;
    private bool _disposed;
    private string _clientIdentifier;
    private object? _sessionInfo;

    // Minted-token auth (FEAT-2026-0824-0040). Populated only when the config
    // supplies a TokenProvider instead of an ApiKey.
    private string? _token;
    private long _tokenExpiresAt; // epoch millis, 0 = unknown
    private Timer? _tokenRefreshTimer;
    private bool IsTokenMode => _config.TokenProvider != null;

    /// <summary>
    /// Gets the current connection state.
    /// </summary>
    public ConnectionState ConnectionState => _connectionState;

    /// <summary>
    /// Gets the user ID for this client.
    /// </summary>
    public string UserId => _config.UserId ?? "anonymous";

    /// <summary>
    /// Gets the assigned worker information.
    /// </summary>
    public (string? WorkerId, string? WorkerUrl) WorkerInfo => (_workerId, _workerUrl);

    /// <summary>
    /// Gets whether the client is connected.
    /// </summary>
    public bool IsConnected => _connectionState == ConnectionState.Connected && _socket?.Connected == true;

    /// <summary>
    /// Gets the client identifier used for session stickiness.
    /// </summary>
    public string ClientIdentifier => _clientIdentifier;

    /// <summary>
    /// Gets the session information.
    /// </summary>
    public object? SessionInfo => _sessionInfo;

    /// <summary>
    /// Gets the enhanced (Slack-like) feature surface: reactions, typing,
    /// threads, direct messages, presence, notifications and search. All
    /// operations travel over the real Socket.IO connection to the worker.
    /// </summary>
    public OddSocketsEnhancedFeatures Enhanced { get; }

    /// <summary>
    /// Initializes a new instance of the OddSocketsClient class.
    /// </summary>
    /// <param name="config">The configuration for the client.</param>
    /// <param name="logger">Optional logger instance.</param>
    /// <param name="httpClient">Optional HTTP client instance.</param>
    /// <exception cref="ArgumentNullException">Thrown when config is null.</exception>
    /// <exception cref="ArgumentException">Thrown when configuration is invalid.</exception>
    public OddSocketsClient(OddSocketsConfig config, ILogger<OddSocketsClient>? logger = null, HttpClient? httpClient = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _config.Validate();

        _logger = logger ?? NullLogger<OddSocketsClient>.Instance;
        _httpClient = httpClient ?? new HttpClient();
        _channels = new ConcurrentDictionary<string, OddSocketsChannel>();
        _eventHandlers = new ConcurrentDictionary<EventType, List<Func<object?, Task>>>();
        _connectionSemaphore = new SemaphoreSlim(1, 1);
        _connectionState = ConnectionState.Disconnected;

        Enhanced = new OddSocketsEnhancedFeatures(this);

        // Generate user ID if not provided
        if (string.IsNullOrWhiteSpace(_config.UserId))
        {
            _config.UserId = $"user_{Guid.NewGuid():N}";
        }

        // Generate client identifier for session stickiness
        _clientIdentifier = GenerateClientIdentifier();

        // Setup heartbeat timer
        if (_config.HeartbeatInterval > 0)
        {
            _heartbeatTimer = new Timer(OnHeartbeatTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        _logger.LogInformation("OddSockets client initialized for user: {UserId}, clientId: {ClientIdentifier}", UserId, _clientIdentifier);

        // Auto-connect if requested
        if (_config.AutoConnect)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await ConnectAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Auto-connect failed");
                    await EmitEventAsync(EventType.Error, ex);
                }
            });
        }
    }

    /// <summary>
    /// Connects to the OddSockets platform.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the connection operation.</returns>
    /// <exception cref="OddSocketsConnectionException">Thrown when connection fails.</exception>
    /// <exception cref="OddSocketsAuthenticationException">Thrown when authentication fails.</exception>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(OddSocketsClient));

        await _connectionSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (_connectionState == ConnectionState.Connected)
            {
                _logger.LogDebug("Already connected");
                return;
            }

            if (_connectionState == ConnectionState.Connecting)
            {
                _logger.LogDebug("Connection already in progress");
                return;
            }

            _manualDisconnect = false;
            _connectionState = ConnectionState.Connecting;
            await EmitEventAsync(EventType.Connected, new { UserId, Timestamp = DateTime.UtcNow });

            _logger.LogInformation("Connecting to OddSockets...");

            try
            {
                // Step 0: In token mode, resolve a fresh minted token before every
                // (re)connect so both the manager select-worker call and the worker
                // handshake carry a valid token. (FEAT-2026-0824-0040)
                if (IsTokenMode)
                {
                    await ResolveTokenAsync();
                }

                // Step 1: Get worker assignment from manager
                await GetWorkerAssignmentAsync(cancellationToken);

                // Step 2: Connect to assigned worker
                await ConnectToWorkerAsync(cancellationToken);

                _connectionState = ConnectionState.Connected;
                _reconnectAttempts = 0;

                // A new connection starts with no subscriptions on the worker: send
                // every channel the app had subscribed again (none on a first connect).
                foreach (var channel in _channels.Values.ToList())
                {
                    await channel.ResubscribeAsync();
                }

                // Start heartbeat
                StartHeartbeat();

                // Arm the ahead-of-expiry refresh once connected.
                if (IsTokenMode)
                {
                    ScheduleTokenRefresh();
                }

                _logger.LogInformation("Successfully connected to OddSockets");
                await EmitEventAsync(EventType.Connected, new { UserId, Timestamp = DateTime.UtcNow });
            }
            catch (Exception ex)
            {
                _connectionState = ConnectionState.Failed;
                _logger.LogError(ex, "Connection failed");
                await EmitEventAsync(EventType.Error, ex);

                // Schedule reconnection if attempts remain
                if (_reconnectAttempts < _config.ReconnectAttempts)
                {
                    _ = Task.Run(() => ScheduleReconnectAsync(cancellationToken));
                }
                else
                {
                    await EmitEventAsync(EventType.MaxReconnectAttemptsReached, new { Attempts = _reconnectAttempts });
                }

                throw;
            }
        }
        finally
        {
            _connectionSemaphore.Release();
        }
    }

    /// <summary>
    /// Disconnects from the OddSockets platform.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the disconnection operation.</returns>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return;

        await _connectionSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (_connectionState == ConnectionState.Disconnected)
            {
                _logger.LogDebug("Already disconnected");
                return;
            }

            _logger.LogInformation("Disconnecting from OddSockets...");
            _manualDisconnect = true;

            // Stop heartbeat
            StopHeartbeat();

            // Cancel any pending token refresh.
            _tokenRefreshTimer?.Dispose();
            _tokenRefreshTimer = null;

            // Unsubscribe from all channels. A failed or timed-out unsubscribe must not
            // stop the disconnect: the worker drops the subscriptions with the connection.
            var unsubscribeTasks = _channels.Values.Select(channel => channel.UnsubscribeAsync(cancellationToken));
            try
            {
                await Task.WhenAll(unsubscribeTasks);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unsubscribe during disconnect failed; closing the connection anyway");
            }

            // Close socket connection
            if (_socket != null)
            {
                await _socket.DisconnectAsync();
                _socket.Dispose();
                _socket = null;
            }

            _connectionState = ConnectionState.Disconnected;
            _workerUrl = null;
            _workerId = null;

            _logger.LogInformation("Disconnected from OddSockets");
            await EmitEventAsync(EventType.Disconnected, new { UserId, Timestamp = DateTime.UtcNow });
        }
        finally
        {
            _connectionSemaphore.Release();
        }
    }

    /// <summary>
    /// Gets or creates a channel.
    /// </summary>
    /// <param name="channelName">The channel name.</param>
    /// <returns>A channel instance.</returns>
    /// <exception cref="ArgumentException">Thrown when channel name is invalid.</exception>
    public OddSocketsChannel Channel(string channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName))
            throw new ArgumentException("Channel name must be a non-empty string", nameof(channelName));

        return _channels.GetOrAdd(channelName, name => new OddSocketsChannel(name, this, _logger));
    }

    /// <summary>
    /// Publishes multiple messages at once.
    /// </summary>
    /// <param name="messages">The messages to publish.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the bulk publish operation with results.</returns>
    /// <exception cref="ArgumentNullException">Thrown when messages is null.</exception>
    /// <exception cref="OddSocketsConnectionException">Thrown when not connected.</exception>
    public async Task<IList<BulkResult>> PublishBulkAsync(IEnumerable<BulkMessage> messages, CancellationToken cancellationToken = default)
    {
        if (messages == null)
            throw new ArgumentNullException(nameof(messages));

        if (!IsConnected)
            throw new OddSocketsConnectionException("Not connected to OddSockets", ErrorCodes.ConnectionFailed);

        var results = new List<BulkResult>();
        var messageList = messages.ToList();

        foreach (var bulkMessage in messageList)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(bulkMessage.Channel) || bulkMessage.Message == null)
                {
                    results.Add(new BulkResult
                    {
                        Success = false,
                        Error = "Missing channel or message"
                    });
                    continue;
                }

                var channel = Channel(bulkMessage.Channel);
                var result = await channel.PublishAsync(bulkMessage.Message, bulkMessage.Options, cancellationToken);
                results.Add(new BulkResult
                {
                    Success = true,
                    Result = result
                });
            }
            catch (Exception ex)
            {
                results.Add(new BulkResult
                {
                    Success = false,
                    Error = ex.Message
                });
            }
        }

        return results;
    }

    /// <summary>
    /// Fetches this tenant's headline usage tiles (MAU / DAU / total messages /
    /// error-rate) for the account that owns the configured API key.
    ///
    /// Server contract: <c>GET {managerUrl}/api/tenant/usage</c> with the
    /// <c>X-API-Key</c> header. Requires an API key — keyless/token-only clients
    /// have no owner key to scope by, so this throws for them.
    ///
    /// HONESTY: any tile the server cannot compute yet comes back as null. This
    /// method preserves null verbatim (it never coerces to 0) so callers can
    /// render an em-dash instead of a fabricated zero.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The usage statistics for the owning account.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the client is in token/keyless mode with no API key.</exception>
    public async Task<UsageStats> GetUsageStatsAsync(CancellationToken cancellationToken = default)
    {
        if (IsTokenMode || string.IsNullOrEmpty(_config.ApiKey))
        {
            throw new InvalidOperationException(
                "getUsageStats requires an apiKey (keyless/token clients have no owner scope to query)");
        }

        // Use the manager this client was configured for, matching the
        // select-worker discovery path.
        var managerUrl = await ManagerDiscovery.Instance.DiscoverManagerUrlAsync(_config.ApiKey, _config.ManagerUrl);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{managerUrl}/api/tenant/usage");
        request.Headers.Add("X-API-Key", _config.ApiKey);
        request.Headers.Add("User-Agent", "OddSockets-DotNet-SDK/0.1.0-beta.3");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var response = await _httpClient.SendAsync(request, cts.Token);
        response.EnsureSuccessStatusCode();

#if NET5_0_OR_GREATER
        var content = await response.Content.ReadAsStringAsync(cts.Token);
#else
        var content = await response.Content.ReadAsStringAsync();
#endif

        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        JsonElement tiles = default;
        var hasTiles = root.ValueKind == JsonValueKind.Object &&
                       root.TryGetProperty("tiles", out tiles) &&
                       tiles.ValueKind == JsonValueKind.Object;

        return new UsageStats
        {
            Mau = hasTiles ? ReadNullableLong(tiles, "mau") : null,
            Dau = hasTiles ? ReadNullableLong(tiles, "dau") : null,
            TotalMessages = hasTiles ? ReadNullableLong(tiles, "totalMessages") : null,
            ErrorRate = hasTiles ? ReadNullableDouble(tiles, "errorRate") : null,
            OwnerScope = TryGetString(root, "ownerScope"),
            Detail = root.ValueKind == JsonValueKind.Object &&
                     root.TryGetProperty("detail", out var detail) &&
                     detail.ValueKind != JsonValueKind.Null
                        ? detail.Clone()
                        : (JsonElement?)null,
            Timestamp = TryGetString(root, "timestamp")
        };
    }

    // Reads a numeric tile as a nullable long. A missing tile or an explicit
    // JSON null returns null so it stays distinguishable from a real 0.
    private static long? ReadNullableLong(JsonElement tiles, string name)
    {
        if (tiles.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var n))
        {
            return n;
        }
        return null;
    }

    // Reads a numeric tile as a nullable double. A missing tile or an explicit
    // JSON null returns null so it stays distinguishable from a real 0.
    private static double? ReadNullableDouble(JsonElement tiles, string name)
    {
        if (tiles.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var d))
        {
            return d;
        }
        return null;
    }

    /// <summary>
    /// Adds an event handler.
    /// </summary>
    /// <param name="eventType">The event type.</param>
    /// <param name="handler">The event handler.</param>
    public void On(EventType eventType, Func<object?, Task> handler)
    {
        if (handler == null)
            throw new ArgumentNullException(nameof(handler));

        _eventHandlers.AddOrUpdate(eventType,
            new List<Func<object?, Task>> { handler },
            (_, existing) =>
            {
                existing.Add(handler);
                return existing;
            });

        _logger.LogDebug("Added event handler for {EventType}", eventType);
    }

    /// <summary>
    /// Adds a synchronous event handler.
    /// </summary>
    /// <param name="eventType">The event type.</param>
    /// <param name="handler">The event handler.</param>
    public void On(EventType eventType, Action<object?> handler)
    {
        if (handler == null)
            throw new ArgumentNullException(nameof(handler));

        On(eventType, data =>
        {
            handler(data);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Removes event handlers.
    /// </summary>
    /// <param name="eventType">The event type.</param>
    /// <param name="handler">Optional specific handler to remove.</param>
    public void Off(EventType eventType, Func<object?, Task>? handler = null)
    {
        if (handler == null)
        {
            _eventHandlers.TryRemove(eventType, out _);
            _logger.LogDebug("Removed all handlers for {EventType}", eventType);
        }
        else if (_eventHandlers.TryGetValue(eventType, out var handlers))
        {
            handlers.Remove(handler);
            if (handlers.Count == 0)
            {
                _eventHandlers.TryRemove(eventType, out _);
            }
            _logger.LogDebug("Removed specific handler for {EventType}", eventType);
        }
    }

    /// <summary>
    /// Gets the socket instance for internal use by channels.
    /// </summary>
    /// <returns>The socket instance.</returns>
    internal SocketIOClient.SocketIO? GetSocket() => _socket;

    /// <summary>
    /// Emits an event to all registered handlers.
    /// </summary>
    /// <param name="eventType">The event type.</param>
    /// <param name="data">The event data.</param>
    /// <returns>A task representing the event emission.</returns>
    internal async Task EmitEventAsync(EventType eventType, object? data)
    {
        if (_eventHandlers.TryGetValue(eventType, out var handlers))
        {
            var tasks = handlers.Select(handler => SafeInvokeHandler(handler, data));
            await Task.WhenAll(tasks);
        }
    }

    private async Task SafeInvokeHandler(Func<object?, Task> handler, object? data)
    {
        try
        {
            await handler(data);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in event handler");
        }
    }

    /// <summary>
    /// Internal: Generate consistent client identifier for session stickiness
    /// </summary>
    /// <returns>Client identifier string</returns>
    private string GenerateClientIdentifier()
    {
        // Create a consistent identifier based on API key and user ID. In token
        // mode there is no API key to seed from, so fall back to a placeholder.
        var baseId = _config.UserId ?? "default";
        var seed = string.IsNullOrEmpty(_config.ApiKey) ? "token-client" : _config.ApiKey;
        var apiKeyHash = HashString(seed);
        return $"{apiKeyHash}_{baseId}";
    }

    /// <summary>
    /// Internal: Simple hash function for API key
    /// </summary>
    /// <param name="input">String to hash</param>
    /// <returns>Hash string</returns>
    private string HashString(string input)
    {
        if (string.IsNullOrEmpty(input)) return "0";
        
        uint hash = 0;
        foreach (char c in input)
        {
            hash = ((hash << 5) - hash) + c;
            hash = hash & hash; // Convert to 32-bit integer
        }
        
        return Math.Abs((int)hash).ToString("x");
    }

    private async Task GetWorkerAssignmentAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Use the manager this client was configured for, never a substitute
            var managerUrl = await ManagerDiscovery.Instance.DiscoverManagerUrlAsync(_config.ApiKey, _config.ManagerUrl);
            
            var requestUri = $"{managerUrl}/api/cluster/select-worker";
            var queryParams = new List<string>();

            // In token mode present the minted token instead of an API key.
            if (IsTokenMode)
            {
                queryParams.Add($"token={Uri.EscapeDataString(_token ?? string.Empty)}");
            }
            else
            {
                queryParams.Add($"apiKey={Uri.EscapeDataString(_config.ApiKey)}");
            }

            if (!string.IsNullOrWhiteSpace(_config.UserId))
            {
                queryParams.Add($"userId={Uri.EscapeDataString(_config.UserId)}");
            }
            
            queryParams.Add($"clientIdentifier={Uri.EscapeDataString(_clientIdentifier)}");
            
            requestUri += "?" + string.Join("&", queryParams);

            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.Add("User-Agent", "OddSockets-DotNet-SDK/0.1.0-beta.3");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(_config.Timeout));

            var response = await _httpClient.SendAsync(request, cts.Token);
            response.EnsureSuccessStatusCode();

            // The cancellable overload is .NET 5+; netstandard2.0, which this
            // package also targets, has no way to cancel the body read. The
            // request itself is already bounded by cts.
#if NET5_0_OR_GREATER
            var content = await response.Content.ReadAsStringAsync(cts.Token);
#else
            var content = await response.Content.ReadAsStringAsync();
#endif
            var assignment = JsonSerializer.Deserialize<WorkerAssignment>(content,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (assignment?.Url == null)
            {
                throw new OddSocketsConnectionException("Invalid worker assignment response", ErrorCodes.WorkerAssignmentFailed);
            }

            _workerUrl = assignment.Url;
            _workerId = assignment.WorkerId;
            _sessionInfo = assignment.Session;

            await EmitEventAsync(EventType.WorkerAssigned, new
            {
                WorkerId = _workerId,
                WorkerUrl = _workerUrl,
                Session = assignment.Session,
                ClientIdentifier = _clientIdentifier,
                ManagerUrl = managerUrl // Include the manager actually used, for debugging
            });
        }
        catch (Exception error)
        {
            // The configured manager is the only manager: report the failure rather
            // than quietly connecting somewhere else.
            if (error.Message.Contains("ECONNREFUSED") || error.Message.Contains("ENOTFOUND"))
            {
                throw new OddSocketsConnectionException($"Manager {_config.ManagerUrl} is unreachable. Cannot assign worker without session stickiness.", ErrorCodes.ConnectionFailed);
            }
            throw;
        }
    }

    private async Task ConnectToWorkerAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_workerUrl))
            throw new OddSocketsConnectionException("No worker URL available", ErrorCodes.WorkerAssignmentFailed);

        // In token mode present the minted token in the handshake auth; otherwise
        // the API key. (FEAT-2026-0824-0039)
        var auth = new Dictionary<string, string> { ["userId"] = UserId };
        if (IsTokenMode)
        {
            auth["token"] = _token ?? string.Empty;
        }
        else
        {
            auth["apiKey"] = _config.ApiKey;
        }

        // The SDK owns reconnecting (a fresh worker assignment each time); the
        // library's own reconnect would revive the old connection next to the new one.
        var options = new SocketIOOptions
        {
            Auth = auth,
            Transport = SocketIOClient.Transport.TransportProtocol.WebSocket,
            ConnectionTimeout = TimeSpan.FromSeconds(_config.Timeout),
            Reconnection = false
        };

        // Retire the previous connection first so a client never holds two.
        var old = _socket;
        _socket = null;
        if (old != null)
        {
            try { await old.DisconnectAsync(); } catch { /* already gone */ }
            old.Dispose();
        }

        _socket = new SocketIOClient.SocketIO(_workerUrl, options);

        var connectTcs = new TaskCompletionSource<bool>();
        var errorTcs = new TaskCompletionSource<Exception>();

        _socket.OnConnected += (sender, e) => connectTcs.TrySetResult(true);
        _socket.OnError += (sender, e) => errorTcs.TrySetException(new OddSocketsConnectionException($"Failed to connect to worker: {e}", ErrorCodes.ConnectionFailed));

        SetupSocketEventHandlers();

        await _socket.ConnectAsync();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        var completedTask = await Task.WhenAny(connectTcs.Task, errorTcs.Task, Task.Delay(-1, cts.Token));

        if (completedTask == connectTcs.Task)
        {
            return; // Success
        }
        else if (completedTask == errorTcs.Task)
        {
            throw await errorTcs.Task;
        }
        else
        {
            throw new OddSocketsConnectionException("Connection timeout", ErrorCodes.OperationTimeout);
        }
    }

    private void SetupSocketEventHandlers()
    {
        if (_socket == null) return;
        var sock = _socket;

        _socket.OnDisconnected += async (sender, e) =>
        {
            // A retired connection, or one the app closed, is not reconnected.
            if (!ReferenceEquals(sock, _socket) || _manualDisconnect) return;

            _connectionState = ConnectionState.Disconnected;
            await EmitEventAsync(EventType.Disconnected, e);
            _ = Task.Run(() => ScheduleReconnectAsync(CancellationToken.None));
        };

        _socket.OnError += async (sender, e) =>
        {
            await EmitEventAsync(EventType.Error, new Exception(e));
        };

        // Single catch-all handler: correlate pending request/response pairs,
        // route channel message broadcasts, and fan out every named event to the
        // raw listener surface (enhanced Slack-like broadcasts + once() responses).
        _socket.OnAny((eventName, response) =>
        {
            JsonElement data;
            try
            {
                // Clone so the payload outlives the socket response, which may be
                // disposed once this handler returns (deliveries run async).
                data = response.GetValue<JsonElement>().Clone();
            }
            catch
            {
                data = default;
            }

            var channelName = TryGetString(data, "channel");

            // 0) A refusal names the request and channel it answers: fail that request.
            if (eventName == "error" && channelName != null)
            {
                var requestEvent = TryGetString(data, "event");
                if (requestEvent != null &&
                    _pendingByRequest.TryRemove(requestEvent + ":" + channelName, out var pendingKey) &&
                    _pendingRequests.TryRemove(pendingKey, out var refused))
                {
                    var details = new Dictionary<string, object>();
                    var limitType = TryGetString(data, "limitType");
                    if (limitType != null) details["limitType"] = limitType;
                    if (data.TryGetProperty("retryAfter", out var retryAfter) && retryAfter.ValueKind == JsonValueKind.Number)
                        details["retryAfter"] = retryAfter.GetDouble();
                    refused.TrySetException(new OddSocketsException(
                        TryGetString(data, "message") ?? requestEvent + " refused",
                        TryGetString(data, "type") ?? "REQUEST_REFUSED",
                        details));
                }
            }

            // The worker emits "history" both as the explicit get_history
            // RESPONSE (query:true) and as a fire-and-forget on-join snapshot
            // (~10 msgs, no query flag). Only the query:true response may complete
            // a pending GetHistory request; ignore the snapshot here so it can't
            // resolve GetHistory with the wrong data. BUG-2026-0727-0012.
            var isHistorySnapshot = eventName == "history" &&
                !(data.ValueKind == JsonValueKind.Object &&
                  data.TryGetProperty("query", out var q) &&
                  q.ValueKind == JsonValueKind.True);

            // 1) Complete any request awaiting this "responseEvent:channel".
            if (channelName != null && !isHistorySnapshot)
            {
                var key = eventName + ":" + channelName;
                if (_pendingRequests.TryRemove(key, out var pending))
                {
                    pending.TrySetResult(data);
                }
            }

            // 2) Deliver real incoming message broadcasts to the channel callback.
            if (eventName == "message" && channelName != null &&
                _channels.TryGetValue(channelName, out var channel))
            {
                _ = channel.HandleMessageAsync(data);
            }

            // 3) Fan out to raw named-event listeners (enhanced events, etc.).
            DispatchRawListeners(eventName, data);
        });
    }

    /// <summary>
    /// Emits a raw named event over the Socket.IO connection. Used by the
    /// enhanced feature surface and advanced consumers.
    /// </summary>
    /// <param name="eventName">The Socket.IO event name.</param>
    /// <param name="payload">The payload to send.</param>
    public async Task EmitAsync(string eventName, object payload)
    {
        if (_socket == null || _socket.Connected != true)
            throw new OddSocketsConnectionException("Not connected to OddSockets", ErrorCodes.ConnectionFailed);

        await _socket.EmitAsync(eventName, payload);
    }

    /// <summary>
    /// Registers a persistent listener for a raw named event (e.g. an enhanced
    /// broadcast such as "reaction_added" or "user_typing").
    /// </summary>
    /// <param name="eventName">The Socket.IO event name.</param>
    /// <param name="handler">Handler invoked with the event payload.</param>
    public void On(string eventName, Action<JsonElement> handler)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        _rawListeners.AddOrUpdate(eventName,
            new List<Action<JsonElement>> { handler },
            (_, existing) => { lock (existing) { existing.Add(handler); } return existing; });
    }

    /// <summary>
    /// Registers a one-shot listener for a raw named event. The handler is
    /// removed after the first matching event.
    /// </summary>
    /// <param name="eventName">The Socket.IO event name.</param>
    /// <param name="handler">Handler invoked once with the event payload.</param>
    public void Once(string eventName, Action<JsonElement> handler)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        _rawOnceListeners.AddOrUpdate(eventName,
            new List<Action<JsonElement>> { handler },
            (_, existing) => { lock (existing) { existing.Add(handler); } return existing; });
    }

    /// <summary>
    /// Removes raw named-event listeners.
    /// </summary>
    /// <param name="eventName">The Socket.IO event name.</param>
    public void Off(string eventName)
    {
        _rawListeners.TryRemove(eventName, out _);
        _rawOnceListeners.TryRemove(eventName, out _);
    }

    private void DispatchRawListeners(string eventName, JsonElement data)
    {
        if (_rawListeners.TryGetValue(eventName, out var persistent))
        {
            Action<JsonElement>[] snapshot;
            lock (persistent) { snapshot = persistent.ToArray(); }
            foreach (var handler in snapshot) SafeInvokeRaw(handler, data);
        }

        if (_rawOnceListeners.TryRemove(eventName, out var once))
        {
            foreach (var handler in once) SafeInvokeRaw(handler, data);
        }
    }

    private void SafeInvokeRaw(Action<JsonElement> handler, JsonElement data)
    {
        try
        {
            handler(data);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in raw event handler");
        }
    }

    /// <summary>
    /// Sends a request event and awaits the correlated worker response event,
    /// matched on the payload's "channel" field. Used by channel operations.
    /// </summary>
    /// <param name="emitEvent">The request event name.</param>
    /// <param name="payload">The request payload (must include "channel").</param>
    /// <param name="responseEvent">The expected response event name.</param>
    /// <param name="channel">The channel to correlate on.</param>
    /// <param name="timeoutMs">Timeout in milliseconds.</param>
    /// <returns>The response payload as a JsonElement.</returns>
    internal async Task<JsonElement> RequestAsync(string emitEvent, object payload, string responseEvent, string channel, int timeoutMs = 15000)
    {
        if (_socket == null || _socket.Connected != true)
            throw new OddSocketsConnectionException("Not connected to OddSockets", ErrorCodes.ConnectionFailed);

        var key = responseEvent + ":" + channel;
        var requestKey = emitEvent + ":" + channel;
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[key] = tcs;
        _pendingByRequest[requestKey] = key;

        try
        {
            await _socket.EmitAsync(emitEvent, payload);

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (completed != tcs.Task)
                throw new OddSocketsConnectionException($"Request timed out: {emitEvent}", ErrorCodes.OperationTimeout);

            return await tcs.Task;
        }
        finally
        {
            _pendingRequests.TryRemove(key, out _);
            _pendingByRequest.TryRemove(requestKey, out _);
        }
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }
        return null;
    }

    private async Task ScheduleReconnectAsync(CancellationToken cancellationToken)
    {
        if (_connectionState == ConnectionState.Connected) return;

        _connectionState = ConnectionState.Reconnecting;
        _reconnectAttempts++;

        var delay = Math.Min(1000 * Math.Pow(2, _reconnectAttempts - 1), 30000);

        await EmitEventAsync(EventType.Reconnected, new
        {
            Attempt = _reconnectAttempts,
            MaxAttempts = _config.ReconnectAttempts,
            Delay = delay
        });

        await Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken);

        if (_connectionState == ConnectionState.Reconnecting && !_manualDisconnect)
        {
            try
            {
                await ConnectAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Reconnection attempt {Attempt} failed", _reconnectAttempts);
            }
        }
    }

    private void StartHeartbeat()
    {
        _heartbeatTimer?.Change(TimeSpan.FromSeconds(_config.HeartbeatInterval), TimeSpan.FromSeconds(_config.HeartbeatInterval));
    }

    private void StopHeartbeat()
    {
        _heartbeatTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void OnHeartbeatTimer(object? state)
    {
        if (_socket?.Connected == true)
        {
            _logger.LogDebug("Sending heartbeat");
            // In a real implementation, this would send a ping to the server
        }
    }

    /// <summary>
    /// Disposes the client and releases all resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;

        try
        {
            DisconnectAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during disposal");
        }

        _heartbeatTimer?.Dispose();
        _tokenRefreshTimer?.Dispose();
        _connectionSemaphore.Dispose();
        _socket?.Dispose();
        _httpClient.Dispose();

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Invokes the configured TokenProvider and caches the fresh token along with
    /// its computed expiry (epoch millis). (FEAT-2026-0824-0040)
    /// </summary>
    private async Task ResolveTokenAsync()
    {
        var tok = await _config.TokenProvider!();
        if (tok == null || string.IsNullOrEmpty(tok.Token))
            throw new OddSocketsConnectionException("Token provider returned an empty token", ErrorCodes.ConnectionFailed);

        _token = tok.Token;
        _tokenExpiresAt = ExpiryFromToken(tok);
        _logger.LogInformation("Resolved minted token (identity: {Identity})", tok.Identity ?? "n/a");
    }

    /// <summary>
    /// Arms a one-shot timer to re-resolve the token ahead of its expiry, swap it
    /// into the live socket handshake auth, emit token_refreshed, then re-arm.
    /// </summary>
    private void ScheduleTokenRefresh()
    {
        if (_tokenExpiresAt <= 0)
        {
            _tokenRefreshTimer?.Dispose();
            _tokenRefreshTimer = null;
            return; // Unknown expiry: cannot schedule.
        }

        var delayMs = _tokenExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _config.TokenRefreshLeadMs;
        if (delayMs < 0) delayMs = 0;

        ArmTokenRefresh(delayMs);
    }

    /// <summary>
    /// Internal: arms the one-shot refresh timer for <paramref name="delayMs"/>
    /// milliseconds. On refresh failure the timer is re-armed using the
    /// provider's <see cref="OddSockets.Exceptions.TokenRetryAfterException"/>
    /// hint (fallback 30s) while the retry still lands inside the worker's 90s
    /// stale-while-refresh grace window. (FEAT-2026-1004-0110)
    /// </summary>
    private void ArmTokenRefresh(long delayMs)
    {
        _tokenRefreshTimer?.Dispose();
        _tokenRefreshTimer = null;

        _tokenRefreshTimer = new Timer(async _ =>
        {
            if (_connectionState != ConnectionState.Connected) return;
            try
            {
                await ResolveTokenAsync();
                // Swap the fresh token into the live handshake auth in place so a
                // future transport reconnect carries it; no active reconnect is forced.
                if (_socket != null)
                {
                    _socket.Options.Auth = new Dictionary<string, string>
                    {
                        ["token"] = _token ?? string.Empty,
                        ["userId"] = UserId
                    };
                }
                await EmitEventAsync(EventType.TokenRefreshed, new { ExpiresAt = _tokenExpiresAt });
                ScheduleTokenRefresh(); // Re-arm for the next cycle.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Token refresh failed");
                await EmitEventAsync(EventType.Error, ex);
                await EmitEventAsync(EventType.TokenRefreshFailed, ex);

                // Honor a provider Retry-After hint (fallback 30s) and retry as
                // long as the retry still lands inside the worker's 90s
                // stale-while-refresh grace past token expiry.
                var retrySec = 30;
                for (var e = ex; e != null; e = e.InnerException)
                {
                    if (e is OddSockets.Exceptions.TokenRetryAfterException raEx && raEx.RetryAfterSeconds > 0)
                    {
                        retrySec = raEx.RetryAfterSeconds;
                        break;
                    }
                }
                var retryMs = (long)retrySec * 1000;
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + retryMs < _tokenExpiresAt + 90000)
                {
                    ArmTokenRefresh(retryMs);
                }
            }
        }, null, (long)delayMs, Timeout.Infinite);
    }

    /// <summary>
    /// Derives the token expiry in epoch millis, preferring the explicit ExpiresAt
    /// / Exp fields and falling back to decoding the JWT.
    /// </summary>
    private static long ExpiryFromToken(OddSocketsToken tok)
    {
        if (!string.IsNullOrEmpty(tok.ExpiresAt))
        {
            var ms = ParseExpiresAt(tok.ExpiresAt!);
            if (ms > 0) return ms;
        }
        if (tok.Exp.HasValue && tok.Exp.Value > 0)
            return tok.Exp.Value * 1000;
        return ExpiryFromJwt(tok.Token);
    }

    /// <summary>
    /// Interprets an ExpiresAt value that may be a numeric epoch (seconds or millis)
    /// or an ISO-8601 timestamp, returning epoch millis.
    /// </summary>
    private static long ParseExpiresAt(string s)
    {
        if (long.TryParse(s, out var n))
            return n < 1_000_000_000_000L ? n * 1000 : n;

        if (DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var dto))
            return dto.ToUnixTimeMilliseconds();

        return 0;
    }

    /// <summary>
    /// Base64url-decodes a JWT payload and returns its exp claim as epoch millis,
    /// or 0 when the token is not a decodable JWT.
    /// </summary>
    private static long ExpiryFromJwt(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2) return 0;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            switch (payload.Length % 4)
            {
                case 2: payload += "=="; break;
                case 3: payload += "="; break;
            }
            var bytes = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var expSec))
                return expSec * 1000;
        }
        catch
        {
            // Not a decodable JWT; expiry unknown.
        }
        return 0;
    }

    private class WorkerAssignment
    {
        public string? Url { get; set; }
        public string? WorkerId { get; set; }
        public JsonElement? Session { get; set; }
    }
}
