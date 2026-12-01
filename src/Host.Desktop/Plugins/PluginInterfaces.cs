using Host.Desktop.Tools;
using Host.Desktop.Tools.Validation;

namespace Host.Desktop.Plugins;

/// <summary>文件系统窄接口（仅插件加载所需，测试给内存替身）。</summary>
public interface IFileSystem
{
    bool DirectoryExists(string path);
    void EnsureDirectory(string path);
    IReadOnlyList<string> EnumerateDirectories(string path);
    bool FileExists(string path);
    string? ReadAllText(string path);
    void MoveDirectory(string source, string destination);
    void DeleteDirectory(string path, bool recursive);
}

/// <summary>生产文件系统实现。</summary>
public sealed class PluginFileSystem : IFileSystem
{
    public bool DirectoryExists(string path) => Directory.Exists(path);

    public void EnsureDirectory(string path) => Directory.CreateDirectory(path);

    public IReadOnlyList<string> EnumerateDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public bool FileExists(string path) => File.Exists(path);

    public string? ReadAllText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    public void MoveDirectory(string source, string destination)
    {
        if (Directory.Exists(destination))
        {
            Directory.Delete(destination, recursive: true);
        }
        Directory.Move(source, destination);
    }

    public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);
}

/// <summary>
/// 把「注册工具 + 动态 schema」封装成一个原子单元（与 ToolRegistry / ToolCallValidator 对接），
/// 供加载器成对注册/反注册，避免散落导致半成品状态。
/// </summary>
public interface IPluginCapabilityRegistrar
{
    string RegisterTool(
        string pluginId,
        PluginToolDeclaration declaration,
        IPluginExecutor executor,
        IReadOnlyList<string> permissions,
        bool enabled
    );

    void UnregisterTool(string externalName);
}

/// <summary>能力注册器生产实现（成对注册 + 失败回滚单个能力）。</summary>
public sealed class PluginCapabilityRegistrar : IPluginCapabilityRegistrar
{
    private readonly ToolRegistry _tools;

    public PluginCapabilityRegistrar(ToolRegistry tools)
    {
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
    }

    public string RegisterTool(
        string pluginId,
        PluginToolDeclaration declaration,
        IPluginExecutor executor,
        IReadOnlyList<string> permissions,
        bool enabled
    )
    {
        // 归一后同名追加后缀（与已注册工具防撞名）。
        string baseName = PluginNaming.ToolName(pluginId, declaration.Name);
        string externalName = PluginNaming.EnsureUnique(
            baseName,
            new HashSet<string>(_tools.ToolNames, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase
        );

        var adapter = new PluginToolAdapter(
            externalName,
            pluginId,
            declaration,
            permissions,
            executor,
            enabled
        );

        // 先注册 schema（坏 schema 抛异常则不入库），再注册 handler；handler 注册失败则回滚 schema。
        ToolCallValidator.RegisterDynamicSchema(externalName, declaration.ParametersJson);
        try
        {
            _tools.Register(adapter);
        }
        catch
        {
            ToolCallValidator.UnregisterDynamicSchema(externalName);
            throw;
        }
        return externalName;
    }

    public void UnregisterTool(string externalName)
    {
        // 反注册顺序：handler 与 schema 都尝试，失败不掩盖其它步骤（幂等）。
        try
        {
            _tools.Unregister(externalName);
        }
        catch
        {
            // 忽略单个反注册失败，继续清 schema。
        }
        ToolCallValidator.UnregisterDynamicSchema(externalName);
    }
}

/// <summary>桥事件网关窄接口（宿主实现转 BridgeEvents.Publish，避免插件直引 CEF）。</summary>
public interface IBridgeEventSink
{
    void Publish(string eventType, object? payload);
}

/// <summary>插件加载器接口（依赖倒置，便于测试）。</summary>
public interface IPluginLoader
{
    Task<IReadOnlyList<PluginDescriptor>> DiscoverAndRestoreAsync(CancellationToken ct = default);
    Task<PluginOpResult> EnableAsync(string id, CancellationToken ct = default);
    Task<PluginOpResult> DisableAsync(string id, CancellationToken ct = default);
    Task<PluginOpResult> UninstallAsync(string id, CancellationToken ct = default);
    PluginDescriptor? Get(string id);
    IReadOnlyList<PluginDescriptor> List();
    IReadOnlyList<PluginListItemDto> ListDtos();
    PluginDetailDto? GetDetail(string id);
}

/// <summary>执行器工厂：按插件目录创建 IPluginExecutor（受信任 / 沙箱）。</summary>
public interface IPluginExecutorFactory
{
    IPluginExecutor Create(string pluginDirectory);

    /// <summary>
    /// 按清单 kind 选择执行器；默认回退到 Create，保持既有工厂（含测试替身）零改动。
    /// </summary>
    IPluginExecutor CreateForKind(string pluginDirectory, string kind) => Create(pluginDirectory);
}

/// <summary>受信任执行器工厂。</summary>
public sealed class TrustedPluginExecutorFactory : IPluginExecutorFactory
{
    public IPluginExecutor Create(string pluginDirectory) =>
        new TrustedPluginExecutor(pluginDirectory);
}

/// <summary>
/// 按清单 kind 分派：trusted 直接执行，sandboxed 经进程沙箱。
/// 沙箱实例由宿主注入并统一释放。
/// </summary>
public sealed class KindAwarePluginExecutorFactory : IPluginExecutorFactory
{
    private readonly PluginSandbox _sandbox;

    public KindAwarePluginExecutorFactory(PluginSandbox sandbox)
    {
        _sandbox = sandbox ?? throw new ArgumentNullException(nameof(sandbox));
    }

    public IPluginExecutor Create(string pluginDirectory) =>
        new TrustedPluginExecutor(pluginDirectory);

    public IPluginExecutor CreateForKind(string pluginDirectory, string kind)
    {
        if (string.Equals(kind, "sandboxed", StringComparison.OrdinalIgnoreCase))
        {
            return new SandboxExecutor(_sandbox, pluginDirectory);
        }
        return Create(pluginDirectory);
    }
}
