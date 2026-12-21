namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 存储路径根消费端接口（D5：接口定义在消费方工程 HaloAgent.Infrastructure）。
/// 便携数据根（portable.data.json / bootstrap.json）由宿主启动决定，路径计算留守宿主
/// Host.Desktop.Infrastructure.Storage.StoragePathManager；数据面与 Services 族只依赖本接口读取路径。
/// 宿主 StoragePathManager 声明实现本接口，public 属性已逐项对齐，无需改路径计算逻辑。
/// </summary>
public interface IStoragePathProvider
{
    // ---- 引导/根路径（构造期确定） ----
    string BootstrapFilePath { get; }
    string DefaultDataRootPath { get; }
    string FallbackDataRootPath { get; }

    // ---- 运行态根与迁移状态 ----
    string CurrentDataRoot { get; }
    string? PreviousDataRoot { get; }
    string LastModifiedUtc { get; }
    bool IsUsingFallback { get; }

    // ---- 受管子目录（随数据根迁移） ----
    string ConfigDirectory { get; }
    string WorkspacesDirectory { get; }
    string SessionsDirectory { get; }
    string RoleplayDirectory { get; }
    string LogsDirectory { get; }
    string CefCacheDirectory { get; }
    string GlobalSkillsDirectory { get; }
    string GlobalMemoryDirectory { get; }
    string MetricsDirectory { get; }
    string PluginsDirectory { get; }
    string PluginRegistryFilePath { get; }
    string ExportsDirectory { get; }

    // ---- 配置文件路径 ----
    string AppSettingsFilePath { get; }
    string UiStateFilePath { get; }
    string AppearanceFilePath { get; }
    string McpConfigDirectory { get; }
    string McpServersFilePath { get; }

    // ---- 会话/工作区路径计算（纯函数） ----
    string GetSessionDirectory(string workspaceId, string sessionId);

    /// <summary>
    /// turn 链 DB 路径的唯一分流点：rp: scope 落角色扮演独立库，其余落工作区库。
    /// 所有追加消息 / 历史读 / 时间线 / 分支 / 删除 / 压缩路径一律经此，调用方不得自行判前缀。
    /// </summary>
    string GetTurnDbPath(string workspaceId);

    /// <summary>
    /// turn 链会话目录的唯一分流点：rp: scope 落角色扮演空间目录（空间与会话一对一，
    /// 目录已是 roleplay/&lt;rpWs&gt;，不再拼一层 sessionId），其余落工作区会话目录。
    /// </summary>
    string GetTurnSessionDirectory(string workspaceId, string sessionId);

    /// <summary>
    /// turn 链工作区目录的唯一分流点：rp: scope 落角色扮演空间目录，其余落工作区目录。
    /// 会话索引等工作区级文件基于此路径拼接。
    /// </summary>
    string GetTurnWorkspaceDirectory(string workspaceId);

    /// <summary>会话索引文件路径：基于工作区分流目录拼接，coding 路径逐字节不变。</summary>
    string GetTurnSessionsIndexPath(string workspaceId);

    string GetWorkspaceDbPath(string workspaceId);
    string GetRoleplayDbPath(string rpWs);
    string GetWorkspaceBackupPath(string workspaceId);
    string GetSessionToolOutputsDir(string workspaceId, string sessionId);

    /// <summary>加载应用设置（返回 Core 的 AppSettingsConfig，Infrastructure 已引用 Core，合法）。</summary>
    HaloAgent.Core.Models.AppSettingsConfig LoadAppSettings();
}
