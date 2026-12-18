using System.Text.Json;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Tools;

namespace HaloAgent.Services.Roleplay;

/// <summary>只读当前会话事件，按 seq 升序返回；会话身份由服务端注入。</summary>
public sealed class RoleplayEventQueryTool : IRoleplayDomainToolHandler
{
    public const string ToolName = "roleplay_event_query";

    private const string Schema =
        "{\"type\":\"object\",\"properties\":{"
        + "\"since_seq\":{\"type\":\"integer\",\"description\":\"仅返回 seq 大于该值的事件\",\"minimum\":0},"
        + "\"tag\":{\"type\":\"string\",\"description\":\"按 tag 精确过滤\",\"maxLength\":32},"
        + "\"limit\":{\"type\":\"integer\",\"description\":\"返回条数上限\",\"minimum\":1,\"maximum\":200}"
        + "},\"required\":[],\"additionalProperties\":false,\"strict\":true}";

    public string Name => ToolName;

    public string Description => "查询当前会话事件（只读，seq 升序）";

    public ToolDefinition GetDefinition() =>
        new(Name, Description, Schema)
        {
            Strict = true,
            Category = "domain",
            PromptBrief = "查询当前会话已发生的事件，支持游标与标签过滤。",
            PromptRules = new[]
            {
                "只读当前会话；不可传 session_id / origin_* / scope 等字段。",
                "since_seq 为游标，返回其后事件；limit 不超过 200。",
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
                new[] { "since_seq", "tag", "limit" },
                out Dictionary<string, JsonElement> props,
                out ToolResult? failure
            )
        )
        {
            return failure!;
        }

        if (
            !RoleplayToolArgumentGuard.TryLong(
                props,
                "since_seq",
                0,
                long.MaxValue,
                out long sinceSeq,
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
            || !RoleplayToolArgumentGuard.TryInt(props, "limit", 1, 200, out int limit, out failure)
        )
        {
            return failure!;
        }

        try
        {
            EventQueryProjection projection = await staging
                .QueryEventsAsync(
                    new EventQuery
                    {
                        SinceSeq = sinceSeq,
                        Tag = tag,
                        Limit = limit == 0 ? 200 : limit,
                    },
                    ct
                )
                .ConfigureAwait(false);
            string json = RoleplayToolArgumentGuard.ToJson(projection);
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
