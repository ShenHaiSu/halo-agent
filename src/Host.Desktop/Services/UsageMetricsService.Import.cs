using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Logging;
using Microsoft.Data.Sqlite;

namespace Host.Desktop.Services;

public sealed partial class UsageMetricsService
{
    /// <summary>
    /// 合并外部用量行：<paramref name="exportProviderTargets"/> 以导出侧服务商名为键
    /// （导出条目不携带 Id，用量行只能按名称反查归属），给出本地落盘后的 Provider Id 与名称；
    /// 映射不到的 Provider 其用量行直接跳过（不串号）。
    /// request_id 为唯一键，重复行忽略，返回实际插入行数。
    /// </summary>
    public int MergeUsage(
        IEnumerable<UsageExportRow> rows,
        IReadOnlyDictionary<string, UsageMergeTarget> exportProviderTargets
    )
    {
        if (rows == null)
        {
            return 0;
        }

        var pending = new List<PendingUsageRow>();
        foreach (UsageExportRow row in rows)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.RequestId))
            {
                continue;
            }

            if (
                exportProviderTargets == null
                || !exportProviderTargets.TryGetValue(
                    (row.ProviderName ?? string.Empty).Trim(),
                    out var target
                )
                || target == null
                || string.IsNullOrWhiteSpace(target.LocalProviderId)
            )
            {
                continue;
            }

            pending.Add(
                new PendingUsageRow
                {
                    ProviderId = target.LocalProviderId,
                    ProviderName = string.IsNullOrWhiteSpace(target.LocalProviderName)
                        ? (row.ProviderName ?? string.Empty)
                        : target.LocalProviderName,
                    ModelId = row.ModelId ?? string.Empty,
                    ModelDisplay = string.IsNullOrWhiteSpace(row.ModelDisplay)
                        ? (row.ModelId ?? string.Empty)
                        : row.ModelDisplay,
                    Protocol = row.Protocol ?? string.Empty,
                    Input = Math.Max(0, row.InputTokens),
                    Output = Math.Max(0, row.OutputTokens),
                    Cached = Math.Max(0, row.CachedTokens),
                    Status = string.IsNullOrWhiteSpace(row.Status) ? "ok" : row.Status,
                    RequestId = row.RequestId,
                    SessionId = row.SessionId ?? string.Empty,
                    WorkspaceId = row.WorkspaceId ?? string.Empty,
                    Source = UsageRecorder.NormalizeSource(row.Source, UsageRecorder.SourceAgent),
                    Estimated = row.Estimated ? 1 : 0
                }
            );
        }

        if (pending.Count == 0)
        {
            return 0;
        }

        if (!_ready)
        {
            TryInitialize();
        }

        if (!_ready)
        {
            HaloLogger.App.Warn("[Usage] 用量合并跳过：用量库不可用");
            return 0;
        }

        int inserted = 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            @"INSERT OR IGNORE INTO llm_usage_records
(provider_id,provider_name,model_id,model_display,protocol,input_tokens,output_tokens,cached_tokens,hit_rate,status,source,estimated,request_id,session_id,workspace_id,request_date,request_time,request_datetime,created_utc)
VALUES ($p,$pn,$m,$md,$pr,$i,$o,$c,$h,$s,$src,$est,$r,$sess,$ws,$d,$t,$dt,$u);";
        var pp = Bind(cmd, "$p");
        var ppn = Bind(cmd, "$pn");
        var pm = Bind(cmd, "$m");
        var pmd = Bind(cmd, "$md");
        var ppr = Bind(cmd, "$pr");
        var pi = Bind(cmd, "$i");
        var po = Bind(cmd, "$o");
        var pc = Bind(cmd, "$c");
        var ph = Bind(cmd, "$h");
        var ps = Bind(cmd, "$s");
        var psrc = Bind(cmd, "$src");
        var pest = Bind(cmd, "$est");
        var pr = Bind(cmd, "$r");
        var pse = Bind(cmd, "$sess");
        var pws = Bind(cmd, "$ws");
        var pd = Bind(cmd, "$d");
        var pt = Bind(cmd, "$t");
        var pdt = Bind(cmd, "$dt");
        var pu = Bind(cmd, "$u");

        DateTime now = NowLocal();
        foreach (PendingUsageRow row in pending)
        {
            double hit = row.Input > 0 ? Math.Clamp((double)row.Cached / row.Input, 0, 1) : 0;
            pp.Value = row.ProviderId;
            ppn.Value = row.ProviderName;
            pm.Value = row.ModelId;
            pmd.Value = row.ModelDisplay;
            ppr.Value = row.Protocol;
            pi.Value = row.Input;
            po.Value = row.Output;
            pc.Value = row.Cached;
            ph.Value = hit;
            ps.Value = row.Status;
            psrc.Value = row.Source;
            pest.Value = row.Estimated != 0 ? 1 : 0;
            pr.Value = row.RequestId;
            pse.Value = row.SessionId;
            pws.Value = row.WorkspaceId;
            pd.Value = now.ToString("yyyy-MM-dd");
            pt.Value = now.ToString("HH:mm:ss");
            pdt.Value = now.ToString("yyyy-MM-dd HH:mm:ss");
            pu.Value = DateTime.UtcNow.ToString("o");
            inserted += cmd.ExecuteNonQuery();
        }

        tx.Commit();
        HaloLogger.App.Info($"[Usage] 配置迁移合并用量 {inserted}/{pending.Count} 行");
        return inserted;
    }

    private static SqliteParameter Bind(SqliteCommand cmd, string name)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        cmd.Parameters.Add(p);
        return p;
    }
}

/// <summary>用量重映射目标：本地 Provider 的 Id 与展示名。</summary>
public sealed record UsageMergeTarget(string LocalProviderId, string LocalProviderName);
