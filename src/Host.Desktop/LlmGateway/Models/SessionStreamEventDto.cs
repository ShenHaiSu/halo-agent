using HaloAgent.Core.Models;
using HaloAgent.LlmGateway.Models;

namespace Host.Desktop.LlmGateway.Models;

public sealed class SessionStreamEventDto
{
    public string SessionId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string? TextDelta { get; set; }
    public UnifiedToolCall? ToolCall { get; set; }
    public UnifiedTokenUsage? Usage { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int? HttpStatus { get; set; }
    public string? BlockId { get; set; }
    public long Seq { get; set; }
    public string? Tag { get; set; }

    public static SessionStreamEventDto FromUnifiedEvent(
        string sessionId,
        UnifiedStreamEvent evt
    ) =>
        new()
        {
            SessionId = sessionId,
            Kind = evt.Kind.ToString(),
            TextDelta = evt.TextDelta,
            ToolCall = evt.ToolCall,
            Usage = evt.Usage,
            ErrorCode = evt.ErrorCode,
            ErrorMessage = evt.ErrorMessage,
            HttpStatus = evt.HttpStatus,
            BlockId = evt.BlockId,
            Seq = evt.Sequence,
            Tag = evt.Tag
        };
}
