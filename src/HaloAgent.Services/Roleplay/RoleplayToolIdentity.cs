namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 领域工具调用的服务端身份：空间实例、会话、回合与单次调用标识全部由编排层从
/// TurnContext 注入，模型不可传、不可覆盖。所有 SQL 的会话归属都绑定到此处的 SessionId。
/// </summary>
public sealed record RoleplayToolIdentity(
    string SpaceInstanceId,
    string SessionId,
    string TurnId,
    string CallId
);
