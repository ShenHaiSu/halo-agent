using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services.Roleplay;

namespace Host.Desktop.Bridge;

/// <summary>
/// 空间会话宿主桥：在既有角色扮演独立库上落地创建、列举、配置读写与提示词预览。
/// 全部方法返回 Task&lt;BridgeResponse&lt;T&gt;&gt;，纯 DB 访问不弹原生对话框（可在 CEF 后台线程执行）。
/// </summary>
public sealed partial class HostBridgeFacade
{
    private static readonly JsonSerializerOptions ConfigJson = HaloJsonOptions.CompactCamelCase;

    /// <summary>新建角色扮演空间：生成 rp_ 前缀 id、建独立库并写入 ready 基线配置。</summary>
    public async Task<BridgeResponse<SpaceInstanceDto>> CreateSpaceSession(
        SpaceSessionCreateRequest request
    )
    {
        try
        {
            SpaceSessionCreateRequest effective = request ?? new SpaceSessionCreateRequest();
            string sessionId = NewSessionId();
            var root = new RoleplayStorageRoot(_storageManager);
            await Task.Run(() => root.EnsureDatabase(sessionId)).ConfigureAwait(false);
            var storage = new RoleplayStorage(root, sessionId);
            await storage
                .EnsureSessionConfigAsync(sessionId, effective.CardId, false)
                .ConfigureAwait(false);

            string utc = DateTime.UtcNow.ToString("o");
            var instance = new SpaceInstanceDto
            {
                SessionId = sessionId,
                Title = effective.Title ?? string.Empty,
                SetupComplete = false,
                CardLocked = false,
                ActiveCardId = effective.CardId,
                CreatedAtUtc = utc,
                UpdatedAtUtc = utc,
            };
            return BridgeResponse<SpaceInstanceDto>.Success(instance);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("CreateSpaceSession failed", ex);
            return BridgeResponse<SpaceInstanceDto>.Fail(
                HaloErrorCodes.Internal,
                "新建空间失败：" + ex.Message
            );
        }
    }

    /// <summary>列举空间会话：仅扫描 rp_* 独立库，逐库读配置；空目录返回显式空数组。</summary>
    public async Task<BridgeResponse<SpaceInstanceDto[]>> ListSpaceSessions()
    {
        try
        {
            var root = new RoleplayStorageRoot(_storageManager);
            var locator = new RoleplayStorageLocator(root);
            var instances = new List<SpaceInstanceDto>();
            foreach (RoleplayStorage storage in locator.EnumerateStorages())
            {
                SpaceConfigRow? row = await ReadConfigRowAsync(storage, storage.SpaceInstanceId)
                    .ConfigureAwait(false);
                if (row != null)
                {
                    instances.Add(ToInstanceDto(row));
                }
            }
            return BridgeResponse<SpaceInstanceDto[]>.Success(instances.ToArray());
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ListSpaceSessions failed", ex);
            return BridgeResponse<SpaceInstanceDto[]>.Fail(
                HaloErrorCodes.Internal,
                "列举空间失败：" + ex.Message
            );
        }
    }

    /// <summary>读空间配置：配置行不存在返回 ROLEPLAY_CONFIG_REQUIRED。</summary>
    public async Task<BridgeResponse<SpaceConfigDto>> GetSpaceConfig(string sessionId)
    {
        try
        {
            if (!TryOpenStorage(sessionId, out RoleplayStorage? storage))
            {
                return BridgeResponse<SpaceConfigDto>.Fail(
                    HaloErrorCodes.RoleplayConfigRequired,
                    "会话标识无效或未配置"
                );
            }
            SpaceConfigRow? row = await ReadConfigRowAsync(storage!, sessionId)
                .ConfigureAwait(false);
            if (row == null)
            {
                return BridgeResponse<SpaceConfigDto>.Fail(
                    HaloErrorCodes.RoleplayConfigRequired,
                    "角色扮演配置不存在"
                );
            }
            return BridgeResponse<SpaceConfigDto>.Success(ToConfigDto(row));
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetSpaceConfig failed", ex);
            return BridgeResponse<SpaceConfigDto>.Fail(
                HaloErrorCodes.Internal,
                "读取配置失败：" + ex.Message
            );
        }
    }

