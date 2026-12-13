using System.Text.Json;
using HaloAgent.Core.Models;
using HaloAgent.Services;
using HaloAgent.Tools;
using Host.Desktop.Services;

namespace Host.Desktop.Tools.Adapters;

/// <summary>
/// IGoalService 宿主适配器：转发到未迁的 Host.Desktop.Services.GoalService，
/// 并把宿主 GoalValidationException 映射为 Tools 侧消费端异常（GoalTool 只 catch 后者）。
/// D5：方向为 宿主 → HaloAgent.Tools（消费端接口），外部工程不反向引用宿主。
/// </summary>
public sealed class HostGoalServiceAdapter : IGoalService
{
    private readonly GoalService _inner;

    public HostGoalServiceAdapter(GoalService inner) => _inner = inner;

    public (SessionGoal goal, bool corrupted) TryLoadGoal(string workspaceId, string sessionId) =>
        _inner.TryLoadGoal(workspaceId, sessionId);

    public SessionGoal ApplyAction(SessionGoal cur, string action, JsonElement args)
    {
        try
        {
            return _inner.ApplyAction(cur, action, args);
        }
        catch (Host.Desktop.Services.GoalValidationException ex)
        {
            throw new HaloAgent.Tools.GoalValidationException(ex.Code, ex.Message);
        }
    }

    public SessionGoal SaveGoal(
        string workspaceId,
        string sessionId,
        SessionGoal goal,
        string updatedBy
    ) => _inner.SaveGoal(workspaceId, sessionId, goal, updatedBy);
}
