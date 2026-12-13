using System.Collections.Concurrent;

namespace Host.Desktop.Plugins;

/// <summary>
/// 已注册的桥方法：对外名 → 声明 + 所属插件 + 执行器 + 权限快照。
/// 执行器与权限随注册固化，分派器无需回查加载器，职责单一、便于测试。
/// </summary>
public sealed record RegisteredPluginMethod(
    string ExternalName,
    string PluginId,
    PluginMethodDeclaration Declaration,
    IPluginExecutor Executor,
    IReadOnlyList<string> Permissions
);

/// <summary>插件桥方法目录：启用时注册、停用时反注册；通用 invoke 分派见 PluginMethodDispatcher。</summary>
public sealed class PluginMethodRegistry
{
    private readonly ConcurrentDictionary<string, RegisteredPluginMethod> _methods =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>执行器/权限可选，保持构建期与测试的调用简洁；缺省执行器在分派时返回结构化失败。</summary>
    public void Register(
        string externalName,
        string pluginId,
        PluginMethodDeclaration declaration,
        IPluginExecutor? executor = null,
        IReadOnlyList<string>? permissions = null
    )
    {
        if (string.IsNullOrWhiteSpace(externalName))
        {
            return;
        }
        _methods[externalName] = new RegisteredPluginMethod(
            externalName,
            pluginId,
            declaration,
            executor ?? new UnavailablePluginExecutor(),
            permissions ?? Array.Empty<string>()
        );
    }

    public void Unregister(string externalName)
    {
        if (!string.IsNullOrWhiteSpace(externalName))
        {
            _methods.TryRemove(externalName, out _);
        }
    }

    /// <summary>按插件批量反注册（供停用/卸载）。</summary>
    public void UnregisterPlugin(string pluginId)
    {
        foreach (
            var kv in _methods
                .Where(kv =>
                    string.Equals(kv.Value.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)
                )
                .ToList()
        )
        {
            _methods.TryRemove(kv.Key, out _);
        }
    }

    public bool TryResolve(string method, out RegisteredPluginMethod registered)
    {
        if (!string.IsNullOrWhiteSpace(method))
        {
            return _methods.TryGetValue(method, out registered!);
        }
        registered = default!;
        return false;
    }

    public IReadOnlyList<PluginMethodViewDto> ListEnabled() =>
        _methods
            .Values.Select(m => new PluginMethodViewDto(
                m.Declaration.Method,
                m.ExternalName,
                m.Declaration.Command
            ))
            .OrderBy(m => m.ExternalName, StringComparer.Ordinal)
            .ToList();
}