    /// <summary>
    /// 保存空间配置：服务端绑定 sessionId；换卡走原子条件更新（锁定返回 ROLEPLAY_CARD_LOCKED），
    /// 元数据与完成标记落 session_config，回读组装 DTO。
    /// </summary>
    public async Task<BridgeResponse<SpaceConfigDto>> SaveSpaceConfig(
        SaveSpaceConfigRequest request
    )
    {
        try
        {
            if (request == null || !TryOpenStorage(request.SessionId, out RoleplayStorage? storage))
            {
                return BridgeResponse<SpaceConfigDto>.Fail(
                    HaloErrorCodes.RoleplayConfigRequired,
                    "会话标识无效或未配置"
                );
            }

            if (!string.IsNullOrWhiteSpace(request.ActiveCardId))
            {
                int changed = await storage!
                    .TryChangeActiveCardAsync(request.SessionId, request.ActiveCardId!)
                    .ConfigureAwait(false);
                if (changed == 0)
                {
                    return BridgeResponse<SpaceConfigDto>.Fail(
                        HaloErrorCodes.RoleplayCardLocked,
                        "角色卡已锁定或配置不存在，无法更换"
                    );
                }
            }

            if (request.CardMetadata != null)
            {
                await storage!
                    .WriteCardMetadataAsync(
                        request.SessionId,
                        new RoleplayCardMetadata
                        {
                            CardDisplayName = request.CardMetadata.DisplayName,
                            CardAvatarRef = request.CardMetadata.AvatarRef,
                            CardTagsJson = JsonSerializer.Serialize(
                                request.CardMetadata.Tags ?? Array.Empty<string>(),
                                ConfigJson
                            ),
                            CardNote = request.CardMetadata.Note,
                        }
                    )
                    .ConfigureAwait(false);
            }

            await WriteConfigFlagsAsync(storage!, request).ConfigureAwait(false);

            SpaceConfigRow? row = await ReadConfigRowAsync(storage!, request.SessionId)
                .ConfigureAwait(false);
            if (row == null)
            {
                return BridgeResponse<SpaceConfigDto>.Fail(
                    HaloErrorCodes.RoleplayConfigRequired,
                    "角色扮演配置不存在"
                );
            }
            return BridgeResponse<SpaceConfigDto>.Success(ToConfigDto(row));
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SaveSpaceConfig failed", ex);
            return BridgeResponse<SpaceConfigDto>.Fail(
                HaloErrorCodes.Internal,
                "保存配置失败：" + ex.Message
            );
        }
    }

    /// <summary>提示词预览：按会话配置（可选 cardJson 覆盖）拼装文本并列出缺失段，不落盘。</summary>
    public async Task<BridgeResponse<SpacePromptPreviewDto>> PreviewSpacePrompt(
        PreviewSpacePromptRequest request
    )
    {
        try
        {
            if (request == null || !TryOpenStorage(request.SessionId, out RoleplayStorage? storage))
            {
                return BridgeResponse<SpacePromptPreviewDto>.Fail(
                    HaloErrorCodes.RoleplayConfigRequired,
                    "会话标识无效或未配置"
                );
            }
            SpaceConfigRow? row = await ReadConfigRowAsync(storage!, request.SessionId)
                .ConfigureAwait(false);
            if (row == null)
            {
                return BridgeResponse<SpacePromptPreviewDto>.Fail(
                    HaloErrorCodes.RoleplayConfigRequired,
                    "角色扮演配置不存在"
                );
            }

            CardPromptFields? fields = null;
            if (!string.IsNullOrWhiteSpace(request.CardJson))
            {
                RoleCardParser.PreviewResult parsed = RoleCardParser.ParseJson(
                    request.CardJson!,
                    "preview.json"
                );
                if (parsed.Ok)
                {
                    fields = new CardPromptFields(
                        parsed.Name,
                        PickField(parsed.PersonalityFields, "description"),
                        PickField(parsed.PersonalityFields, "personality"),
                        PickField(parsed.PersonalityFields, "scenario"),
                        PickField(parsed.PersonalityFields, "first_mes"),
                        PickField(parsed.PersonalityFields, "mes_example")
                    );
                }
            }
            if (fields == null && !string.IsNullOrWhiteSpace(row.ActiveCardId))
            {
                fields = await ReadCardFieldsAsync(storage!, row.ActiveCardId!)
                    .ConfigureAwait(false);
            }

            var parts = new List<string>();
            var missing = new List<string>();
            if (fields != null)
            {
                AppendPart(parts, "角色", fields.Name);
                AppendPart(parts, "设定", fields.Description);
                AppendPart(parts, "性格", fields.Personality);
                AppendPart(parts, "场景", fields.Scenario);
                AppendPart(parts, "开场", fields.FirstMessage);
                AppendPart(parts, "示例对白", fields.ExampleDialogue);
            }
            else
            {
                missing.Add("activeCard");
            }

            string[] order = request.WorldbookOrder ?? ParseStringArray(row.WorldbookOrderJson);
            if (order.Length > 0)
            {
                parts.Add("世界书顺序：" + string.Join(", ", order));
            }
            if (!row.SetupComplete)
            {
                missing.Add("worldbook");
                missing.Add("events");
            }

            var preview = new SpacePromptPreviewDto
            {
                Prompt = string.Join("\n\n", parts),
                Missing = missing.ToArray(),
                Ready = missing.Count == 0,
            };
            return BridgeResponse<SpacePromptPreviewDto>.Success(preview);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("PreviewSpacePrompt failed", ex);
            return BridgeResponse<SpacePromptPreviewDto>.Fail(
                HaloErrorCodes.Internal,
                "提示词预览失败：" + ex.Message
            );
        }
    }

