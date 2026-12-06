using System.Collections.Concurrent;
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
        Func<System.Net.Http.HttpClient>? httpClientFactory = null
    )
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _transportFactory = transportFactory;
        _httpClientFactory = httpClientFactory;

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

    public async Task<McpOpResult> ConnectAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return McpOpResult.Fail("INVALID_ARGS", "server id 不能为空。");
        }

        var config = _store.Get(id);
        if (config == null)
        {
            return McpOpResult.Fail(McpErrorCodes.ServerNotFound, $"MCP server '{id}' 不存在。");
        }

        if (!config.Enabled)
        {
            return McpOpResult.Fail(
                McpErrorCodes.ServerNotFound,
                $"MCP server '{id}' 已禁用，请先启用后再连接。"
            );
        }

        string? validationError = McpConfigDocumentParser.Validate(config);
        if (validationError != null)
        {
            return McpOpResult.Fail(McpErrorCodes.ConfigError, validationError);
        }

        var gate = _gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var connection = _connections.GetOrAdd(
                id,
                key => new McpConnection { Config = config }
            );
            connection.Config = config;
            if (connection.Status == McpConnectionStatus.Connected)
            {
                return McpOpResult.Success("已连接。");
            }

            connection.Status = McpConnectionStatus.Connecting;
            connection.LastError = null;

            var transport = _transportFactory?.Invoke(config) ?? CreateTransport(config);
            IMcpProtocolInvoker invoker;
            McpProtocolClient? client = null;
            try
            {
                await transport.OpenAsync(ct).ConfigureAwait(false);
                client = new McpProtocolClient(transport, config.Id);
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
                        externalName = RegisterAdapter(config, tool, invoker, connection);
                        adapter = connection.Tools.FirstOrDefault(t =>
                            string.Equals(t.Name, externalName, StringComparison.OrdinalIgnoreCase)
                        );
                    }
                    catch (Exception ex)
                    {
                        // 单个工具注册失败：回滚该工具，不影响其它工具与连接。
                        RollbackTool(externalName);
                        HaloLogger.App.Warn(
                            $"MCP server '{config.Id}' 的工具 '{tool.Name}' 注册失败，已跳过：{HaloLogger.MaskSensitiveText(ex.Message)}"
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
                PublishChanged();
                return McpOpResult.Success($"已连接，发现 {adapters.Count} 个工具。");
            }
            catch (OperationCanceledException)
            {
                connection.Status = McpConnectionStatus.Error;
                connection.LastError = "连接被取消。";
                await RollbackConnectionAsync(connection).ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                connection.Status = McpConnectionStatus.Error;
                connection.LastError = HaloLogger.MaskSensitiveText(ex.Message);
                await RollbackConnectionAsync(connection).ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
                HaloLogger.App.Error($"MCP server '{config.Id}' 连接失败", ex);
                return McpOpResult.Fail(McpErrorCodes.ConnectError, connection.LastError);
            }
        }
        finally
        {
            gate.Release();
        }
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
        return await ConnectAsync(id, ct).ConfigureAwait(false);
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

        // 已存在连接：刷新以应用新配置；新 server 按 enabled 决定是否连接。
        if (_connections.ContainsKey(config.Id))
        {
            return await RefreshAsync(config.Id, ct).ConfigureAwait(false);
        }

        return config.Enabled
            ? await ConnectAsync(config.Id, ct).ConfigureAwait(false)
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
            ? await ConnectAsync(id, ct).ConfigureAwait(false)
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
                await ConnectAsync(config.Id, ct).ConfigureAwait(false);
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

        var adapter = new McpToolAdapter(
            externalName,
            config.Id,
            config.Name,
            tool.Name,
            tool.Description,
            normalizedSchema,
            invoker,
            () => connection.IsHealthy,
            null,
            config.RequireConfirm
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
