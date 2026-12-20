using HaloAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Services.Roleplay;

/// <summary>仅通过只读角色扮演库定位会话，请求没有空间参数时也不信任路径输入。</summary>
public sealed record RoleplayStorageResolution
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public RoleplayStorage? Storage { get; init; }

    public static RoleplayStorageResolution Ok(RoleplayStorage storage) =>
        new() { Success = true, Storage = storage };

    public static RoleplayStorageResolution Fail(string code, string message) =>
        new() { ErrorCode = code, ErrorMessage = message };
}

public sealed class RoleplayStorageLocator
{
    private readonly RoleplayStorageRoot _root;

    public RoleplayStorageLocator(RoleplayStorageRoot root) =>
        _root = root ?? throw new ArgumentNullException(nameof(root));

    public async Task<RoleplayStorageResolution> ResolveAsync(
        string sessionId,
        CancellationToken ct = default
    )
    {
        await Task.Yield();
        if (!IsSessionId(sessionId))
        {
            return RoleplayStorageResolution.Fail(
                HaloAgent.Bridge.Contracts.HaloErrorCodes.RoleplayBranchUnconfigured,
                "会话标识无效或未配置"
            );
        }

        List<RoleplayStorage> matches = new();
        foreach (RoleplayStorage storage in EnumerateStorages())
        {
            ct.ThrowIfCancellationRequested();
            if (ContainsSession(storage, sessionId))
            {
                matches.Add(storage);
            }
        }
        if (matches.Count == 1)
        {
            return RoleplayStorageResolution.Ok(matches[0]);
        }
        return RoleplayStorageResolution.Fail(
            HaloAgent.Bridge.Contracts.HaloErrorCodes.RoleplayBranchUnconfigured,
            matches.Count > 1 ? "会话在多个角色扮演空间中歧义存在" : "会话未配置或存储位置不可用"
        );
    }

    /// <summary>只枚举当前数据根下合法 rp_ 目录，不创建目录或数据库。</summary>
    public IReadOnlyList<RoleplayStorage> EnumerateStorages()
    {
        var result = new List<RoleplayStorage>();
        string rootPath = _root.RoleplayDirectory;
        if (!Directory.Exists(rootPath))
        {
            return result;
        }
        string rootFullPath = Path.GetFullPath(rootPath);
        foreach (
            string directory in Directory.EnumerateDirectories(
                rootPath,
                "rp_*",
                SearchOption.TopDirectoryOnly
            )
        )
        {
            string name = Path.GetFileName(directory);
            if (!IsWorkspaceId(name))
            {
                continue;
            }
            string fullDirectory = Path.GetFullPath(directory);
            if (
                !fullDirectory.StartsWith(
                    rootFullPath + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                continue;
            }
            string dbPath = _root.GetDbPath(name);
            if (File.Exists(dbPath))
            {
                result.Add(new RoleplayStorage(_root, name));
            }
        }
        return result;
    }

    private static bool ContainsSession(RoleplayStorage storage, string sessionId)
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = storage.DbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            };
            using var conn = new SqliteConnection(builder.ConnectionString);
            conn.Open();
            using (var version = conn.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version;";
                if (
                    Convert.ToInt32(version.ExecuteScalar())
                    != RoleplayHistorySchema.CurrentFormatVersion
                )
                {
                    return false;
                }
            }
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT 1 FROM sessions WHERE session_id=$sid UNION ALL"
                + " SELECT 1 FROM session_config WHERE session_id=$sid LIMIT 1;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            object? value = cmd.ExecuteScalar();
            return value != null && value != DBNull.Value;
        }
        catch (SqliteException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSessionId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && value.IndexOf('\0') < 0;

    private static bool IsWorkspaceId(string? value)
    {
        if (!RoleplayWorkspaceScope.IsWorkspaceId(value) || value!.Length > 128)
        {
            return false;
        }
        foreach (char character in value)
        {
            if (!char.IsLetterOrDigit(character) && character != '_' && character != '-')
            {
                return false;
            }
        }
        return true;
    }
}
