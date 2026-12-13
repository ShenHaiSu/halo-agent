using HaloAgent.Core.Models;

namespace HaloAgent.Services;

/// <summary>
/// 智能体行为配置消费端接口（D5：接口定义在消费方工程 HaloAgent.Services）。
/// 路径根 + 落盘 + 校验留守宿主 Host.Desktop.Infrastructure.Config.AgentConfigService；
/// Services 族只依赖本接口读写 Core 的 AgentConfigDocument，不引用宿主具体类型。
/// 宿主 AgentConfigService 声明实现本接口，public 方法签名逐项对齐，零逻辑改动。
/// </summary>
public interface IAgentConfigService
{
    void EnsureInitialized();

    AgentConfigDocument GetInternal();

    AgentConfigDocument SaveAgentConfig(AgentConfigDocument incoming);

    AgentConfigDocument ResetAgentConfig(string? field);
}
