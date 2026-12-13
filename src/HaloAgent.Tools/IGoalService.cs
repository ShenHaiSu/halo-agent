using System.Text.Json;
using HaloAgent.Core.Models;

namespace HaloAgent.Tools;

/// <summary>
/// GoalTool 消费端接口（D5：接口定义在消费方工程 HaloAgent.Tools）。
/// 宿主 GoalService 通过 HostGoalServiceAdapter 实现本接口；Tools 侧不引用宿主 Services。
/// 签名逐字段对齐宿主 GoalService（TryLoadGoal / ApplyAction / SaveGoal）。
/// </summary>
public interface IGoalService
{
    (SessionGoal goal, bool corrupted) TryLoadGoal(string workspaceId, string sessionId);

    SessionGoal ApplyAction(SessionGoal cur, string action, JsonElement args);

    /// <summary>参数名 updatedBy 与宿主 SaveGoal 一致（GoalTool 传 "main"）。</summary>
    SessionGoal SaveGoal(string workspaceId, string sessionId, SessionGoal goal, string updatedBy);
}

/// <summary>
/// GoalTool 消费端校验异常（宿主 Host.Desktop.Services.GoalValidationException 的镜像）。
/// 宿主适配器捕获宿主异常后按 Code/Message 映射为本类型，GoalTool 只 catch 本类型。
/// </summary>
public sealed class GoalValidationException : Exception
{
    public string Code { get; }

    public GoalValidationException(string code, string message)
        : base(message)
    {
        Code = code ?? "GOAL_VALIDATION";
    }
}
