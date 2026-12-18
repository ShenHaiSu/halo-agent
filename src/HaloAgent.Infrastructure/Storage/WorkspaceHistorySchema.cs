using HaloAgent.Infrastructure.Logging;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 工作区级历史库的目标结构基线：建库语句、结构版本常量、
/// 已有库版本校验与会话格式路由断言。
/// 块与轮次主键为全局唯一（生成策略保证跨会话不碰撞；同值跨会话写入按覆盖或合并处理，不提供隔离）。
/// 消息键为会话内复合唯一，允许跨会话同值共存。
/// 权威版本定义见目标架构规范；元数据文件为真相源，本类仅表达库侧结构。
/// </summary>
public static class WorkspaceHistorySchema
{
    /// <summary>当前工作区库结构版本：建库写入与版本校验的唯一口径。</summary>
    public const int CurrentFormatVersion = 3;

    /// <summary>
    /// 返回目标库的数据定义语句：会话注册表、三张业务表与三组复合索引。
    /// 仅含 DDL，不含版本标记语句；版本标记由 <see cref="EnsureSchema"/> 单独执行。
    /// </summary>
    public static string BuildCreateSql() => HistoryCoreDdl.BuildTablesSql();

    /// <summary>
    /// 在给定连接上建表并对齐结构版本。
    /// 空库（尚无业务表）允许初始化并写入当前版本；
    /// 已有业务表但版本标记不是当前值的库一律拒绝，不做迁移与静默兼容。
    /// 错误归档三列（error_code/error_message/http_status）为可空附加列，
    /// 走同版本就地补列，老轮读出为空回退固定文案，不触发版本拒绝。
    /// </summary>
    public static void EnsureSchema(SqliteConnection conn)
    {
        if (conn == null)
        {
            throw new ArgumentNullException(nameof(conn));
        }

        bool hasBusinessTables = HasAnyBusinessTable(conn);
        int current = ReadUserVersion(conn);
        if (hasBusinessTables && current != CurrentFormatVersion)
        {
            throw new UnsupportedFormatException(
                "Unsupported workspace library version "
                    + current
                    + ", expected "
                    + CurrentFormatVersion
                    + "."
            );
        }

        // 建表语句幂等（IF NOT EXISTS）：新库直接含错误归档三列，旧库不受影响走下方补列。
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = BuildCreateSql();
            cmd.ExecuteNonQuery();
        }

        // 旧库就地补列：error_code/error_message/http_status 均为可空，老轮读出为空回退固定文案。
        using (var migrate = conn.CreateCommand())
        {
            migrate.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('turns') WHERE name='error_code';";
            object? hit = migrate.ExecuteScalar();
            bool hasErrorCols = hit != null && hit != DBNull.Value && Convert.ToInt32(hit) > 0;
            if (!hasErrorCols)
            {
                // SQLite 不支持多语句单命令，逐条执行。
                foreach (
                    string part in new[]
                    {
                        "ALTER TABLE turns ADD COLUMN error_code TEXT;",
                        "ALTER TABLE turns ADD COLUMN error_message TEXT;",
                        "ALTER TABLE turns ADD COLUMN http_status INTEGER;",
                    }
                )
                {
                    using var one = conn.CreateCommand();
                    one.CommandText = part;
                    one.ExecuteNonQuery();
                }
            }
        }

        using (var version = conn.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version = " + CurrentFormatVersion + ";";
            version.ExecuteNonQuery();
        }
    }

    /// <summary>
    public static void EnsureSupportedFormat(int? format, string? sessionId = null)
    {
        if (format == CurrentFormatVersion)
        {
            return;
        }

        if (!format.HasValue)
        {
            throw new LegacySessionFormatException("旧格式不支持：该会话由更早版本创建，无法在当前版本打开。");
        }

        try
        {
            HaloLogger.App.Error(
                "[WorkspaceSchema] Unsupported session format sess="
                    + (sessionId ?? string.Empty)
                    + " format="
                    + format.Value
            );
        }
        catch { }

        throw new UnsupportedFormatException(
            "Unsupported session format "
                + format.Value
                + " for session '"
                + (sessionId ?? string.Empty)
                + "'."
        );
    }

    private static int ReadUserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        object? value = cmd.ExecuteScalar();
        if (value == null || value == DBNull.Value)
        {
            return 0;
        }

        try
        {
            return Convert.ToInt32(value);
        }
        catch
        {
            return 0;
        }
    }

    private static bool HasAnyBusinessTable(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'"
            + " AND name IN ('sessions','messages','blocks','turns');";
        object? value = cmd.ExecuteScalar();
        if (value == null || value == DBNull.Value)
        {
            return false;
        }

        try
        {
            return Convert.ToInt32(value) > 0;
        }
        catch
        {
            return false;
        }
    }
}
