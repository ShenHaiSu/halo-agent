using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Validation;

namespace Host.Desktop.Mcp;

/// <summary>单个 server 的运行态（只存内存，不落盘；真相源是 servers.json）。</summary>
public sealed class McpConnection : IAsyncDisposable
{
    public McpServerConfig Config { get; set; } = default!;
    public IMcpTransport? Transport { get; set; }
    public McpProtocolClient? Client { get; set; }
    public McpConnectionStatus Status { get; set; } = McpConnectionStatus.Disconnected;
    public IReadOnlyList<McpToolAdapter> Tools { get; set; } = Array.Empty<McpToolAdapter>();
    public string? LastError { get; set; }

    /// <summary>连接建立时的配置指纹（传输/命令/参数/凭据/地址/超时哈希，名称与开关不计入）。</summary>
    public string? ConfigurationHash { get; set; }

    public int RegisteredToolCount => Tools.Count;

    public bool IsHealthy => Status == McpConnectionStatus.Connected;

    public async ValueTask DisposeAsync()
    {
        if (Transport is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }

        Transport = null;
        Client = null;
        Tools = Array.Empty<McpToolAdapter>();
        Status = McpConnectionStatus.Disconnected;
    }
}

/// <summary>连接状态机取值。</summary>
public enum McpConnectionStatus
{
    Disconnected,
    Connecting,
    Connected,
    Error,
}

/// <summary>
/// 多 server 生命周期编排：连接/断开/刷新 + 工具与动态 schema 成对注册/反注册。
/// 不做协议报文、不做传输；每 server 一个信号量串行化，不同 server 可并行。
/// </summary>
public sealed class McpClientManager : IAsyncDisposable
{
    private readonly IMcpServerConfigStore _store;
    private readonly ToolRegistry _tools;
    private readonly Func<McpServerConfig, IMcpTransport>? _transportFactory;
    private readonly Func<System.Net.Http.HttpClient>? _httpClientFactory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, McpConnection> _connections =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>单工作区装配上限（当前单工作区即全局，超限拒绝新连接）。</summary>
    public const int MaxActiveServers = 16;

    /// <summary>连接缓存上限（含断开占位，超限按最久未用逐出）。</summary>
    public const int MaxCachedConnections = 64;
    private readonly ConcurrentDictionary<string, int> _activeCalls =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastUsedAt =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<McpOpResult>> _connecting =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _connectingLock = new();
    private readonly McpCallRegistry _calls = new();

    /// <summary>连接审计落盘根目录（与调用审计同一文件；为空则按默认临时目录）。</summary>
    private readonly string? _auditRoot;

    /// <summary>
    /// 只读反查表（external → 远端名/serverId）：仅供 UNKNOWN_TOOL 建议文本读取，不做调度路由。
    /// RegisterAdapter/UnregisterTool/RollbackTool 同步维护。
    /// </summary>
    private readonly ConcurrentDictionary<string, McpToolRef> _externalToRef =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    private sealed record McpToolRef(string External, string Remote, string ServerId);

    public McpClientManager(
        IMcpServerConfigStore store,
        ToolRegistry tools,
        Func<McpServerConfig, IMcpTransport>? transportFactory = null,
        Func<System.Net.Http.HttpClient>? httpClientFactory = null,
        string? auditRoot = null
    )
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _transportFactory = transportFactory;
        _httpClientFactory = httpClientFactory;
        _auditRoot = auditRoot;

        // 注入只读建议委托：UNKNOWN_TOOL 时拼「可能想调用的是 mcp_*」文本（不改名、不代调）。
        _tools.McpNameSuggester = SuggestMcpName;

