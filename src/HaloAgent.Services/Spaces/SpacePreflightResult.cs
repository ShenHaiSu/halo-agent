using System;

namespace HaloAgent.Services.Spaces;

/// <summary>
/// 前置门禁结果：Ok 为真且 Missing 为空时放行；缺失项按配置段逐项列出。
/// </summary>
public sealed record SpacePreflightResult(bool Ok, IReadOnlyCollection<ConfigSectionKey> Missing)
{
    /// <summary>配置齐备，放行。</summary>
    public static SpacePreflightResult Succeeded() => new(true, Array.Empty<ConfigSectionKey>());

    /// <summary>配置缺失，拒绝进入编排。</summary>
    public static SpacePreflightResult Fail(params ConfigSectionKey[] missing) =>
        new(false, missing);
}
