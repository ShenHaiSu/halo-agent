namespace Host.Desktop.Core.Models;

/// <summary>时间轴块展示类型：四值封闭，后端终裁，前端只做展示。</summary>
public static class TimelineBlockKind
{
    public const string Reasoning = "reasoning";
    public const string Text = "text";
    public const string ToolCall = "tool_call";
    public const string ToolResult = "tool_result";
}

/// <summary>时间轴块落盘标签：pending 只活内存，落盘前终裁为其余两值。</summary>
public static class TimelineBlockTag
{
    public const string Pending = "pending";
    public const string Process = "process";
    public const string Final = "final";
}

/// <summary>时间轴标签变更原因，与终裁表对齐，前端只按此表消费。</summary>
public static class TimelineTagReason
{
    public const string Demote = "demote";
    public const string Finalize = "finalize";
    public const string Flip = "flip";
}

/// <summary>轮次结束徽章，直接落盘，重进照显。</summary>
public static class TimelineTurnStatus
{
    public const string Completed = "completed";
    public const string Truncated = "truncated";
    public const string Cancelled = "cancelled";
    public const string Error = "error";
}

/// <summary>时间轴块：后端切分的最小展示单元，序号全局单调。</summary>
public sealed class TimelineBlock
{
    public string BlockId { get; set; } = string.Empty;
    public string TurnId { get; set; } = string.Empty;
    public int Iteration { get; set; }
    public long Sequence { get; set; }
    public string Kind { get; set; } = TimelineBlockKind.Text;
    public string Tag { get; set; } = TimelineBlockTag.Process;
    public string? CallId { get; set; }
    public string? FunctionName { get; set; }

    /// <summary>逐工具成败位：仅 tool_result 行有效；true=成功，false=失败，null=未知（老数据）。</summary>
    public bool? Success { get; set; }
    public int CharCount { get; set; }
    public string Preview { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? ContentRef { get; set; }
    public bool Truncated { get; set; }
}

/// <summary>轮次摘要：目录与盒头计数的唯一真相源，直接映射 turns 表。</summary>
public sealed class TurnSummary
{
    public string TurnId { get; set; } = string.Empty;
    public long TurnSeq { get; set; }

    /// <summary>P007：轮次语义；'turn' = 普通轮，'compact' = 压缩分隔。</summary>
    public string Kind { get; set; } = "turn";
    public int IterEnd { get; set; }
    public string UserPreview { get; set; } = string.Empty;

    /// <summary>用户原文全文：历史正文用；目录标签仍用 UserPreview。</summary>
    public string UserContent { get; set; } = string.Empty;
    public string? FinalBlockId { get; set; }
    public string FinalPreview { get; set; } = string.Empty;

    /// <summary>末轮正文全文：摘要层一次返回，首屏零额外请求；超限转外置引用，仅回预览。</summary>
    public string FinalContent { get; set; } = string.Empty;

    public int Blocks { get; set; }
    public int Tools { get; set; }
    public int Failed { get; set; }
    public long DurationMs { get; set; }
    public int Chars { get; set; }
    public string Status { get; set; } = TimelineTurnStatus.Completed;
    public string LastRequestId { get; set; } = string.Empty;

    /// <summary>失败归档：上游错误码（HTTP_xxx / 上游原 code / 本地 TIMEOUT 等）；成功轮为空。</summary>
    public string? ErrorCode { get; set; }

    /// <summary>失败归档：截断后的可读错误正文（密钥与完整上游 body 永不入库）。</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>失败归档：HTTP 数字状态（路径 A 实码；路径 B 流内失败为空）。</summary>
    public int? HttpStatus { get; set; }
    public string CreatedAtUtc { get; set; } = string.Empty;
    public string UpdatedAtUtc { get; set; } = string.Empty;
    public string AnchorKey { get; set; } = string.Empty;

    /// <summary>P007：本轮压缩覆盖的消息条数；普通轮恒 0。</summary>
    public int RemovedMessages { get; set; }

    /// <summary>摘要读出时投影的用户消息主键；仅用于历史操作，不参与导航渲染。</summary>
    public string? UserMessageId { get; set; }

    /// <summary>摘要读出时投影的本轮末条助手消息主键；失败轮或压缩轮为空。</summary>
    public string? AssistantMessageId { get; set; }
}

/// <summary>块内容点查结果：小块直接给全文，大块给引用再读文件。</summary>
public sealed class TimelineBlockContent
{
    public string BlockId { get; set; } = string.Empty;
    public string? CallId { get; set; }
    public string? FunctionName { get; set; }
    public long Seq { get; set; }
    public string Kind { get; set; } = TimelineBlockKind.Text;
    public string Tag { get; set; } = TimelineBlockTag.Process;
    public string Markdown { get; set; } = string.Empty;
    public string Preview { get; set; } = string.Empty;
    public bool Truncated { get; set; }

    /// <summary>逐工具成败位：仅 tool_result 行透出；null=未知（老数据），与 false 严格区分。</summary>
    public bool? Success { get; set; }
    public string? ArgsJson { get; set; }
    public string? ResultText { get; set; }
    public string? ResultRef { get; set; }
}

/// <summary>标签变更事件载荷：乐观镜像收敛到后端终裁的桥梁。</summary>
public sealed class TimelineTagUpdated
{
    public string BlockId { get; set; } = string.Empty;
    public string Tag { get; set; } = TimelineBlockTag.Process;
    public string Reason { get; set; } = TimelineTagReason.Demote;
}

/// <summary>工具结果兼容查：按 turn + call 定位，主路径优先块主键点查。</summary>
public sealed class TimelineToolResult
{
    public string ArgsJson { get; set; } = string.Empty;
    public string ResultText { get; set; } = string.Empty;
    public string? FunctionName { get; set; }
    public string? ResultRef { get; set; }

    /// <summary>逐工具成败位：null=未知（老数据），与 false 严格区分。</summary>
    public bool? Success { get; set; }
}

/// <summary>批量块内容响应：成功项 + 缺失占位。</summary>
public sealed class TimelineBlockContentsResponse
{
    public Dictionary<string, TimelineBlockContent> Items { get; set; } =
        new(StringComparer.Ordinal);
    public List<string> Missing { get; set; } = new();
}
