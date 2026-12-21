namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 角色扮演空间的身份命名空间：scope 寄生在 workspaceId 字符串上，整条调用链无需改签名。
/// 前缀判断与编解码只在此处定义，调用方一律走本类的纯函数，不散落条件分支。
/// </summary>
public static class RoleplayWorkspaceScope
{
    /// <summary>scope 前缀：workspaceId = "rp:" + rpWsId。</summary>
    public const string ScopePrefix = "rp:";

    /// <summary>空间实例 id 前缀：rpWsId 形如 rp_20261216_&lt;12hex&gt;。</summary>
    public const string WorkspaceIdPrefix = "rp_";

    /// <summary>
    /// 角色扮演数据在数据根下的目录名；宿主路径中枢与附件存储共用，避免两处字面量漂移。
    /// </summary>
    public const string DataDirectoryName = "roleplay";

    /// <summary>把空间实例 id 编码为 scope 形态的 workspaceId。</summary>
    public static string EncodeWorkspaceId(string rpWs)
    {
        if (rpWs == null)
        {
            throw new ArgumentNullException(nameof(rpWs));
        }

        return ScopePrefix + rpWs;
    }

    /// <summary>尝试把 scope 形态的 workspaceId 解回空间实例 id；非本命名空间一律返回 false。</summary>
    public static bool TryDecodeWorkspaceId(string workspaceId, out string rpWs)
    {
        rpWs = string.Empty;
        if (workspaceId == null || !workspaceId.StartsWith(ScopePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string candidate = workspaceId.Substring(ScopePrefix.Length);
        if (!IsWorkspaceId(candidate))
        {
            return false;
        }

        rpWs = candidate;
        return true;
    }

    /// <summary>解码 scope；非本命名空间抛参数错误，不做静默回退。</summary>
    public static string DecodeWorkspaceId(string workspaceId) =>
        TryDecodeWorkspaceId(workspaceId, out string rpWs)
            ? rpWs
            : throw new ArgumentException(
                "Workspace id is not a roleplay scope: " + (workspaceId ?? string.Empty),
                nameof(workspaceId)
            );

    /// <summary>判断空间实例 id 是否带 roleplay 前缀。</summary>
    public static bool IsWorkspaceId(string? rpWs) =>
        rpWs != null && rpWs.StartsWith(WorkspaceIdPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>门面入口断言：非 roleplay 空间实例 id 一律拒绝，避免写错库。</summary>
    public static string EnsureWorkspaceId(string? rpWs) =>
        IsWorkspaceId(rpWs)
            ? rpWs!
            : throw new ArgumentException(
                "Roleplay space instance id must start with '" + WorkspaceIdPrefix + "'.",
                nameof(rpWs)
            );
}
