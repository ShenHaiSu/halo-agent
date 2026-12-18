using HaloAgent.Bridge.Contracts;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 领域层内部失败信号：携带已冻结的错误码，供 staging / 提交器抛出、由工具处理器转换成
/// ToolResult.FailCode。绝不携带可回退的默认值，避免 fail-open。
/// </summary>
public sealed class RoleplayDomainException : Exception
{
    public RoleplayDomainException(string code, string message)
        : base(message)
    {
        Code = string.IsNullOrWhiteSpace(code) ? HaloErrorCodes.Internal : code;
    }

    public RoleplayDomainException(string code, string message, Exception inner)
        : base(message, inner)
    {
        Code = string.IsNullOrWhiteSpace(code) ? HaloErrorCodes.Internal : code;
    }

    /// <summary>与 HaloErrorCodes 对齐的结构化错误码。</summary>
    public string Code { get; }

    /// <summary>可选的附加诊断 JSON。</summary>
    public string? PayloadJson { get; init; }
}
