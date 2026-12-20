using System;
using HaloAgent.Core.Models;
using Host.Desktop.Core.Models;

namespace Host.Desktop.Bridge;

/// <summary>
/// need21-B02 Step1: 桥门面接口（只抽签名，不动实现）。
/// 首批收录无参/单参代表方法；多参方法签名在 B03~B05 补全前仍由具体类直接承载。
/// MainForm 与新测试依赖此接口。
/// </summary>
public interface IHostBridgeFacade
{
    void AttachForm(Form form);
    Task<T> InvokeOnUiThreadAsync<T>(Func<T> action);
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<SystemRuntimeInfo>> GetSystemInfo();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<StorageConfigInfo>> GetStorageConfig();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>> GetProvidersConfig();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<string>> ExportProviders(string password);
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<ImportManifest>> DecodeExportFile(
        string filePath,
        string password
    );
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>> ApplyImport(
        string requestJson
    );
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<string?>> SelectExportFileDialog(
        string? initialPath = null
    );
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<string>> StartSessionRun(string requestJson);
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> CancelSessionRun(string sessionId);
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> CancelAgentTurn(string sessionId);
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> CancelAgentTree(string mainSessionId);
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> CancelCompaction(string sessionId);
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<List<WorkspaceInfo>>> GetWorkspaces();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<List<SessionMetadata>>> GetSessions(
        string workspaceId
    );
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<string>> GetToolDefinitions(
        string protocol = "chat"
    );
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<AgentConfigWithMeta>> GetAgentConfig();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<PromptConfigWithMeta>> GetPromptConfig();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<SessionGoal>> GetGoal(
        string workspaceId,
        string sessionId
    );
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<object>> GetUsageFilterOptions();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<UiActiveStateDto>> GetLastActive();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<AppearanceState>> GetAppearance();
    Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> SetAppearance(string settingsJson);
}
