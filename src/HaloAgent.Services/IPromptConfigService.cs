using HaloAgent.Core.Models;

namespace HaloAgent.Services;

/// <summary>
/// 前置提示词配置消费端接口（D5：接口定义在消费方工程 HaloAgent.Services）。
/// 路径根 + 落盘 + 校验留守宿主 Host.Desktop.Infrastructure.Config.PromptConfigService；
/// Services 族只依赖本接口读写 Core 的 PromptConfigDocument，不引用宿主具体类型。
/// 宿主 PromptConfigService 声明实现本接口，public 方法签名逐项对齐，零逻辑改动。
/// </summary>
public interface IPromptConfigService
{
    void EnsureInitialized();

    PromptConfigDocument GetPromptConfigInternal();

    PromptConfigDocument SavePromptConfig(PromptConfigDocument incoming);

    PromptConfigDocument ResetPromptConfig(string? blockId);
}
