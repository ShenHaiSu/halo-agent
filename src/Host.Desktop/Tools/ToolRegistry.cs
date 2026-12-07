using System.Text;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Tools.BuiltIn;
using Host.Desktop.Tools.Hooks;
using Host.Desktop.Tools.Safety;
using Host.Desktop.Tools.Validation;

namespace Host.Desktop.Tools;

/// <summary>
/// 统一工具注册调度中心：注册 15 个标准基础工具（6 存量 + view_image/ask_user/skill_tool/memory_tool + need13 spawn_subagent + need14 edit_lines + need15 undo_edit/edit + need16 goal_tool），
/// DispatchAsync 捕获异常转自愈提示，输出统一过 ToolOutputGuard，
/// 支持 GetDefinitions() 导出 chat/resp 双协议 Schema。
/// 并发安全（无共享可变状态，处理器均为无状态）。
/// </summary>
public sealed partial class ToolRegistry
{
    private readonly Dictionary<string, IToolHandler> _handlers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _discoverActivated = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _registerLock = new();
    private readonly ToolPipeline _pipeline;

    /// <summary>
    /// MCP 工具名只读建议委托（由 McpClientManager 注入）：UNKNOWN_TOOL 时用于拼「可能想调用的是 mcp_*」文本。
    /// 只读、不改名、不代调；为 null 时退回纯精确匹配无建议（历史行为）。
    /// </summary>
    public Func<string, McpNameSuggestion?>? McpNameSuggester { get; set; }

    /// <summary>默认注册内置工具并使用透传钩子；可注入自定义钩子（插件拦截插槽）与关闭内置注册。</summary>
    public ToolRegistry(bool registerBuiltIns = true, IToolHook? toolHook = null)
    {
        _pipeline = new ToolPipeline(toolHook);
        if (registerBuiltIns)
        {
            RegisterAttributedTools();
        }
    }

    /// <summary>
    /// 注册工具处理器（同名覆盖）。
    /// </summary>
    public void Register(IToolHandler handler)
    {
        if (handler == null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        lock (_registerLock)
        {
            _handlers[handler.Name] = handler;
        }
    }

    /// <summary>
    /// 反注册工具处理器（供插件停用/卸载时撤销运行时工具）。不存在时静默，与 Register 共用锁。
    /// 只移除显式注册的能力；内置工具名无 plugin_ 前缀，不受影响。
    /// </summary>
    public bool Unregister(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        lock (_registerLock)
        {
            _discoverActivated.Remove(name.Trim());
            return _handlers.Remove(name);
        }
    }

    /// <summary>发现列出后激活：次轮声明放行完整参数（幂等，空名忽略）。</summary>
    public void ActivateDiscovered(IEnumerable<string> externalNames)
    {
        if (externalNames == null)
        {
            return;
        }

        lock (_registerLock)
        {
            foreach (string name in externalNames)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                _discoverActivated.Add(name.Trim());
            }
        }
    }

    /// <summary>断开或反注册时同步失活：恢复隐藏不可见。</summary>
    public void DeactivateDiscovered(string? externalName)
    {
        if (string.IsNullOrWhiteSpace(externalName))
        {
            return;
        }

        lock (_registerLock)
        {
            _discoverActivated.Remove(externalName.Trim());
        }
    }

    /// <summary>已发现名单快照（供轮首激活集对账）。</summary>
    public IReadOnlyCollection<string> DiscoverActivatedNames
    {
        get
        {
            lock (_registerLock)
            {
                return _discoverActivated.ToList();
            }
        }
    }

    /// <summary>清空已发现名单（退出释放时调用）。</summary>
    public void ClearDiscoverActivated()
    {
        lock (_registerLock)
        {
            _discoverActivated.Clear();
        }
    }

    private bool IsDiscoverActivated(string name)
    {
        lock (_registerLock)
        {
            return _discoverActivated.Contains(name);
        }
    }

