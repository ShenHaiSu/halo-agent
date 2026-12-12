using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CefSharp;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.LlmGateway;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;
using HaloAgent.Tools;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.LlmGateway.Models;
using Host.Desktop.Services;

namespace Host.Desktop.Bridge;

/// <summary>D5 配套：网关侧 UnifiedLlmRequest.Provider 为 IProviderConfig 接口，宿主反序列化时具体化为 ProviderConfig。</summary>
internal sealed class ProviderConfigInterfaceConverter : JsonConverter<IProviderConfig>
{
    public override IProviderConfig? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    ) => JsonSerializer.Deserialize<ProviderConfig>(ref reader, options);

    public override void Write(
        Utf8JsonWriter writer,
        IProviderConfig value,
        JsonSerializerOptions options
    ) => JsonSerializer.Serialize(writer, value, value.GetType(), options);
}

/// <summary>need21-B02: 会话跑轮。</summary>
public sealed partial class HostBridgeFacade
{
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<string>> StartSessionRun(
        string requestJson
    )
    {
        IDisposable? workspaceLease = null;
        bool workspaceLeaseHandedOff = false;
        try
        {
            // Provider 已接口化（D5）：反序列化时在宿主侧具体化为 ProviderConfig，网关侧仍只认 IProviderConfig。
            var deserializeOptions = new JsonSerializerOptions(HaloJsonOptions.IndentedCamelCase);
            deserializeOptions.Converters.Add(new ProviderConfigInterfaceConverter());
            var req = JsonSerializer.Deserialize<UnifiedLlmRequest>(
                requestJson,
                deserializeOptions
            );
            if (req == null)
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<string>.Fail(
                        "INVALID_REQUEST",
                        "请求 JSON 无法反序列化"
                    )
                );
            }

            string sessionId = !string.IsNullOrWhiteSpace(req.HeaderContext?.SessionId)
                ? req.HeaderContext.SessionId
                : req.RequestId;

