using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Plugins;

/// <summary>
/// 插件生命周期状态机：Discover → Validate → Disable ⇄ Enable，异常落 Error；卸载移除目录+注册表项。
/// 默认不生效（Discover 后一律 Disabled，仅显式 SetPluginEnabled 进 Enabled）。
/// 并发串行（SemaphoreSlim）、操作幂等、失败补偿回滚、事件经网关发布不回抛。
/// </summary>
public sealed class PluginLoader : IPluginLoader, IDisposable
{
    private readonly IPluginStore _store;
    private readonly IFileSystem _fs;
    private readonly IPluginCapabilityRegistrar _registrar;
    private readonly PluginMethodRegistry _methods;
    private readonly PluginUiRegistry _ui;
    private readonly IPluginExecutorFactory _executorFactory;
    private readonly IBridgeEventSink _events;
    private readonly string _pluginsDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, PluginDescriptor> _descriptors =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public PluginLoader(
        IPluginStore store,
        IFileSystem fs,
        IPluginCapabilityRegistrar registrar,
        PluginMethodRegistry methods,
        PluginUiRegistry ui,
        IPluginExecutorFactory executorFactory,
        IBridgeEventSink events,
        string pluginsDirectory
    )
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        _registrar = registrar ?? throw new ArgumentNullException(nameof(registrar));
        _methods = methods ?? throw new ArgumentNullException(nameof(methods));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _executorFactory =
            executorFactory ?? throw new ArgumentNullException(nameof(executorFactory));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _pluginsDirectory = pluginsDirectory ?? string.Empty;
    }

    public PluginDescriptor? Get(string id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : _descriptors.TryGetValue(id, out var d)
                ? d
                : null;

    public IReadOnlyList<PluginDescriptor> List() =>
        _descriptors.Values.OrderBy(d => d.Id, StringComparer.Ordinal).ToList();

    public IReadOnlyList<PluginListItemDto> ListDtos() => List().Select(ToListItemDto).ToList();

    /// <summary>暴露只读方法目录，供桥分派器复用同一实例（避免两套状态）。</summary>
    public PluginMethodRegistry MethodRegistry => _methods;

    public PluginDetailDto? GetDetail(string id)
    {
        var d = Get(id);
        if (d == null)
        {
            return null;
        }
        var manifest = d.Manifest;
        var toolViews = manifest
            .Capabilities.Tools.Select(t => new PluginToolViewDto(
                t.Name,
                PluginNaming.ToolName(d.Id, t.Name),
                t.Description,
                t.Exposure,
                t.Command
            ))
            .ToList();
        var methodViews = manifest
            .Capabilities.BridgeMethods.Select(m => new PluginMethodViewDto(
                m.Method,
                PluginNaming.MethodName(d.Id, m.Method),
                m.Command
            ))
            .ToList();
        var uiViews = manifest
            .Capabilities.Ui.Select(u => new PluginUiViewDto(u.Slot, u.Entry))
            .ToList();
        return new PluginDetailDto(
            ToListItemDto(d),
            toolViews,
            methodViews,
            uiViews,
            _store.GetSecretViews(d.Id)
        );
    }

    /// <summary>
    /// 重新发现（安装/外部改动后调用）：复用发现流程重建内存态。
    /// 同步等待内部异步，不持锁阻塞调用线程以外的资源；失败不抛，返回空表。
    /// </summary>
    public void Reload()
    {
        try
        {
            DiscoverAndRestoreAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"插件重新发现失败：{HaloLogger.MaskSensitiveText(ex.Message)}");
        }
    }

    /// <summary>启动恢复：枚举插件目录，逐插件解析（坏插件降级 Error 不阻断），按磁盘意图恢复启用态。</summary>
    public async Task<IReadOnlyList<PluginDescriptor>> DiscoverAndRestoreAsync(
        CancellationToken ct = default
    )
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _fs.EnsureDirectory(_pluginsDirectory);
            _descriptors.Clear();

            foreach (var dir in _fs.EnumerateDirectories(_pluginsDirectory))
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(
                    dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                );
                if (IsBackupOrHidden(name))
                {
                    continue;
                }

                string manifestPath = Path.Combine(dir, "plugin.json");
                if (!_fs.FileExists(manifestPath))
                {
                    continue;
                }

                try
                {
                    string? json = _fs.ReadAllText(manifestPath);
                    if (
                        !PluginManifestParser.TryParse(json, out var manifest, out string? error)
                        || manifest == null
                    )
                    {
                        RegisterError(name, dir, error ?? "清单解析失败");
                        continue;
                    }
                    if (!string.Equals(manifest.Id, name, StringComparison.OrdinalIgnoreCase))
                    {
                        RegisterError(name, dir, $"清单 id '{manifest.Id}' 与目录名 '{name}' 不一致。");
                        continue;
                    }

                    var descriptor = new PluginDescriptor
                    {
                        Id = manifest.Id,
                        DirectoryPath = dir,
                        Manifest = manifest,
                        Status = PluginStatus.Validated,
                    };
                    _descriptors[descriptor.Id] = descriptor;

                    var entry = _store.Get(descriptor.Id);
                    if (entry?.Enabled == true)
                    {
                        await EnableCoreAsync(descriptor, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        descriptor.Status = PluginStatus.Disabled;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    RegisterError(name, dir, HaloLogger.MaskSensitiveText(ex.Message));
                }
            }

            PublishChanged();
            return List();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>启用插件（幂等：已 Enabled 直接成功）。</summary>
    public async Task<PluginOpResult> EnableAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return PluginOpResult.Fail("INVALID_ARGS", "插件 id 不能为空。");
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var d = Get(id);
            if (d == null)
            {
                return PluginOpResult.Fail("PLUGIN_NOT_FOUND", $"插件 '{id}' 不存在。");
            }
            if (d.Status == PluginStatus.Enabled)
            {
                return PluginOpResult.Success();
            }
            var result = await EnableCoreAsync(d, ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PluginOpResult> EnableCoreAsync(PluginDescriptor d, CancellationToken ct)
    {
        // 注册均为同步内存操作；让出一次以贴合 async 契约，gate 调用方仍可 await。
        await Task.CompletedTask.ConfigureAwait(false);
        var pending = new List<RegisteredCapability>();
        try
        {
            ct.ThrowIfCancellationRequested();
            var executor = _executorFactory.CreateForKind(d.DirectoryPath, d.Manifest.Kind);
            var permissions = d.Manifest.Permissions;

            foreach (var tool in d.Manifest.Capabilities.Tools)
            {
                string externalName = _registrar.RegisterTool(
                    d.Id,
                    tool,
                    executor,
                    permissions,
                    enabled: true
                );
                pending.Add(new RegisteredCapability(CapabilityKind.Tool, externalName));
            }

            foreach (var method in d.Manifest.Capabilities.BridgeMethods)
            {
                string externalName = PluginNaming.EnsureUnique(
                    PluginNaming.MethodName(d.Id, method.Method),
                    new HashSet<string>(
                        _methods.ListEnabled().Select(m => m.ExternalName),
                        StringComparer.OrdinalIgnoreCase
                    ),
                    StringComparer.OrdinalIgnoreCase
                );
                _methods.Register(externalName, d.Id, method, executor, permissions);
                pending.Add(new RegisteredCapability(CapabilityKind.BridgeMethod, externalName));
            }

            if (d.Manifest.Capabilities.Ui.Count > 0)
            {
                _ui.Register(d.Id, d.Manifest.Capabilities.Ui);
                pending.Add(new RegisteredCapability(CapabilityKind.Ui, d.Id));
            }

            // 能力全部注册成功后提交状态与磁盘意图。
            d.Registered.Clear();
            d.Registered.AddRange(pending);
            d.RegisteredToolCount = pending.Count(c => c.Kind == CapabilityKind.Tool);
            d.Status = PluginStatus.Enabled;
            d.ErrorMessage = null;
            _store.SetEnabled(d.Id, true);
            PublishChanged();
            return PluginOpResult.Success();
        }
        catch (OperationCanceledException)
        {
            Rollback(pending);
            d.Status = PluginStatus.Error;
            d.ErrorMessage = "启用被取消。";
            return PluginOpResult.Fail(PluginErrorCodes.Cancelled, d.ErrorMessage);
        }
        catch (Exception ex)
        {
            Rollback(pending);
            d.Status = PluginStatus.Error;
            d.ErrorMessage = HaloLogger.MaskSensitiveText(ex.Message);
            HaloLogger.App.Error($"EnablePlugin failed for '{d.Id}'", ex);
            return PluginOpResult.Fail("PLUGIN_ENABLE_ERROR", d.ErrorMessage);
        }
    }

    /// <summary>停用插件（幂等：已 Disabled 直接成功）。反注册失败不阻断，最终置 Error 记录。</summary>
    public async Task<PluginOpResult> DisableAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return PluginOpResult.Fail("INVALID_ARGS", "插件 id 不能为空。");
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        PluginDescriptor? d = null;
        try
        {
            d = Get(id);
            if (d == null)
            {
                return PluginOpResult.Success();
            }
            if (d.Status == PluginStatus.Disabled)
            {
                return PluginOpResult.Success();
            }

            bool anyFail = false;
            foreach (var cap in d.Registered.AsEnumerable().Reverse())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    switch (cap.Kind)
                    {
                        case CapabilityKind.Tool:
                            _registrar.UnregisterTool(cap.ExternalName);
                            break;
                        case CapabilityKind.BridgeMethod:
                            _methods.Unregister(cap.ExternalName);
                            break;
                        case CapabilityKind.Ui:
                            _ui.Unregister(cap.ExternalName);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    anyFail = true;
                    HaloLogger.App.Warn(
                        $"停用插件 '{id}' 撤销能力失败：{HaloLogger.MaskSensitiveText(ex.Message)}"
                    );
                }
            }

            d.Registered.Clear();
            d.RegisteredToolCount = 0;
            _store.SetEnabled(d.Id, false);
            d.Status = anyFail ? PluginStatus.Error : PluginStatus.Disabled;
            if (anyFail)
            {
                d.ErrorMessage = "部分能力撤销失败，请重试停用。";
            }
            PublishChanged();
            return anyFail
                ? PluginOpResult.Fail("PLUGIN_DISABLE_ERROR", d.ErrorMessage!)
                : PluginOpResult.Success();
        }
        catch (OperationCanceledException)
        {
            return PluginOpResult.Fail(PluginErrorCodes.Cancelled, "停用被取消。");
        }
        catch (Exception ex)
        {
            if (d != null)
            {
                d.Status = PluginStatus.Error;
                d.ErrorMessage = HaloLogger.MaskSensitiveText(ex.Message);
            }
            HaloLogger.App.Error($"DisablePlugin failed for '{id}'", ex);
            return PluginOpResult.Fail(
                "PLUGIN_DISABLE_ERROR",
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>卸载插件：先撤销能力，再单份备份目录，最后清注册表项。</summary>
    public async Task<PluginOpResult> UninstallAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return PluginOpResult.Fail("INVALID_ARGS", "插件 id 不能为空。");
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var d = Get(id);
            if (d == null)
            {
                // 幂等：清残留注册表项。
                _store.Remove(id);
                return PluginOpResult.Success();
            }

            // 先撤销能力（即便此前是 Error/Disabled 也走一遍确保无残留）。
            foreach (var cap in d.Registered.AsEnumerable().Reverse())
            {
                try
                {
                    switch (cap.Kind)
                    {
                        case CapabilityKind.Tool:
                            _registrar.UnregisterTool(cap.ExternalName);
                            break;
                        case CapabilityKind.BridgeMethod:
                            _methods.Unregister(cap.ExternalName);
                            break;
                        case CapabilityKind.Ui:
                            _ui.Unregister(cap.ExternalName);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    HaloLogger.App.Warn(
                        $"卸载插件 '{id}' 撤销能力失败：{HaloLogger.MaskSensitiveText(ex.Message)}"
                    );
                }
            }
            d.Registered.Clear();
            d.RegisteredToolCount = 0;

            // 单份备份后删源目录；目录已被手动删除则跳过 Move，仅清注册表。
            try
            {
                if (_fs.DirectoryExists(d.DirectoryPath))
                {
                    string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                    string backup = d.DirectoryPath + $".deleted-{stamp}.bak";
                    _fs.MoveDirectory(d.DirectoryPath, backup);
                }
            }
            catch (Exception ex)
            {
                HaloLogger.App.Warn($"备份插件目录 '{id}' 失败：{HaloLogger.MaskSensitiveText(ex.Message)}");
            }

            _store.Remove(id);
            _descriptors.Remove(id);
            PublishChanged();
            return PluginOpResult.Success();
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"UninstallPlugin failed for '{id}'", ex);
            return PluginOpResult.Fail(
                "PLUGIN_UNINSTALL_ERROR",
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
        finally
        {
            // gate 必须无条件释放，否则后续操作（如幂等重复卸载）会在 WaitAsync 永久阻塞。
            _gate.Release();
        }
    }

    private void RegisterError(string id, string directory, string error)
    {
        PluginManifest? empty = null;
        try
        {
            // 坏清单无法构造 manifest，用一个最小占位（仅提供 id，供 DTO 展示）。
            empty = new PluginManifest(
                id,
                id,
                "0.0.0",
                null,
                "trusted",
                new PluginCapabilities(
                    Array.Empty<PluginToolDeclaration>(),
                    Array.Empty<PluginMethodDeclaration>(),
                    Array.Empty<PluginUiDeclaration>()
                ),
                Array.Empty<string>(),
                null
            );
        }
        catch
        {
            // 理论上不会失败，保留兜底避免加载链抛异常。
        }
        if (empty == null)
        {
            return;
        }
        _descriptors[id] = new PluginDescriptor
        {
            Id = id,
            DirectoryPath = directory,
            Manifest = empty,
            Status = PluginStatus.Error,
            ErrorMessage = error,
        };
        HaloLogger.App.Warn($"[Plugin] 跳过坏插件 '{id}'：{error}");
    }

    private void Rollback(List<RegisteredCapability> pending)
    {
        foreach (var cap in pending.AsEnumerable().Reverse())
        {
            try
            {
                switch (cap.Kind)
                {
                    case CapabilityKind.Tool:
                        _registrar.UnregisterTool(cap.ExternalName);
                        break;
                    case CapabilityKind.BridgeMethod:
                        _methods.Unregister(cap.ExternalName);
                        break;
                    case CapabilityKind.Ui:
                        _ui.Unregister(cap.ExternalName);
                        break;
                }
            }
            catch (Exception ex)
            {
                HaloLogger.App.Warn($"回滚插件能力失败：{HaloLogger.MaskSensitiveText(ex.Message)}");
            }
        }
    }

    private static bool IsBackupOrHidden(string name) =>
        name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith('.')
        || name.Contains(".deleted-", StringComparison.Ordinal);

    private PluginListItemDto ToListItemDto(PluginDescriptor d)
    {
        var m = d.Manifest;
        var capabilityKinds = new List<string>();
        if (m.Capabilities.Tools.Count > 0)
        {
            capabilityKinds.Add("tools");
        }
        if (m.Capabilities.BridgeMethods.Count > 0)
        {
            capabilityKinds.Add("bridgeMethods");
        }
        if (m.Capabilities.Ui.Count > 0)
        {
            capabilityKinds.Add("ui");
        }
        return new PluginListItemDto(
            d.Id,
            m.Name,
            m.Version,
            m.Description,
            d.Status.ToString().ToLowerInvariant(),
            d.Status == PluginStatus.Enabled,
            m.Kind,
            capabilityKinds,
            m.Permissions,
            d.RegisteredToolCount,
            d.ErrorMessage
        );
    }

    private void PublishChanged()
    {
        try
        {
            _events.Publish("config:plugins-changed", new { plugins = ListDtos() });
        }
        catch
        {
            // 事件发布失败不影响操作结果。
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _gate.Dispose();
    }
}
