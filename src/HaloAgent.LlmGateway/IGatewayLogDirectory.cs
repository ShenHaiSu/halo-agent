namespace HaloAgent.LlmGateway;

/// <summary>审计日志目录抽象。宿主由 StoragePathManager.LogsDirectory 实现。</summary>
public interface IGatewayLogDirectory
{
    string LogsDirectory { get; }
}