    /// <summary>need21-B04: [Tool] 扫描注册（新增工具只加 1 文件）。同名覆盖；无参构造失败则跳过。</summary>
    public void RegisterAttributedTools()
    {
        var asm = typeof(ToolRegistry).Assembly;
        foreach (var type in asm.GetTypes())
        {
            if (type.IsAbstract || type.IsInterface)
                continue;
            var attr = type.GetCustomAttributes(
                typeof(HaloAgent.Tools.ToolAttribute),
                inherit: false
            );
            if (attr.Length == 0)
                continue;
            if (!typeof(IToolHandler).IsAssignableFrom(type))
                continue;
            try
            {
                var inst = System.Activator.CreateInstance(type) as IToolHandler;
                if (inst != null)
                    Register(inst);
            }
            catch { }
        }
    }

    /// <summary>
    /// 已注册的工具名列表。
    /// </summary>
    public IReadOnlyList<string> ToolNames
    {
        get
        {
            lock (_registerLock)
            {
                return _handlers.Keys.ToList();
            }
        }
    }

    /// <summary>
    /// 导出全部工具定义（按 name 升序稳定排序，need09-07 新工具自动归位）。
    /// </summary>
    public IReadOnlyList<ToolDefinition> GetDefinitions()
    {
        lock (_registerLock)
        {
            return _handlers
                .Values.Select(h =>
                {
                    try
                    {
                        return h.GetDefinition();
                    }
                    catch (Exception)
                    {
                        return new ToolDefinition(
                            h.Name,
                            h.Description,
                            "{\"type\":\"object\",\"properties\":{}}"
                        );
                    }
                })
                .OrderBy(d => d.Name, StringComparer.Ordinal)
                .ToList();
        }
    }

    /// 导出激活工具定义：Direct 按激活集声明；Hidden 须经发现激活才放行（次轮起可见完整声明）；
    /// Disabled 永不声明。active==null 视为无名单过滤。Orchestrator 在轮首计算 activeSet、本轮冻结后传入。
    /// </summary>
    public IReadOnlyList<ToolDefinition> GetActiveDefinitions(ISet<string>? active)
    {
        var all = GetDefinitions();
        HashSet<string>? activeSet =
            active != null
                ? new HashSet<string>(
                    active.Where(n => !string.IsNullOrWhiteSpace(n)),
                    StringComparer.OrdinalIgnoreCase
                )
                : null;
        return all.Where(d =>
            {
                if (d == null)
                {
                    return false;
                }
                if (d.Exposure == ToolExposure.Direct)
                {
                    return activeSet == null || activeSet.Contains(d.Name);
                }
                if (d.Exposure == ToolExposure.Hidden && IsDiscoverActivated(d.Name))
                {
                    return true;
                }
                return false;
            })
            .OrderBy(d => d.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 调度执行：未知工具与异常统一转为自然语言自愈提示，成功输出统一过 ToolOutputGuard。
    /// need17-02：老签名保留（activeTools=null=不做激活过滤，仅中央校验；老调用零改动）。
    /// </summary>
    public Task<ToolResult> DispatchAsync(
        ToolCallDto call,
        ToolContext context,
        CancellationToken ct = default
    ) => DispatchAsync(call, context, null, ct);

    public Task<ToolResult> DispatchAsync(
        ToolCallDto call,
        ToolContext context,
        ISet<string>? activeTools,
        CancellationToken ct = default,
        bool closedWorld = true,
        bool enableRepair = true
    ) =>
        _pipeline.ExecuteAsync(
            call,
            context,
            activeTools,
            ct,
            closedWorld,
            ResolveHandler,
            () => string.Join("、", ToolNames),
            enableRepair,
            McpNameSuggester
        );

    private IToolHandler? ResolveHandler(string name)
    {
        lock (_registerLock)
        {
            _handlers.TryGetValue(name, out var h);
            return h;
        }
    }
}