    private static string NewSessionId()
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string suffix = Guid.NewGuid().ToString("N").Substring(0, 12);
        return RoleplayWorkspaceScope.WorkspaceIdPrefix + stamp + "_" + suffix;
    }

    private bool TryOpenStorage(string? sessionId, out RoleplayStorage? storage)
    {
        storage = null;
        if (
            string.IsNullOrWhiteSpace(sessionId) || !RoleplayWorkspaceScope.IsWorkspaceId(sessionId)
        )
        {
            return false;
        }
        storage = new RoleplayStorage(new RoleplayStorageRoot(_storageManager), sessionId);
        return true;
    }

    private static async Task<SpaceConfigRow?> ReadConfigRowAsync(
        RoleplayStorage storage,
        string sessionId
    )
    {
        storage.EnsureDatabase();
        using var conn = storage.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT session_id, setup_complete, active_card_id, card_locked, state_json,"
            + " worldbook_order_json, card_display_name, card_avatar_ref, card_tags_json,"
            + " card_note, updated_utc FROM session_config WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await reader.ReadAsync().ConfigureAwait(false))
        {
            return null;
        }
        return new SpaceConfigRow(
            reader.GetString(0),
            reader.GetInt32(1) != 0,
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetInt32(3) != 0,
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? string.Empty : reader.GetString(10)
        );
    }

    private static async Task WriteConfigFlagsAsync(
        RoleplayStorage storage,
        SaveSpaceConfigRequest request
    )
    {
        if (request.SetupComplete == null && request.WorldbookOrder == null)
        {
            return;
        }

        storage.EnsureDatabase();
        using var conn = storage.OpenConnection();
        using var cmd = conn.CreateCommand();
        var assignments = new List<string>();
        if (request.SetupComplete != null)
        {
            assignments.Add("setup_complete=$setup");
            cmd.Parameters.AddWithValue("$setup", request.SetupComplete.Value ? 1 : 0);
        }
        if (request.WorldbookOrder != null)
        {
            assignments.Add("worldbook_order_json=$order");
            cmd.Parameters.AddWithValue(
                "$order",
                JsonSerializer.Serialize(request.WorldbookOrder, ConfigJson)
            );
        }
        assignments.Add("updated_utc=$utc");
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$sid", request.SessionId);
        cmd.CommandText =
            "UPDATE session_config SET "
            + string.Join(", ", assignments)
            + " WHERE session_id=$sid;";
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task<CardPromptFields?> ReadCardFieldsAsync(
        RoleplayStorage storage,
        string cardId
    )
    {
        storage.EnsureDatabase();
        using var conn = storage.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT name, description, personality, scenario, first_message, example_dialogue"
            + " FROM cards WHERE card_id=$card;";
        cmd.Parameters.AddWithValue("$card", cardId);
        using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await reader.ReadAsync().ConfigureAwait(false))
        {
            return null;
        }
        return new CardPromptFields(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5)
        );
    }

    private static SpaceConfigDto ToConfigDto(SpaceConfigRow row) =>
        new()
        {
            SessionId = row.SessionId,
            SetupComplete = row.SetupComplete,
            CardLocked = row.CardLocked,
            ActiveCardId = row.ActiveCardId,
            CardMetadata = new RoleplayCardMetadataDto
            {
                DisplayName = row.CardDisplayName,
                AvatarRef = row.CardAvatarRef,
                Tags = ParseStringArray(row.CardTagsJson),
                Note = row.CardNote,
            },
            WorldbookOrder = ParseStringArray(row.WorldbookOrderJson),
            StateJson = row.StateJson ?? string.Empty,
            UpdatedAtUtc = row.UpdatedUtc,
        };

    private static SpaceInstanceDto ToInstanceDto(SpaceConfigRow row) =>
        new()
        {
            SessionId = row.SessionId,
            // 独立库 schema 无 title 列；列表以空标题呈现，前端回落为「未命名空间」。
            Title = string.Empty,
            SetupComplete = row.SetupComplete,
            CardLocked = row.CardLocked,
            ActiveCardId = row.ActiveCardId,
            CreatedAtUtc = row.UpdatedUtc,
            UpdatedAtUtc = row.UpdatedUtc,
        };

    private static string[] ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<string>();
        }
        try
        {
            return JsonSerializer.Deserialize<string[]>(json, ConfigJson) ?? Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static string? PickField(IReadOnlyDictionary<string, string>? fields, string key)
    {
        if (fields == null)
        {
            return null;
        }
        foreach (KeyValuePair<string, string> pair in fields)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }
        return null;
    }

    private static void AppendPart(List<string> parts, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parts.Add(label + "：" + value);
        }
    }

    private sealed record SpaceConfigRow(
        string SessionId,
        bool SetupComplete,
        string? ActiveCardId,
        bool CardLocked,
        string? StateJson,
        string? WorldbookOrderJson,
        string? CardDisplayName,
        string? CardAvatarRef,
        string? CardTagsJson,
        string? CardNote,
        string UpdatedUtc
    );

    private sealed record CardPromptFields(
        string? Name,
        string? Description,
        string? Personality,
        string? Scenario,
        string? FirstMessage,
        string? ExampleDialogue
    );
}
