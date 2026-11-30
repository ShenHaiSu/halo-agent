using Host.Desktop.Core.Models;
using Microsoft.Data.Sqlite;

namespace Host.Desktop.Services;

public sealed partial class UsageMetricsService
{
    /// <summary>
    /// 只读导出全部用量行（按创建时间升序）。走独立只读连接，不干扰单写者队列；
    /// 空库返回空列表，不抛错。
    /// </summary>
    public List<UsageExportRow> ExportAllUsageRows()
    {
        var rows = new List<UsageExportRow>();
        using var conn = OpenRead();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            @"SELECT provider_id, provider_name, model_id, model_display, protocol,
       input_tokens, output_tokens, cached_tokens, hit_rate, status, source, estimated,
       request_id, session_id, workspace_id, request_date, request_time, request_datetime, created_utc
FROM llm_usage_records ORDER BY created_utc;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(
                new UsageExportRow
                {
                    ProviderId = reader.GetString(0),
                    ProviderName = reader.GetString(1),
                    ModelId = reader.GetString(2),
                    ModelDisplay = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                    Protocol = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    InputTokens = reader.GetInt64(5),
                    OutputTokens = reader.GetInt64(6),
                    CachedTokens = reader.GetInt64(7),
                    HitRate = reader.GetDouble(8),
                    Status = reader.IsDBNull(9) ? "ok" : reader.GetString(9),
                    Source = reader.IsDBNull(10) ? "agent" : reader.GetString(10),
                    Estimated = reader.GetInt32(11) != 0,
                    RequestId = reader.GetString(12),
                    SessionId = reader.IsDBNull(13) ? string.Empty : reader.GetString(13),
                    WorkspaceId = reader.IsDBNull(14) ? string.Empty : reader.GetString(14),
                    RequestDate = reader.GetString(15),
                    RequestTime = reader.GetString(16),
                    RequestDatetime = reader.GetString(17),
                    CreatedUtc = reader.GetString(18)
                }
            );
        }

        return rows;
    }
}