            string workspaceId = req.HeaderContext?.WorkspaceId ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(workspaceId))
            {
                workspaceLease = _workspaceSessionService.TryAcquireWorkspaceSharedLease(
                    workspaceId.Trim()
                );
                if (workspaceLease == null)
                {
                    return Task.FromResult(
                        HaloAgent.Bridge.Contracts.BridgeResponse<string>.Fail(
                            "WORKSPACE_BUSY",
                            "工作区正在执行会话删除，请稍后重试"
                        )
                    );
                }
            }
            SessionOperationLease? operationLease = null;
            if (
                !_sessionOperations.TryAcquire(
                    workspaceId,
                    sessionId,
                    SessionOperationKind.Agent,
                    out operationLease
                )
            )
            {
                string conflictCode =
                    _sessionOperations.TryGetHolderKind(workspaceId, sessionId, out var holder)
                    && holder == SessionOperationKind.History
                        ? "HISTORY_OPERATION_IN_PROGRESS"
                        : "SESSION_BUSY";
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<string>.Fail(
                        conflictCode,
                        conflictCode == "HISTORY_OPERATION_IN_PROGRESS"
                            ? "当前会话正在执行历史操作，请稍后重试"
                            : "当前会话已有生成任务，请稍后重试"
                    )
                );
            }

            var cts = new CancellationTokenSource();
            _activeSessionTokens[sessionId] = cts;

            // 在独立后台线程运行流式消费，不阻塞 Bridge 响应
            // need12-P1：直连会话同样落袋（source=session；无 workspaceId，WorkspaceId 置空）。
            var usageRows = new List<PendingUsageRow>();
            UnifiedTokenUsage? sessionUsage = null;
            string sessionStatus = "ok";
            string sessionRequestId = req.RequestId ?? Guid.NewGuid().ToString("N");
            var sessionTextAcc = new System.Text.StringBuilder();
            var sessionReasonAcc = new System.Text.StringBuilder();
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await foreach (
                            var evt in _llmGatewayClient
                                .StreamAsync(req, cts.Token)
                                .ConfigureAwait(false)
                        )
                        {
                            var dto = SessionStreamEventDto.FromUnifiedEvent(sessionId, evt);
                            JsEventDispatcher.Publish("llm:stream-event", dto);

                            if (
                                evt.Kind == UnifiedStreamEventKind.TextDelta
                                && !string.IsNullOrEmpty(evt.TextDelta)
                            )
                                sessionTextAcc.Append(evt.TextDelta);
                            else if (
                                evt.Kind == UnifiedStreamEventKind.ReasoningDelta
                                && !string.IsNullOrEmpty(evt.TextDelta)
                            )
                                sessionReasonAcc.Append(evt.TextDelta);
                            else if (
                                evt.Kind == UnifiedStreamEventKind.UsageUpdated
                                && evt.Usage != null
                            )
                                sessionUsage = evt.Usage;
                            else if (evt.Kind == UnifiedStreamEventKind.StreamCancelled)
                                sessionStatus = "cancelled";
                            else if (evt.Kind == UnifiedStreamEventKind.StreamError)
                                sessionStatus = "error";

                            if (
                                evt.Kind == UnifiedStreamEventKind.StreamCompleted
                                || evt.Kind == UnifiedStreamEventKind.StreamCancelled
                                || evt.Kind == UnifiedStreamEventKind.StreamError
                            )
                            {
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        sessionStatus = "cancelled";
                        var cancelDto = new SessionStreamEventDto
                        {
                            SessionId = sessionId,
                            Kind = nameof(UnifiedStreamEventKind.StreamCancelled)
                        };
                        JsEventDispatcher.Publish("llm:stream-event", cancelDto);
                    }
                    catch (Exception ex)
                    {
                        sessionStatus = "error";
                        HaloLogger.App.Error($"[HostBridge] Session {sessionId} 流式推送异常", ex);
                        var errDto = new SessionStreamEventDto
                        {
                            SessionId = sessionId,
                            Kind = nameof(UnifiedStreamEventKind.StreamError),
                            ErrorCode = "STREAM_EXECUTION_EXCEPTION",
                            ErrorMessage = ex.Message
                        };
                        JsEventDispatcher.Publish("llm:stream-event", errDto);
                    }
                    finally
                    {
                        try
                        {
                            // need12-P2：有实测用实测，无实测用估算（input 全量 + 已产出文本）。
                            UsageRecorder.CollectAuto(
                                usageRows,
                                req.Provider,
                                req.Model,
                                sessionUsage,
                                UsageRecorder.EstimateInput(req.Messages, req.SystemInstructions),
                                UsageRecorder.EstimateOutput(sessionTextAcc, sessionReasonAcc),
                                sessionStatus,
                                sessionRequestId,
                                sessionId,
                                string.Empty,
                                UsageRecorder.SourceSession
                            );
                            UsageRecorder.Flush(
                                UsageMetricsServiceInternal,
                                usageRows,
                                sessionId,
                                string.Empty
                            );
                        }
                        catch
                        { /* 用量落袋永不影响会话清理 */
                        }
                        _activeSessionTokens.TryRemove(sessionId, out _);
                        cts.Dispose();
                        operationLease?.Dispose();
                        workspaceLease?.Dispose();
                    }
                },
                CancellationToken.None
            );
            workspaceLeaseHandedOff = true;

            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<string>.Success(sessionId, "流式请求已启动")
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("StartSessionRun failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<string>.Fail(
                    "SESSION_START_ERROR",
                    ex.Message
                )
            );
        }
        finally
        {
            if (!workspaceLeaseHandedOff)
                workspaceLease?.Dispose();
        }
    }

    /// <summary>
    /// 取消正在运行的会话流式请求：立即触发关联的 CancellationTokenSource.Cancel()，并在 100ms 内切断网络连接。
    /// </summary>
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> CancelSessionRun(string sessionId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                        "INVALID_SESSION_ID",
                        "会话 ID 不能为空"
                    )
                );
            }

            if (_activeSessionTokens.TryRemove(sessionId, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
                HaloLogger.App.Info($"[HostBridge] 已成功请求取消 Session {sessionId} 的生成");
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true, "已发送取消指令")
                );
            }

            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(false, "没有正在运行的会话任务")
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"CancelSessionRun failed for '{sessionId}'", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail("CANCEL_ERROR", ex.Message)
            );
        }
    }

    /// <summary>
    /// Stage 06 Agent ReAct 编排入口：后台 Task 运行 AgentOrchestrator，不阻塞 CEF 线程；
    /// 每 session 一个 CancellationTokenSource（复用 _activeSessionTokens，key 为 sessionId）。
    /// </summary>
}
