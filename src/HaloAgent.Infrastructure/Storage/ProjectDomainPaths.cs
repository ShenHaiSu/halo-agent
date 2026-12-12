using System;
using System.IO;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>Project 域路径纯函数。</summary>
public static class ProjectDomainPaths
{
    /// <summary>Project 域根（&lt;WorkspaceRoot&gt;/.haloagent），含工作区根前缀校验。</summary>
    public static string ResolveProjectRoot(string workspaceRoot)
    {
        string wsFull = Path.GetFullPath(workspaceRoot.Trim());
        string halo = Path.GetFullPath(Path.Combine(wsFull, ".haloagent"));
        string prefix =
            wsFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!halo.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"工作区根非法：{workspaceRoot}");
        return halo;
    }
}