        // 发现式元工具（Direct）：让模型先 mcp_discover 列工具，再 Hidden 调用具体 mcp_ 工具。
        // handler 与动态 schema 成对注册（与 RegisterAdapter / 插件 RegisterTool 同构），
        // 否则声明放行但 Validate 判 UNKNOWN_TOOL。
        var discover = new McpDiscoverTool(
            () => ListServerDtos().ToList(),
            id => ListToolDtos(id).ToList(),
            names => _tools.ActivateDiscovered(names)
        );
        _tools.Register(discover);
        try
        {
            ToolCallValidator.RegisterDynamicSchema(
                discover.Name,
                discover.GetDefinition().ParametersJson
            );
        }
        catch
        {
            // 坏 schema 不阻断构造（与插件侧语义一致：不入库即可用默认透传）。
        }
    }

    /// <summary>运行态快照（状态与工具数来自内存，配置字段来自 Store）。</summary>
    public IReadOnlyList<McpConnection> Connections =>
        _connections.Values.OrderBy(c => c.Config.Id, StringComparer.Ordinal).ToList();

    /// <summary>
    /// 把 mcp_discover 与当前已连接 server 的工具注册进目标 registry（供子代理角色使用）。
    /// 子代理用独立 registry，默认不含 MCP 工具；主模型 spawn 子代理执行 MCP 任务时需要它。
    /// </summary>
    public void RegisterToolsInto(ToolRegistry target)
    {
        if (target == null)
        {
            return;
        }

        target.Register(
            new McpDiscoverTool(
                () => ListServerDtos().ToList(),
                id => ListToolDtos(id).ToList(),
                names => target.ActivateDiscovered(names)
            )
        );
        foreach (var connection in _connections.Values)
        {
            foreach (var adapter in connection.Tools)
            {
                try
                {
                    target.Register(adapter);
                }
                catch
                {
                    // 单个工具注册失败不影响其它。
                }
            }
        }
    }

    /// <summary>
    /// 连接指定 server。pin 供探测与前台操作使用：同乘在途握手、失败指纹下重握；
    /// 非 pin 的后台恢复遇到失败指纹直接返回，不重复握手。
    /// </summary>
    public Task<McpOpResult> ConnectAsync(
        string id,
        bool pin = false,
        CancellationToken ct = default
    ) => ConnectInternalAsync(id, pin, bypassDisabledCheck: false, ct);

    /// <summary>
    /// 连通性探测：读存量配置做一次 pin 握手；已禁用的服务临时绕过启用检查但不写回，
    /// 测完保留连接且不污染配置列表。
    /// </summary>
    public Task<McpOpResult> TestConnectionAsync(string id, CancellationToken ct = default) =>
        ConnectInternalAsync(id, pin: true, bypassDisabledCheck: true, ct);

    /// <summary>会话停止入口：取消该会话的在途远端调用，不关闭共享连接。</summary>
    public void CancelSessionCalls(string sessionId) => _calls.CancelSessionCalls(sessionId);

    private async Task<McpOpResult> ConnectInternalAsync(
        string id,
        bool pin,
        bool bypassDisabledCheck,
        CancellationToken ct
    )
    {
        var attemptSw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(id))
        {
            McpAuditLog.AppendConnect(
                _auditRoot,
                id ?? string.Empty,
                string.Empty,
                false,
                0,
                attemptSw.ElapsedMilliseconds,
                "INVALID_ARGS"
            );
            return McpOpResult.Fail("INVALID_ARGS", "server id 不能为空。");
        }

        var config = _store.Get(id);
        if (config == null)
        {
            McpAuditLog.AppendConnect(
                _auditRoot,
                id,
                string.Empty,
                false,
                0,
                attemptSw.ElapsedMilliseconds,
                McpErrorCodes.ServerNotFound
            );
            return McpOpResult.Fail(McpErrorCodes.ServerNotFound, $"MCP server '{id}' 不存在。");
        }

        if (!config.Enabled && !bypassDisabledCheck)
        {
            McpAuditLog.AppendConnect(
                _auditRoot,
                id,
                config.Transport ?? string.Empty,
                false,
                0,
                attemptSw.ElapsedMilliseconds,
                McpErrorCodes.ServerNotFound
            );
            return McpOpResult.Fail(
                McpErrorCodes.ServerNotFound,
                $"MCP server '{id}' 已禁用，请先启用后再连接。"
            );
        }

        string? validationError = McpConfigDocumentParser.Validate(config);
        if (validationError != null)
        {
            McpAuditLog.AppendConnect(
                _auditRoot,
                id,
                config.Transport ?? string.Empty,
                false,
                0,
                attemptSw.ElapsedMilliseconds,
                McpErrorCodes.ConfigError
            );
            return McpOpResult.Fail(McpErrorCodes.ConfigError, validationError);
        }

        if (pin)
        {
            _activeCalls.AddOrUpdate(id, 1, (_, current) => current + 1);
        }

        try
        {
            Task<McpOpResult> handshake;
            bool created;
            lock (_connectingLock)
            {
                created = !_connecting.TryGetValue(id, out handshake!);
                if (created)
                {
                    handshake = ConnectWithCacheAsync(id, config, pin, ct);
                    _connecting[id] = handshake;
                }
            }

            try
            {
                return await handshake.ConfigureAwait(false);
            }
            finally
            {
                if (created)
                {
                    ((ICollection<KeyValuePair<string, Task<McpOpResult>>>)_connecting).Remove(
                        new KeyValuePair<string, Task<McpOpResult>>(id, handshake)
                    );
                }
            }
        }
        finally
        {
            if (pin)
            {
                _activeCalls.AddOrUpdate(id, 0, (_, current) => current > 0 ? current - 1 : 0);
            }
        }
    }

    private async Task<McpOpResult> ConnectWithCacheAsync(
        string id,
        McpServerConfig config,
        bool pin,
        CancellationToken ct
    )
    {
        var gate = _gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        var connectSw = System.Diagnostics.Stopwatch.StartNew();
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = _store.Get(id) ?? config;
            McpConnection? connection = null;
            if (!_connections.TryGetValue(id, out connection))
            {
                // 新占位先逐出再加入，避免“先加入后检查”导致一次多踢。
                while (_connections.Count >= MaxCachedConnections)
                {
                    if (!await TryEvictLeastRecentlyUsedAsync(id).ConfigureAwait(false))
                    {
                        McpAuditLog.AppendConnect(
                            _auditRoot,
                            id,
                            current.Transport ?? string.Empty,
                            false,
                            0,
                            connectSw.ElapsedMilliseconds,
                            McpErrorCodes.LimitExceeded
                        );
                        return McpOpResult.Fail(
                            McpErrorCodes.LimitExceeded,
                            "连接缓存已满且无可逐出的空闲连接，请先断开不用的服务。"
                        );
                    }
                }

                connection = _connections.GetOrAdd(
                    id,
                    key => new McpConnection { Config = current }
                );
            }

            if (connection.Status == McpConnectionStatus.Error)
            {
                if (!pin)
                {
                    McpAuditLog.AppendConnect(
                        _auditRoot,
                        id,
                        current.Transport ?? string.Empty,
                        false,
                        0,
                        connectSw.ElapsedMilliseconds,
                        McpErrorCodes.ConnectError
                    );
                    return McpOpResult.Fail(
                        McpErrorCodes.ConnectError,
                        connection.LastError ?? "连接失败，稍后可手动重试。"
                    );
                }

                // 计数含本次（入口先加 1），大于 1 说明另有驻留使用者在用旧连接，暂不重握。
                if (GetActiveCallCount(id) > 1)
                {
                    McpAuditLog.AppendConnect(
                        _auditRoot,
                        id,
                        current.Transport ?? string.Empty,
                        false,
                        0,
                        connectSw.ElapsedMilliseconds,
                        McpErrorCodes.ConnectError
                    );
                    return McpOpResult.Fail(
                        McpErrorCodes.ConnectError,
                        connection.LastError ?? "连接失败，有探测正在进行，稍后重试。"
                    );
                }

                await CloseTransportOnlyAsync(connection).ConfigureAwait(false);
            }

            if (connection.Status == McpConnectionStatus.Connected)
            {
                connection.Config = current;
                connection.ConfigurationHash ??= ComputeConfigurationHash(current);
                _lastUsedAt[id] = DateTimeOffset.UtcNow;
                McpAuditLog.AppendConnect(
                    _auditRoot,
                    id,
                    current.Transport ?? string.Empty,
                    true,
                    connection.RegisteredToolCount,
                    connectSw.ElapsedMilliseconds,
                    null
                );
                return McpOpResult.Success("已连接。");
            }

            int activeOthers = 0;
            foreach (var entry in _connections)
            {
                if (
                    !string.Equals(entry.Key, id, StringComparison.OrdinalIgnoreCase)
                    && entry.Value.Status == McpConnectionStatus.Connected
                )
                {
                    activeOthers++;
                }
            }

            if (activeOthers >= MaxActiveServers)
            {
                McpAuditLog.AppendConnect(
                    _auditRoot,
                    id,
                    current.Transport ?? string.Empty,
                    false,
                    0,
                    connectSw.ElapsedMilliseconds,
                    McpErrorCodes.LimitExceeded
                );
                return McpOpResult.Fail(
                    McpErrorCodes.LimitExceeded,
                    $"已连接服务达到上限 {MaxActiveServers} 个，请先断开不用的服务。"
                );
            }

            connection.Config = current;
            connection.Status = McpConnectionStatus.Connecting;
            connection.LastError = null;

            var transport = _transportFactory?.Invoke(current) ?? CreateTransport(current);
            IMcpProtocolInvoker invoker;
            McpProtocolClient? client = null;
            try
            {
                await transport.OpenAsync(ct).ConfigureAwait(false);
                client = new McpProtocolClient(transport, current.Id);
                await client.InitializeAsync(ct).ConfigureAwait(false);
                invoker = client;

                var remoteTools = await client.ListToolsAsync(ct).ConfigureAwait(false);
                var adapters = new List<McpToolAdapter>();
                foreach (var tool in remoteTools)
                {
                    ct.ThrowIfCancellationRequested();
                    McpToolAdapter? adapter = null;
                    string externalName = string.Empty;
                    try
                    {
                        externalName = RegisterAdapter(current, tool, invoker, connection);
                        adapter = connection.Tools.FirstOrDefault(t =>
                            string.Equals(t.Name, externalName, StringComparison.OrdinalIgnoreCase)
                        );
                    }
                    catch (Exception ex)
                    {
                        // 单个工具注册失败：回滚该工具，不影响其它工具与连接。
                        RollbackTool(externalName);
                        HaloLogger.App.Warn(
                            $"MCP server '{current.Id}' 的工具 '{tool.Name}' 注册失败，已跳过：{HaloLogger.MaskSensitiveText(ex.Message)}"
                        );
                        continue;
                    }

                    if (adapter != null)
                    {
                        adapters.Add(adapter);
                    }
                }

                connection.Transport = transport;
                connection.Client = client;
                connection.Tools = adapters;
                connection.Status = McpConnectionStatus.Connected;
                connection.ConfigurationHash = ComputeConfigurationHash(current);
                connection.LastError = null;
                _lastUsedAt[id] = DateTimeOffset.UtcNow;
                PublishChanged();
                McpAuditLog.AppendConnect(
                    _auditRoot,
                    id,
                    current.Transport ?? string.Empty,
                    true,
                    adapters.Count,
                    connectSw.ElapsedMilliseconds,
                    null
                );
                return McpOpResult.Success($"已连接，发现 {adapters.Count} 个工具。");
            }
            catch (OperationCanceledException)
            {
                connection.Status = McpConnectionStatus.Error;
                connection.LastError = "连接被取消。";
                await RollbackConnectionAsync(connection).ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
                McpAuditLog.AppendConnect(
                    _auditRoot,
                    id,
                    current.Transport ?? string.Empty,
                    false,
                    0,
                    connectSw.ElapsedMilliseconds,
                    McpErrorCodes.Cancelled
                );
                throw;
            }
            catch (Exception ex)
            {
                connection.Status = McpConnectionStatus.Error;
                connection.LastError = HaloLogger.MaskSensitiveText(ex.Message);
                await RollbackConnectionAsync(connection).ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
                HaloLogger.App.Error($"MCP server '{current.Id}' 连接失败", ex);
                McpAuditLog.AppendConnect(
                    _auditRoot,
                    id,
                    current.Transport ?? string.Empty,
                    false,
                    0,
                    connectSw.ElapsedMilliseconds,
                    McpErrorCodes.ConnectError
                );
                return McpOpResult.Fail(McpErrorCodes.ConnectError, connection.LastError);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private int GetActiveCallCount(string id) =>
        _activeCalls.TryGetValue(id, out int count) ? count : 0;

    private static async Task CloseTransportOnlyAsync(McpConnection connection)
    {
        var transport = connection.Transport;
        connection.Transport = null;
        connection.Client = null;
        if (transport != null)
        {
            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // 失败指纹已落盘，旧传输释放尽力而为。
            }
        }
    }

    private async Task<bool> TryEvictLeastRecentlyUsedAsync(string exceptId)
    {
        string? victim = null;
        var oldest = DateTimeOffset.MaxValue;
        foreach (var entry in _connections)
        {
            if (string.Equals(entry.Key, exceptId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (_connecting.ContainsKey(entry.Key) || GetActiveCallCount(entry.Key) > 0)
            {
                continue;
            }

            var stamp = _lastUsedAt.TryGetValue(entry.Key, out var at)
                ? at
                : DateTimeOffset.MinValue;
            if (stamp < oldest)
            {
                oldest = stamp;
                victim = entry.Key;
            }
        }

        if (victim == null)
        {
            return false;
        }

        try
        {
            await DisconnectAsync(victim, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 逐出单个连接失败不阻断新连接，尽力而为。
        }

        _connections.TryRemove(victim, out _);
        _lastUsedAt.TryRemove(victim, out _);
        return true;
    }

    private static string ComputeConfigurationHash(McpServerConfig config)
    {
        var builder = new StringBuilder();
        builder.Append(config.Transport ?? string.Empty).Append('\0');
        builder.Append(config.Command ?? string.Empty).Append('\0');
        foreach (var arg in config.Args ?? Array.Empty<string>())
        {
            builder.Append(arg).Append('');
        }

        builder.Append('\0');
        foreach (
            var credential in (config.Env ?? Array.Empty<McpCredential>()).OrderBy(
                c => c.Key,
                StringComparer.Ordinal
            )
        )
        {
            builder
                .Append(credential.Key)
                .Append('=')
                .Append(credential.Encrypted ?? string.Empty)
                .Append('');
        }

        builder.Append('\0');
        builder.Append(config.Url ?? string.Empty).Append('\0');
        foreach (
            var header in (config.Headers ?? Array.Empty<McpCredential>()).OrderBy(
                h => h.Key,
                StringComparer.Ordinal
            )
        )
        {
            builder
                .Append(header.Key)
                .Append('=')
                .Append(header.Encrypted ?? string.Empty)
                .Append('');
        }

        builder.Append('\0');
        builder.Append(config.TimeoutSeconds);
        using var sha = SHA256.Create();
        byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(digest);
    }

    public async Task<McpOpResult> DisconnectAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return McpOpResult.Fail("INVALID_ARGS", "server id 不能为空。");
        }

        if (!_connections.TryGetValue(id, out var connection))
        {
            return McpOpResult.Success("已断开。");
        }

        var gate = _gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (connection.Status == McpConnectionStatus.Disconnected)
            {
                return McpOpResult.Success("已断开。");
            }

            foreach (var adapter in connection.Tools)
            {
                try
                {
                    UnregisterTool(adapter.Name);
                }
                catch (Exception ex)
                {
                    HaloLogger.App.Warn(
                        $"MCP server '{id}' 反注册工具 '{adapter.Name}' 失败：{HaloLogger.MaskSensitiveText(ex.Message)}"
                    );
                }
            }

            connection.Tools = Array.Empty<McpToolAdapter>();
            if (connection.Transport != null)
            {
                await connection.Transport.DisposeAsync().ConfigureAwait(false);
            }

            connection.Transport = null;
            connection.Client = null;
            connection.Status = McpConnectionStatus.Disconnected;
            PublishChanged();
            return McpOpResult.Success("已断开。");
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"MCP server '{id}' 断开失败", ex);
            return McpOpResult.Fail(
                McpErrorCodes.InvokeError,
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>刷新工具列表：等价 Disconnect + Connect。</summary>
    public async Task<McpOpResult> RefreshAsync(string id, CancellationToken ct = default)
    {
        await DisconnectAsync(id, ct).ConfigureAwait(false);
        return await ConnectAsync(id, false, ct).ConfigureAwait(false);
    }

    public async Task<McpOpResult> RemoveServerAsync(string id, CancellationToken ct = default)
    {
        await DisconnectAsync(id, ct).ConfigureAwait(false);
        _connections.TryRemove(id, out _);
        bool removed = _store.Remove(id);
        PublishChanged();
        return removed
            ? McpOpResult.Success("已删除。")
            : McpOpResult.Fail(McpErrorCodes.ServerNotFound, $"MCP server '{id}' 不存在。");
    }

    /// <summary>
    /// 新增或整体替换一个 server：先落盘（凭据加密），再按 enabled 状态连接或断开。
    /// 落盘失败抛 <see cref="McpConfigValidationException"/> 由桥层转错误信封。
    /// </summary>
    public async Task<McpOpResult> UpsertAsync(
        McpServerConfig config,
        IReadOnlyDictionary<string, string?>? secrets,
        CancellationToken ct = default
    )
    {
        if (config == null)
        {
            return McpOpResult.Fail("INVALID_ARGS", "配置不能为空。");
        }

        _store.Upsert(config, secrets);
        PublishChanged();

        // 指纹一致只更新配置不断连；指纹变化才刷新；未连接时按开关决定是否连接。
        if (_connections.TryGetValue(config.Id, out var existing))
        {
            string freshHash = ComputeConfigurationHash(config);
            if (string.Equals(freshHash, existing.ConfigurationHash, StringComparison.Ordinal))
            {
                existing.Config = config;
                PublishChanged();
                if (config.Enabled && existing.Status != McpConnectionStatus.Connected)
                {
                    return await ConnectAsync(config.Id, false, ct).ConfigureAwait(false);
                }

                return McpOpResult.Success("已保存。");
            }

            return await RefreshAsync(config.Id, ct).ConfigureAwait(false);
        }

        return config.Enabled
            ? await ConnectAsync(config.Id, false, ct).ConfigureAwait(false)
            : McpOpResult.Success("已保存（未启用）。");
    }

    /// <summary>启停开关：写配置后按新状态连接或断开（幂等）。</summary>
    public async Task<McpOpResult> SetEnabledAsync(
        string id,
        bool enabled,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return McpOpResult.Fail("INVALID_ARGS", "server id 不能为空。");
        }

        if (_store.Get(id) == null)
        {
            return McpOpResult.Fail(McpErrorCodes.ServerNotFound, $"MCP server '{id}' 不存在。");
        }

        _store.SetEnabled(id, enabled);
        return enabled
            ? await ConnectAsync(id, false, ct).ConfigureAwait(false)
            : await DisconnectAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>启动恢复：对 enabled 的 server 逐个连接，单个失败只置 Error 不影响其它。</summary>
    public async Task RestoreAsync(CancellationToken ct = default)
    {
        foreach (var config in _store.List())
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (!config.Enabled)
            {
                continue;
            }

            try
            {
                var outcome = await ConnectAsync(config.Id, false, ct).ConfigureAwait(false);
                if (!outcome.Ok)
                {
                    HaloLogger.App.Warn(
                        $"MCP server '{config.Id}' 启动恢复失败：{HaloLogger.MaskSensitiveText(outcome.Message ?? outcome.Code ?? "未知错误")}"
                    );
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                HaloLogger.App.Warn(
                    $"MCP server '{config.Id}' 启动恢复失败：{HaloLogger.MaskSensitiveText(ex.Message)}"
                );
            }
        }
    }

    /// <summary>前端列表 DTO：状态与工具数来自内存，凭据只给掩码。</summary>
    public IReadOnlyList<McpServerListItemDto> ListServerDtos()
    {
        return _store
            .List()
            .Select(config =>
            {
                _connections.TryGetValue(config.Id, out var connection);
                var status = connection?.Status ?? McpConnectionStatus.Disconnected;
                return new McpServerListItemDto(
                    config.Id,
                    config.Name,
                    config.Enabled,
                    config.Transport,
                    MapStatus(status),
                    connection?.RegisteredToolCount ?? 0,
                    connection?.LastError
                );
            })
            .OrderBy(d => d.Id, StringComparer.Ordinal)
            .ToList();
    }

    public McpServerDetailDto? GetServerDetailDto(string id)
    {
        var config = _store.Get(id);
        if (config == null)
        {
            return null;
        }

        _connections.TryGetValue(config.Id, out var connection);
        return new McpServerDetailDto(
            config.Id,
            config.Name,
            config.Enabled,
            config.Transport,
            MapStatus(connection?.Status ?? McpConnectionStatus.Disconnected),
            connection?.RegisteredToolCount ?? 0,
            connection?.LastError,
            config.Command,
            config.Args,
            config.Url,
            config.TimeoutSeconds,
            config.RequireConfirm,
            config.Env.Select(c => new McpCredentialViewDto(c.Key, c.Masked, c.HasValue)).ToList(),
            config
                .Headers.Select(c => new McpCredentialViewDto(c.Key, c.Masked, c.HasValue))
                .ToList()
        );
    }

    public IReadOnlyList<McpToolViewDto> ListToolDtos(string id)
    {
        return _connections.TryGetValue(id, out var connection)
            ? connection
                .Tools.Select(t => new McpToolViewDto(
                    t.Name,
                    t.RemoteName,
                    t.Description,
                    t.InputSchemaJson
                ))
                .OrderBy(d => d.ExternalName, StringComparer.Ordinal)
                .ToList()
            : Array.Empty<McpToolViewDto>();
    }

    /// <summary>
    /// 调用前五检：存量配置/启用开关/配置指纹/连接状态/工具归属，任一项不满足直接返回错误码，
    /// 不进入传输层。供适配器入口与直调方共用。
    /// </summary>
    public bool TryCheckInvoke(
        string serverId,
        string remoteName,
        out string? errorCode,
        out string? errorMessage
    )
    {
        var config = _store.Get(serverId);
        if (config == null)
        {
            errorCode = McpErrorCodes.ToolNotFound;
            errorMessage = $"MCP server '{serverId}' 不存在，工具 '{remoteName}' 不可用。";
            return false;
        }

        if (!config.Enabled)
        {
            errorCode = McpErrorCodes.Unavailable;
            errorMessage = $"MCP server '{serverId}' 已禁用，工具 '{remoteName}' 暂不可用。";
            return false;
        }

        if (!_connections.TryGetValue(serverId, out var connection))
        {
            errorCode = McpErrorCodes.Unavailable;
            errorMessage = $"MCP server '{serverId}' 未连接，工具 '{remoteName}' 暂不可用。";
            return false;
        }

        if (
            connection.ConfigurationHash == null
            || !string.Equals(
                connection.ConfigurationHash,
                ComputeConfigurationHash(config),
                StringComparison.Ordinal
            )
        )
        {
            errorCode = McpErrorCodes.Unavailable;
            errorMessage = $"MCP server '{serverId}' 配置已变更，工具 '{remoteName}' 需重连后可用。";
            return false;
        }

        if (connection.Status != McpConnectionStatus.Connected)
        {
            errorCode = McpErrorCodes.Unavailable;
            errorMessage = $"MCP server '{serverId}' 连接不可用，工具 '{remoteName}' 暂不可用。";
            return false;
        }

        bool owned = connection.Tools.Any(t =>
            string.Equals(t.RemoteName, remoteName, StringComparison.Ordinal)
        );
        if (!owned)
        {
            errorCode = McpErrorCodes.ToolNotFound;
            errorMessage = $"MCP 工具 '{remoteName}' 不在 server '{serverId}' 的发现列表中。";
            return false;
        }

        errorCode = null;
        errorMessage = null;
        return true;
    }

    /// <summary>
    /// 直调远端工具：先过调用前五检，再进传输；失败返回错误码不抛异常。
    /// 适配器走各自确认与审计链路，默认不经此方法。
    /// </summary>
    public async Task<ToolResult> InvokeAsync(
        string serverId,
        string remoteName,
        JsonElement arguments,
        CancellationToken ct = default
    )
    {
        if (!TryCheckInvoke(serverId, remoteName, out var errorCode, out var errorMessage))
        {
            return ToolResult.FailCode(
                errorCode ?? McpErrorCodes.Unavailable,
                errorMessage ?? $"MCP 工具 '{remoteName}' 暂不可用。"
            );
        }

        if (!_connections.TryGetValue(serverId, out var connection) || connection.Client == null)
        {
            return ToolResult.FailCode(
                McpErrorCodes.Unavailable,
                $"MCP server '{serverId}' 连接不可用，工具 '{remoteName}' 暂不可用。"
            );
        }

        _lastUsedAt[serverId] = DateTimeOffset.UtcNow;
        try
        {
            var result = await connection
                .Client.CallToolAsync(remoteName, arguments, ct)
                .ConfigureAwait(false);
            if (result?.IsError == true)
            {
                return ToolResult.FailCode(
                    McpErrorCodes.ToolError,
                    string.IsNullOrEmpty(result.Text) ? "MCP 工具返回错误（无详细信息）。" : result.Text
                );
            }

            string text = result?.Text ?? string.Empty;
            if (result?.StructuredContentJson != null)
            {
                text = string.IsNullOrEmpty(text)
                    ? result.StructuredContentJson
                    : text + "\n" + result.StructuredContentJson;
            }

            return ToolResult.Ok(text);
        }
        catch (OperationCanceledException)
        {
            return ToolResult.FailCode(
                ct.IsCancellationRequested ? McpErrorCodes.Cancelled : McpErrorCodes.Timeout,
                ct.IsCancellationRequested ? "MCP 工具调用已被取消。" : "MCP 工具调用超时。"
            );
        }
        catch (McpProtocolException ex)
        {
            return ToolResult.FailCode(
                $"MCP_{ex.Code}",
                $"MCP 协议错误：{HaloLogger.MaskSensitiveText(ex.Message)}"
            );
        }
        catch (Exception ex) when (ex is McpTransportException || ex is McpServerExitedException)
        {
            return ToolResult.FailCode(
                McpErrorCodes.Disconnected,
                $"MCP 连接已断开：{HaloLogger.MaskSensitiveText(ex.Message)}"
            );
        }
        catch (Exception ex)
        {
            return ToolResult.FailCode(
                McpErrorCodes.TransportError,
                $"MCP 工具调用异常：{HaloLogger.MaskSensitiveText(ex.Message)}"
            );
        }
    }

    private bool IsConnectionHealthy(string id) =>
        _connections.TryGetValue(id, out var connection)
        && connection.Status == McpConnectionStatus.Connected;

    private bool HasRemoteTool(string serverId, string? remoteName) =>
        !string.IsNullOrWhiteSpace(remoteName)
        && _connections.TryGetValue(serverId, out var connection)
        && connection.Tools.Any(t =>
            string.Equals(t.RemoteName, remoteName, StringComparison.Ordinal)
        );

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var id in _connections.Keys.ToList())
        {
            try
            {
                await DisconnectAsync(id, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 退出阶段 best effort。
            }
        }

        _calls.DisposeAll();
        _connections.Clear();
        _tools.ClearDiscoverActivated();

        try
        {
            _tools.Unregister(McpDiscoverTool.ToolName);
        }
        catch
        {
            // 退出阶段 best effort。
        }

        try
        {
            ToolCallValidator.UnregisterDynamicSchema(McpDiscoverTool.ToolName);
        }
        catch
        {
            // 退出阶段 best effort。
        }
    }

    private string RegisterAdapter(
        McpServerConfig config,
        McpRemoteTool tool,
        IMcpProtocolInvoker invoker,
        McpConnection connection
    )
    {
        string baseName = McpNaming.ToolName(config.Id, tool.Name);
        var used = new HashSet<string>(
            _tools.ToolNames.Where(n => !connection.Tools.Any(t => t.Name == n)),
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var existing in connection.Tools)
        {
            used.Add(existing.Name);
        }

        string externalName = McpNaming.EnsureUnique(
            baseName,
            used,
            StringComparer.OrdinalIgnoreCase
        );

        string normalizedSchema = McpSchemaNormalizer.Normalize(tool.InputSchemaJson);

        string serverId = config.Id;
        string remoteName = tool.Name;
        var adapter = new McpToolAdapter(
            externalName,
            serverId,
            config.Name,
            remoteName,
            tool.Description,
            normalizedSchema,
            invoker,
            () => IsConnectionHealthy(serverId),
            name => HasRemoteTool(serverId, name),
            config.RequireConfirm,
            _calls,
            (sid, remote) =>
            {
                bool ok = TryCheckInvoke(sid, remote, out var code, out var message);
                return (ok, code, message);
            }
        );

        // schema 与 handler 成对：schema 先注册（坏 schema 抛异常则不入库），handler 失败回滚 schema。
        ToolCallValidator.RegisterDynamicSchema(externalName, normalizedSchema);
        try
        {
            _tools.Register(adapter);
        }
        catch
        {
            ToolCallValidator.UnregisterDynamicSchema(externalName);
            throw;
        }

        connection.Tools = connection.Tools.Append(adapter).ToList();
        _externalToRef[externalName] = new McpToolRef(externalName, tool.Name, config.Id);
        return externalName;
    }

    private void RollbackTool(string externalName)
    {
        if (string.IsNullOrWhiteSpace(externalName))
        {
            return;
        }

        try
        {
            ToolCallValidator.UnregisterDynamicSchema(externalName);
        }
        catch
        {
            // 忽略。
        }

        _externalToRef.TryRemove(externalName, out _);
    }

    private void UnregisterTool(string externalName)
    {
        try
        {
            _tools.Unregister(externalName);
        }
        catch
        {
            // 单个反注册失败不掩盖 schema 清理。
        }

        ToolCallValidator.UnregisterDynamicSchema(externalName);
        _tools.DeactivateDiscovered(externalName);
        _externalToRef.TryRemove(externalName, out _);
    }

    /// <summary>
    /// 只读建议（供 ToolRegistry.McpNameSuggester 调用）：按 `.` 从后往前取后缀，反查远端名唯一命中→建议外名；
    /// 歧义→候选列表；无命中→server 猜测（唯一候选才给）。大小写/连字符差异经 NormalizeSegment 归一后比对。
    /// 不改名、不代调。
    /// </summary>
    public McpNameSuggestion? SuggestMcpName(string originalName)
    {
        string raw = (originalName ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return null;
        }

        // 1. 按 `.` 从后往前取后缀（最长先中）：a.b.foo → b.foo → foo。
        var suffixes = new List<string>();
        if (raw.Contains('.'))
        {
            string[] parts = raw.Split('.');
            for (int i = 1; i < parts.Length; i++)
            {
                string suffix = string.Join(".", parts.Skip(i));
                if (!string.IsNullOrWhiteSpace(suffix))
                {
                    suffixes.Add(suffix);
                }
            }
        }
        else
        {
            suffixes.Add(raw);
        }

        // 2~3. 逐后缀反查（NormalizeSegment 归一后比对）。
        foreach (var suffix in suffixes)
        {
            string normSuffix = McpNaming.NormalizeSegment(suffix);
            var matches = _externalToRef
                .Values.Where(r =>
                    string.Equals(
                        McpNaming.NormalizeSegment(r.Remote),
                        normSuffix,
                        StringComparison.Ordinal
                    )
                )
                .ToList();

            if (matches.Count == 1)
            {
                return new McpNameSuggestion(
                    raw,
                    matches[0].External,
                    Array.Empty<string>(),
                    matches[0].ServerId
                );
            }

            if (matches.Count > 1)
            {
                var candidates = matches
                    .Select(m => m.External)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(3)
                    .ToList();
                return new McpNameSuggestion(raw, null, candidates, null);
            }
        }

        // 4. 无命中：server 猜测仅当唯一候选，否则只给 mcp_discover({})。
        string? serverGuess = null;
        if (raw.Contains('.'))
        {
            string head = raw.Split('.')[0];
            var servers = _externalToRef
                .Values.Where(r =>
                    string.Equals(
                        McpNaming.NormalizeSegment(r.ServerId),
                        McpNaming.NormalizeSegment(head),
                        StringComparison.Ordinal
                    )
                )
                .Select(r => r.ServerId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (servers.Count == 1)
            {
                serverGuess = servers[0];
            }
        }

        return new McpNameSuggestion(raw, null, Array.Empty<string>(), serverGuess);
    }

    private async Task RollbackConnectionAsync(McpConnection connection)
    {
        foreach (var adapter in connection.Tools)
        {
            UnregisterTool(adapter.Name);
        }

        connection.Tools = Array.Empty<McpToolAdapter>();
        connection.Client = null;
        connection.Transport = null;
        await ValueTask.CompletedTask.ConfigureAwait(false);
    }

    private IMcpTransport CreateTransport(McpServerConfig config) =>
        config.Transport switch
        {
            McpTransports.Sse => new SseTransport(config, config.Id, _httpClientFactory),
            McpTransports.StreamableHttp
                => new StreamableHttpTransport(config, config.Id, _httpClientFactory),
            _ => new StdioTransport(config, config.Id),
        };

    private static string MapStatus(McpConnectionStatus status) =>
        status switch
        {
            McpConnectionStatus.Connected => "connected",
            McpConnectionStatus.Connecting => "connecting",
            McpConnectionStatus.Error => "error",
            _ => "disconnected",
        };

    private static void PublishChanged() =>
        HaloAgent.Bridge.Contracts.BridgeEvents.Publish("config:mcp-changed", null);
}
