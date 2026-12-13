using System.Collections.Concurrent;

namespace Host.Desktop.Plugins;

/// <summary>
/// 插件 UI 声明目录：只维护注册/反注册与 entry 路径校验；渲染交前端 plugin-panel 槽位。
/// 清单解析时已校验一次，这里做纵深防御，入口校验逻辑提取为纯函数便于测试。
/// </summary>
public sealed class PluginUiRegistry
{
    /// <summary>唯一受支持的声明式槽位。</summary>
    public const string SupportedSlot = "plugin-panel";

    private readonly ConcurrentDictionary<string, List<PluginUiDeclaration>> _uiByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// entry 安全校验：相对路径，拒绝 ../ 穿越、绝对路径起始与盘符。与清单解析同规则（纵深防御）。
    /// </summary>
    public static bool IsSafeEntry(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }
        if (entry.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }
        return !entry.StartsWith('/') && !entry.StartsWith('\\') && !entry.Contains(':');
    }

    /// <summary>槽位 + entry 双重校验，返回通过校验的声明。</summary>
    public static IReadOnlyList<PluginUiDeclaration> Sanitize(
        IReadOnlyList<PluginUiDeclaration> declarations
    ) =>
        declarations
            .Where(d =>
                string.Equals(d.Slot, SupportedSlot, StringComparison.OrdinalIgnoreCase)
                && IsSafeEntry(d.Entry)
            )
            .ToList();

    public void Register(string pluginId, IReadOnlyList<PluginUiDeclaration> declarations)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return;
        }
        _uiByPlugin[pluginId] = Sanitize(declarations).ToList();
    }

    public void Unregister(string pluginId)
    {
        if (!string.IsNullOrWhiteSpace(pluginId))
        {
            _uiByPlugin.TryRemove(pluginId, out _);
        }
    }

    /// <summary>按插件查询已登记的 UI 声明（供详情/渲染前置校验）。</summary>
    public IReadOnlyList<PluginUiDeclaration> Get(string pluginId) =>
        string.IsNullOrWhiteSpace(pluginId) || !_uiByPlugin.TryGetValue(pluginId, out var list)
            ? Array.Empty<PluginUiDeclaration>()
            : list.ToList();

    public IReadOnlyList<PluginUiViewDto> ListEnabled() =>
        _uiByPlugin
            .Values.SelectMany(v => v)
            .Select(d => new PluginUiViewDto(d.Slot, d.Entry))
            .ToList();
}
