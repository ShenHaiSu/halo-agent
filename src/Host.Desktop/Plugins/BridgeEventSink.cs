using HaloAgent.Bridge.Contracts;

namespace Host.Desktop.Plugins;

/// <summary>
/// 宿主侧事件网关实现：把插件状态变更经 BridgeEvents 静态网关发布。
/// 不直引 CEF 具体类（反向依赖清零）；发布失败由 BridgeEvents 内部吞掉，不回抛。
/// </summary>
public sealed class BridgeEventSink : IBridgeEventSink
{
    public void Publish(string eventType, object? payload) =>
        BridgeEvents.Publish(eventType, payload);
}
