namespace HaloAgent.Bridge.Contracts;

/// <summary>need21-B01: 桥错误码 canonical 版（与前端 shared/bridge/protocol 对齐）。</summary>
public static class HaloErrorCodes
{
    public const string Ok = "OK";
    public const string InvalidArgs = "INVALID_ARGS";
    public const string NotFound = "NOT_FOUND";
    public const string Conflict = "CONFLICT";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string Internal = "INTERNAL";
    public const string Cancelled = "CANCELLED";
    public const string Truncated = "TRUNCATED";
    public const string PathDenied = "PATH_DENIED";
    public const string ToolDenied = "TOOL_DENIED";
    public const string ValidationFailed = "VALIDATION_FAILED";

    // 空间会话（角色扮演）领域错误码：与前端 shared/bridge/protocol/errors.ts 的 ROLEPLAY_* 一一对应。
    public const string RoleplayConfigRequired = "ROLEPLAY_CONFIG_REQUIRED";
    public const string RoleplayCardLocked = "ROLEPLAY_CARD_LOCKED";
    public const string RoleplayToolNotAllowed = "ROLEPLAY_TOOL_NOT_ALLOWED";
    public const string RoleplayToolParamDenied = "ROLEPLAY_TOOL_PARAM_DENIED";
    public const string RoleplayFieldNotWritable = "ROLEPLAY_FIELD_NOT_WRITABLE";
    public const string RoleplayCrossSessionWrite = "ROLEPLAY_CROSS_SESSION_WRITE";
    public const string RoleplayWriteConflict = "ROLEPLAY_WRITE_CONFLICT";
    public const string RoleplayStagingUnavailable = "ROLEPLAY_STAGING_UNAVAILABLE";
    public const string RoleplayBranchUnconfigured = "ROLEPLAY_BRANCH_UNCONFIGURED";
    public const string RoleplayBranchNoSnapshot = "ROLEPLAY_BRANCH_NO_SNAPSHOT";

    // 仅登记、首版不触发：每回合工具配额不限制，但字段白名单 / session_id 服务端绑定 / 注入扫描 / checksum 仍强制。
    public const string RoleplayQuotaExceeded = "ROLEPLAY_QUOTA_EXCEEDED";
}
