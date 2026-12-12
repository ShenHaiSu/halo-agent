using System.Text.Json;
using HaloAgent.Bridge.Contracts;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Bridge;

/// <summary>
/// MCP 服务器管理桥方法（最小集）：全部返回 Task&lt;BridgeResponse&lt;T&gt;&gt;，
/// 只做参数校验 + 委托 Manager/Store + 错误信封，不放业务逻辑。
/// </summary>
public sealed partial class HostBridgeFacade
{
    private Host.Desktop.Mcp.McpClientManager? _mcpManager;

    private Host.Desktop.Mcp.McpClientManager McpManagerInternal =>
        _mcpManager ??= BuildDefaultMcpManager();

    private Host.Desktop.Mcp.McpClientManager BuildDefaultMcpManager()
    {
        var store = new Host.Desktop.Mcp.McpServerConfigStore(_storageManager.McpServersFilePath);
        return new Host.Desktop.Mcp.McpClientManager(
            store,
            ToolRegistryInternal,
            auditRoot: _storageManager.CurrentDataRoot
        );
    }

    /// <summary>启动恢复入口：宿主在构造窗体后 fire-and-forget 调用一次。</summary>
    public Task RestoreMcpServersAsync(CancellationToken ct = default) =>
        McpManagerInternal.RestoreAsync(ct);

    /// <summary>退出时释放全部 MCP 连接（kill 子进程）。</summary>
    public Task DisposeMcpAsync() => McpManagerInternal.DisposeAsync().AsTask();

    /// <summary>列出 MCP server（状态与工具数来自内存运行态，凭据只见掩码）。</summary>
    public Task<BridgeResponse<List<Host.Desktop.Mcp.McpServerListItemDto>>> ListMcpServers()
    {
        try
        {
            var list = McpManagerInternal.ListServerDtos().ToList();
            return Task.FromResult(
                BridgeResponse<List<Host.Desktop.Mcp.McpServerListItemDto>>.Success(list)
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ListMcpServers failed", ex);
            return Task.FromResult(
                BridgeResponse<List<Host.Desktop.Mcp.McpServerListItemDto>>.Fail(
                    Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                    HaloLogger.MaskSensitiveText(ex.Message)
                )
            );
        }
    }

    /// <summary>MCP server 详情（无明文/密文，凭据只见掩码）。</summary>
    public Task<BridgeResponse<Host.Desktop.Mcp.McpServerDetailDto>> GetMcpServerDetail(string id)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return Task.FromResult(
                    BridgeResponse<Host.Desktop.Mcp.McpServerDetailDto>.Fail(
                        HaloErrorCodes.InvalidArgs,
                        "server id 不能为空。"
                    )
                );
            }

