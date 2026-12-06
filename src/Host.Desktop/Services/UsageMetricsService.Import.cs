using System.Globalization;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Logging;
using Microsoft.Data.Sqlite;

namespace Host.Desktop.Services;

public sealed partial class UsageMetricsService
{
    /// <summary>
    /// 合并外部用量行：<paramref name="exportProviderTargets"/> 以导出侧服务商 BaseUrl 归一键为键
    /// （与 Provider 导入命中本地同一口径，改名不影响归属），给出本地落盘后的 Provider Id 与名称；
    /// 映射不到的 Provider 其用量行跳过并计入 <paramref name="skipped"/>，不串号。
    /// 导出携带的请求时间原样透传，缺失或非法才回退当前时钟。
    /// request_id 为唯一键，重复行忽略（迁移幂等，不翻倍），返回实际插入行数。
    /// </summary>
    public int MergeUsage(
        IEnumerable<UsageExportRow> rows,
        IReadOnlyDictionary<string, UsageMergeTarget> exportProviderTargets,
        out int skipped
    )
    {
        skipped = 0;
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
                || !TryResolveTarget(row, exportProviderTargets, out var target)
                || target == null
                || string.IsNullOrWhiteSpace(target.LocalProviderId)
            )
            {
                skipped++;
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
                    Estimated = row.Estimated ? 1 : 0,
                    RequestDate = row.RequestDate,
                    RequestTime = row.RequestTime,
                    RequestDatetime = row.RequestDatetime,
                    CreatedUtc = row.CreatedUtc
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
            pd.Value = ResolveRequestDate(row.RequestDate, row.RequestDatetime, now);
            pt.Value = ResolveRequestTime(row.RequestTime, row.RequestDatetime, now);
            pdt.Value = ResolveRequestDatetime(row.RequestDatetime, now);
            pu.Value = ResolveCreatedUtc(row.CreatedUtc);
            inserted += cmd.ExecuteNonQuery();
        }

        tx.Commit();
        HaloLogger.App.Info(
            $"[Usage] 配置迁移合并用量 {inserted}/{pending.Count} 行，跳过 {skipped} 行（Provider 未导入）"
        );
        return inserted;
    }

    /// <summary>BaseUrl 归一：去尾斜杠 + 大小写无关，作为用量归属与 Provider 去重的统一键。</summary>
    public static string NormalizeBaseUrlKey(string? baseUrl)
    {
        string trimmed = (baseUrl ?? string.Empty).Trim();
        return trimmed.TrimEnd('/').ToLowerInvariant();
    }

    /// <summary>
    /// 解析用量行归属目标：优先按导出侧 BaseUrl 归一命中；
    /// 老导出无 BaseUrl 时回退按服务商名匹配（导入条目名即本地落盘名）。
    /// </summary>
    private static bool TryResolveTarget(
        UsageExportRow row,
        IReadOnlyDictionary<string, UsageMergeTarget> targets,
        out UsageMergeTarget? target
    )
    {
        target = null;
        string key = NormalizeBaseUrlKey(row.ProviderBaseUrl);
        if (key.Length > 0 && targets.TryGetValue(key, out target) && target != null)
        {
            return true;
        }

        // 回退：导出条目无 BaseUrl（旧版本）时按名称匹配。
        string name = (row.ProviderName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return false;
        }

        target = targets.Values.FirstOrDefault(t =>
            t != null
            && string.Equals(t.LocalProviderName, name, StringComparison.OrdinalIgnoreCase)
        );
        return target != null;
    }

    private static bool TryParseDate(string? value, out DateTime parsed) =>
        DateTime.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out parsed
        );

    private static bool TryParseDateTime(string? value, out DateTime parsed) =>
        DateTime.TryParseExact(
            value,
            "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out parsed
        );

    private static string ResolveRequestDate(
        string? requestDate,
        string? requestDatetime,
        DateTime now
    )
    {
        if (TryParseDate(requestDate, out DateTime d))
        {
            return d.ToString("yyyy-MM-dd");
        }

        if (TryParseDateTime(requestDatetime, out DateTime dt))
        {
            return dt.ToString("yyyy-MM-dd");
        }

        return now.ToString("yyyy-MM-dd");
    }

    private static string ResolveRequestTime(
        string? requestTime,
        string? requestDatetime,
        DateTime now
    )
    {
        if (
            !string.IsNullOrWhiteSpace(requestTime)
            && TimeSpan.TryParseExact(
                requestTime,
                "hh\\:mm\\:ss",
                CultureInfo.InvariantCulture,
                out _
            )
        )
        {
            return requestTime!;
        }

        if (TryParseDateTime(requestDatetime, out DateTime dt))
        {
            return dt.ToString("HH:mm:ss");
        }

        return now.ToString("HH:mm:ss");
    }

    private static string ResolveRequestDatetime(string? requestDatetime, DateTime now)
    {
        if (TryParseDateTime(requestDatetime, out DateTime dt))
        {
            return dt.ToString("yyyy-MM-dd HH:mm:ss");
        }

        return now.ToString("yyyy-MM-dd HH:mm:ss");
    }

    private static string ResolveCreatedUtc(string? createdUtc)
    {
        if (
            !string.IsNullOrWhiteSpace(createdUtc)
            && DateTime.TryParse(
                createdUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime parsed
            )
        )
        {
            return parsed.ToUniversalTime().ToString("o");
        }

        return DateTime.UtcNow.ToString("o");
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
