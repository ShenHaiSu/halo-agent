using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;

namespace HaloAgent.Services;

/// <summary>
/// TokenBudgetService 的会话数据消费端窄接口（D5：接口定义在消费方工程 HaloAgent.Services）。
/// 宿主 IWorkspaceSessionService 声明继承本接口，其 3 个只读方法签名逐项对齐，无需改宿主实现。
/// 返回类型均为已迁 Core DTO（UnifiedChatMessage / CompactStubInfo / SessionMetadata）。
/// </summary>
public interface ITokenBudgetSessionSource
{
    /// <summary>P007：活跃切片（真正进模型上下文的那段）。无桩会话等价于全量。</summary>
    Task<List<UnifiedChatMessage>> GetActiveContextMessagesAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );

    /// <summary>P007：最后一个压缩桩（无桩返回 null）。预算暂存态/诊断用。</summary>
    Task<CompactStubInfo?> GetLastCompactStubAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );

    Task<List<SessionMetadata>> GetSessionsByWorkspaceAsync(
        string workspaceId,
        CancellationToken ct = default
    );
}
