using HaloAgent.Services;
using HaloAgent.Services.Agent;
using Host.Desktop.Services;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// Stage 1.3：BudgetGuard 接线的集成断言。
/// 附录 T4：纯函数绿不算接线证据，须经 TurnContext / TokenBudgetService 真实调用链验证。
/// </summary>
public sealed class BudgetGuardIntegrationTests
{
    [Fact]
    public void NoteToolError_ThreeConsecutiveSameError_StopsViaBudgetGuard()
    {
        var ctx = new TurnContext();
        Assert.False(ctx.NoteToolError("E"));
        Assert.False(ctx.NoteToolError("E"));
        Assert.True(ctx.NoteToolError("E")); // 第 3 次：经 BudgetGuard.ShouldStopOnRepeatedError(3) 返回 true
        ctx.NoteToolSuccess();
        Assert.False(ctx.NoteToolError("E")); // 重置后重新计数
    }

    [Fact]
    public void NoteToolError_DifferentErrorCodes_ResetCountViaBudgetGuard()
    {
        var ctx = new TurnContext();
        Assert.False(ctx.NoteToolError("E1"));
        Assert.False(ctx.NoteToolError("E2")); // 代码不同，计数重置为 1
        Assert.False(ctx.NoteToolError("E2")); // 第 2 次
        Assert.True(ctx.NoteToolError("E2")); // 第 3 次：经 BudgetGuard.ShouldStopOnRepeatedError(3) 返回 true
    }
}
