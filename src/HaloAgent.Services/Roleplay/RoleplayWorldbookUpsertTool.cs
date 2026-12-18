using System.Text.Json;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Tools;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 单条世界书 upsert：只写 staging，字段白名单 key/content/enabled；
/// order/version/source 由服务端管理，版本号乐观锁。
/// </summary>
public sealed class RoleplayWorldbookUpsertTool : IRoleplayDomainToolHandler
{
    public const string ToolName = "roleplay_worldbook_upsert";

    private const string Schema =
        "{\"type\":\"object\",\"properties\":{"
        + "\"entry_id\":{\"type\":[\"string\",\"null\"],\"description\":\"条目 id，空=新增\",\"maxLength\":128},"
        + "\"key\":{\"type\":\"string\",\"description\":\"条目键\",\"minLength\":1,\"maxLength\":64},"
        + "\"content\":{\"type\":\"string\",\"description\":\"条目正文\",\"minLength\":1,\"maxLength\":2000},"
        + "\"enabled\":{\"type\":\"boolean\",\"description\":\"是否启用\"},"
        + "\"expected_version\":{\"type\":\"integer\",\"description\":\"期望版本，新增填 0\",\"minimum\":0}"
        + "},\"required\":[\"key\",\"content\",\"expected_version\"],\"additionalProperties\":false,\"strict\":true}";

    public string Name => ToolName;

    public string Description => "新增或更新当前会话的一条世界书条目（回合末生效）";

    public ToolDefinition GetDefinition() =>
        new(Name, Description, Schema)
        {
            Strict = true,
            Category = "domain",
            PromptBrief = "新增或更新世界书条目，仅在回合成功末生效。",
            PromptRules = new[]
            {
                "仅可写 key/content/enabled；order/version/source 由服务端管理。",
                "更新已有条目须带 entry_id 与 expected_version（乐观锁）。",
            },
        };

    public Task<ToolResult> ExecuteAsync(
        ToolCallDto call,
        ToolContext context,
        CancellationToken ct = default
    ) =>
        Task.FromResult(
            ToolResult.FailCode(HaloErrorCodes.RoleplayToolNotAllowed, "领域工具必须经独立 registry 执行")
        );

    public async Task<ToolResult> ExecuteDomainAsync(
        ToolCallDto call,
        RoleplayToolIdentity identity,
        IRoleplayTurnStaging staging,
        CancellationToken ct = default
    )
    {
        if (
            !RoleplayToolArgumentGuard.TryParse(
                call.ArgumentsJson,
                new[] { "entry_id", "key", "content", "enabled", "expected_version" },
                out Dictionary<string, JsonElement> props,
                out ToolResult? failure
            )
        )
        {
            return failure!;
        }

        if (!props.ContainsKey("expected_version"))
        {
            return RoleplayToolArgumentGuard.FailParam("expected_version 为必填字段");
        }

        if (
            !RoleplayToolArgumentGuard.TryString(
                props,
                "entry_id",
                false,
                0,
                128,
                out string? entryId,
                out failure
            )
            || !RoleplayToolArgumentGuard.TryString(
                props,
                "key",
                true,
                1,
                64,
                out string? key,
                out failure
            )
            || !RoleplayToolArgumentGuard.TryString(
                props,
                "content",
                true,
                1,
                2000,
                out string? content,
                out failure
            )
            || !RoleplayToolArgumentGuard.TryBool(props, "enabled", out bool enabled, out failure)
            || !RoleplayToolArgumentGuard.TryInt(
                props,
                "expected_version",
                0,
                int.MaxValue,
                out int expectedVersion,
                out failure
            )
        )
        {
            return failure!;
        }

        if (!props.ContainsKey("enabled"))
        {
            enabled = true;
        }

        try
        {
            WorldbookUpsertReceipt receipt = await staging
                .StageWorldbookUpsertAsync(
                    new WorldbookUpsert
                    {
                        EntryId = string.IsNullOrWhiteSpace(entryId) ? null : entryId,
                        Key = key!,
                        Content = content!,
                        Enabled = enabled,
                        ExpectedVersion = expectedVersion,
                        CallId = string.IsNullOrWhiteSpace(identity.CallId)
                            ? call.Id
                            : identity.CallId,
                        TurnId = identity.TurnId,
                    },
                    ct
                )
                .ConfigureAwait(false);
            string json = RoleplayToolArgumentGuard.ToJson(receipt);
            ToolResult ok = ToolResult.Ok(json);
            ok.SuccessPayloadJson = json;
            return ok;
        }
        catch (RoleplayDomainException ex)
        {
            return ToolResult.FailCode(ex.Code, ex.Message, ex.PayloadJson);
        }
    }
}
