namespace Host.Desktop.Plugins;

/// <summary>插件运行状态（真相源在磁盘意图，运行态在内存，重启重建）。</summary>
public enum PluginStatus
{
    Discovered,
    Validated,
    Disabled,
    Enabled,
    Error,
}

public enum CapabilityKind
{
    Tool,
    BridgeMethod,
    Ui,
}

/// <summary>运行时态 descriptor：状态/错误/已注册能力清单（不落盘）。</summary>
public sealed class PluginDescriptor
{
    public string Id { get; init; } = string.Empty;
    public string DirectoryPath { get; init; } = string.Empty;
    public PluginManifest Manifest { get; init; } = default!;
    public PluginStatus Status { get; set; } = PluginStatus.Discovered;
    public string? ErrorMessage { get; set; }
    public int RegisteredToolCount { get; set; }

    /// <summary>已注册能力清单（供反注册与回滚；不持有适配器实例，避免生命周期混乱）。</summary>
    public List<RegisteredCapability> Registered { get; } = new();
}

public sealed record RegisteredCapability(CapabilityKind Kind, string ExternalName);

/// <summary>生命周期操作结果（桥信封直接透传）。</summary>
public sealed record PluginOpResult(bool Ok, string? Code = null, string? Message = null)
{
    public static PluginOpResult Success(string? message = null) => new(true, null, message);

    public static PluginOpResult Fail(string code, string message) => new(false, code, message);
}

/// <summary>前端列表项 DTO（状态与工具数来自内存，凭据只见掩码）。</summary>
public sealed record PluginListItemDto(
    string Id,
    string Name,
    string Version,
    string? Description,
    string Status,
    bool Enabled,
    string Kind,
    IReadOnlyList<string> CapabilityKinds,
    IReadOnlyList<string> Permissions,
    int ToolCount,
    string? ErrorMessage
);

public sealed record PluginToolViewDto(
    string Name,
    string ExternalName,
    string Description,
    string Exposure,
    string? Command
);

public sealed record PluginMethodViewDto(string Method, string ExternalName, string? Command);

public sealed record PluginUiViewDto(string Slot, string Entry);

/// <summary>详情 DTO：只发 DTO，绝不含明文/密文。</summary>
public sealed record PluginDetailDto(
    PluginListItemDto Summary,
    IReadOnlyList<PluginToolViewDto> Tools,
    IReadOnlyList<PluginMethodViewDto> BridgeMethods,
    IReadOnlyList<PluginUiViewDto> Ui,
    IReadOnlyList<PluginSecretViewDto> Secrets
);