            var detail = McpManagerInternal.GetServerDetailDto(id);
            return detail == null
                ? Task.FromResult(
                    BridgeResponse<Host.Desktop.Mcp.McpServerDetailDto>.Fail(
                        Host.Desktop.Mcp.McpErrorCodes.ServerNotFound,
                        $"MCP server '{id}' 不存在。"
                    )
                )
                : Task.FromResult(
                    BridgeResponse<Host.Desktop.Mcp.McpServerDetailDto>.Success(detail)
                );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetMcpServerDetail failed", ex);
            return Task.FromResult(
                BridgeResponse<Host.Desktop.Mcp.McpServerDetailDto>.Fail(
                    Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                    HaloLogger.MaskSensitiveText(ex.Message)
                )
            );
        }
    }

    /// <summary>列出某个 server 已映射的工具（远端名 + 映射名 + 描述）。</summary>
    public Task<BridgeResponse<List<Host.Desktop.Mcp.McpToolViewDto>>> ListMcpTools(string id)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return Task.FromResult(
                    BridgeResponse<List<Host.Desktop.Mcp.McpToolViewDto>>.Fail(
                        HaloErrorCodes.InvalidArgs,
                        "server id 不能为空。"
                    )
                );
            }

            var tools = McpManagerInternal.ListToolDtos(id).ToList();
            return Task.FromResult(
                BridgeResponse<List<Host.Desktop.Mcp.McpToolViewDto>>.Success(tools)
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ListMcpTools failed", ex);
            return Task.FromResult(
                BridgeResponse<List<Host.Desktop.Mcp.McpToolViewDto>>.Fail(
                    Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                    HaloLogger.MaskSensitiveText(ex.Message)
                )
            );
        }
    }

    /// <summary>启用/停用并连接/断开某个 server。</summary>
    public async Task<BridgeResponse<Host.Desktop.Mcp.McpOpResult>> SetMcpServerEnabled(
        string id,
        bool enabled
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    HaloErrorCodes.InvalidArgs,
                    "server id 不能为空。"
                );
            }

            var manager = McpManagerInternal;
            var result = await manager.SetEnabledAsync(id, enabled).ConfigureAwait(false);
            return result.Ok
                ? BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Success(result)
                : BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    result.Code ?? Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                    result.Message ?? "MCP server 操作失败。"
                );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SetMcpServerEnabled failed", ex);
            return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }

    /// <summary>刷新某个 server 的工具列表（等价断开 + 重连）。</summary>
    public async Task<BridgeResponse<Host.Desktop.Mcp.McpOpResult>> RefreshMcpServer(string id)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    HaloErrorCodes.InvalidArgs,
                    "server id 不能为空。"
                );
            }

            var result = await McpManagerInternal.RefreshAsync(id).ConfigureAwait(false);
            return result.Ok
                ? BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Success(result)
                : BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    result.Code ?? Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                    result.Message ?? "MCP server 刷新失败。"
                );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("RefreshMcpServer failed", ex);
            return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }

    /// <summary>探测某个 server 的连通性（可测已禁用的服务，不改写启用状态）。</summary>
    public async Task<BridgeResponse<Host.Desktop.Mcp.McpOpResult>> TestMcpServerConnection(
        string id
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    HaloErrorCodes.InvalidArgs,
                    "server id 不能为空。"
                );
            }

            var result = await McpManagerInternal.TestConnectionAsync(id).ConfigureAwait(false);
            return result.Ok
                ? BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Success(result)
                : BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    result.Code ?? Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                    result.Message ?? "MCP server 连通性探测失败。"
                );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("TestMcpServerConnection failed", ex);
            return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }

    /// <summary>删除某个 server（先断开，再移除配置）。</summary>
    public async Task<BridgeResponse<Host.Desktop.Mcp.McpOpResult>> RemoveMcpServer(string id)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    HaloErrorCodes.InvalidArgs,
                    "server id 不能为空。"
                );
            }

            var result = await McpManagerInternal.RemoveServerAsync(id).ConfigureAwait(false);
            return result.Ok
                ? BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Success(result)
                : BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    result.Code ?? Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                    result.Message ?? "MCP server 删除失败。"
                );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("RemoveMcpServer failed", ex);
            return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }

    /// <summary>
    /// 新增或整体替换一个 server。入参 JSON 含配置字段与可选 secrets 字典
    /// （键为凭据 key，值为明文；空串表示清空）。凭据落盘前加密，明文不落日志。
    /// </summary>
    public async Task<BridgeResponse<Host.Desktop.Mcp.McpOpResult>> UpsertMcpServer(
        string configJson
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(configJson))
            {
                return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    HaloErrorCodes.InvalidArgs,
                    "配置 JSON 不能为空。"
                );
            }

            if (
                !Host.Desktop.Mcp.McpConfigJsonReader.TryRead(
                    configJson,
                    out var config,
                    out string? error
                )
            )
            {
                return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    Host.Desktop.Mcp.McpErrorCodes.ConfigError,
                    error ?? "配置 JSON 无效。"
                );
            }

            var secrets = Host.Desktop.Mcp.McpSecretPayloadReader.TryRead(configJson);
            var result = await McpManagerInternal
                .UpsertAsync(config!, secrets)
                .ConfigureAwait(false);
            return result.Ok
                ? BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Success(result)
                : BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                    result.Code ?? Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                    result.Message ?? "MCP server 保存失败。"
                );
        }
        catch (Host.Desktop.Mcp.McpConfigValidationException ex)
        {
            HaloLogger.App.Warn($"UpsertMcpServer 配置校验失败：{ex.Message}");
            return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                Host.Desktop.Mcp.McpErrorCodes.ConfigError,
                ex.Message
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("UpsertMcpServer failed", ex);
            return BridgeResponse<Host.Desktop.Mcp.McpOpResult>.Fail(
                Host.Desktop.Mcp.McpErrorCodes.InvokeError,
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }

    /// <summary>前端提交 MCP 调用确认结果（ticket 必须匹配，否则返回 false）。</summary>
    public Task<BridgeResponse<bool>> ResolveMcpConfirm(
        string sessionId,
        string ticketId,
        bool approved
    )
    {
        try
        {
            bool ok = Host.Desktop.Mcp.ConfirmGate.TryResolve(sessionId, ticketId, approved);
            return Task.FromResult(
                ok
                    ? BridgeResponse<bool>.Success(true, "已确认。")
                    : BridgeResponse<bool>.Fail(
                        "MCP_CONFIRM_TICKET_MISMATCH",
                        "当前会话没有待确认的 MCP 调用（可能已超时或取消）。"
                    )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ResolveMcpConfirm failed", ex);
            return Task.FromResult(BridgeResponse<bool>.Fail("MCP_CONFIRM_ERROR", ex.Message));
        }
    }
}
