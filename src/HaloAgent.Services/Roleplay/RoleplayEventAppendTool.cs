using System.Text.Json;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Tools;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 追加一条事件：append-only，无 update/delete；只写 staging，
/// origin_call_id 在提交时唯一防重放，seq 由提交器在事务内分配。
/// </summary>
public sealed class RoleplayEventAppendTool : IRoleplayDomainToolHandler
{
    public const string ToolName = "roleplay_event_append";

    private const string Schema =
        "{\"type\":\"object\",\"properties\":{"
        + "\"summary\":{\"type\":\"string\",\"description\":\"事件摘要\",\"minLength\":1,\"maxLength\":500},"
        + "\"tag\":{\"type\":\"string\",\"description\":\"事件标签\",\"maxLength\":32}"
        + "},\"required\":[\"summary\"],\"additionalProperties\":false,\"strict\":true}";

    public string Name => ToolName;

    public string Description => "追加当前会话的一条事件（回合末生效，append-only）";

    public ToolDefinition GetDefinition() =>
        new(Name, Description, Schema)
        {
            Strict = true,
            Category = "domain",
            PromptBrief = "记录一个已发生的剧情事件，回合成功末生效。",
            PromptRules = new[]
            {
                "仅可写 summary/tag；seq/source/origin_* 由服务端管理。",
                "同一调用重复提交按 origin_call_id 幂等去重。",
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
                new[] { "summary", "tag" },
                out Dictionary<string, JsonElement> props,
                out ToolResult? failure
            )
        )
        {
            return failure!;
        }

        if (
            !RoleplayToolArgumentGuard.TryString(
                props,
                "summary",
                true,
                1,
                500,
                out string? summary,
                out failure
            )
            || !RoleplayToolArgumentGuard.TryString(
                props,
                "tag",
                false,
                0,
                32,
                out string? tag,
                out failure
            )
        )
        {
            return failure!;
        }

        try
        {
            EventAppendReceipt receipt = await staging
                .StageEventAppendAsync(
                    new EventAppend
                    {
                        Summary = summary!,
                        Tag = tag,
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
