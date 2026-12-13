using System.Runtime.CompilerServices;
using HaloAgent.Tools;
using HaloAgent.Tools.BuiltIn;
using Host.Desktop.Tools.Adapters;

namespace HaloAgent.Tests;

/// <summary>
/// Stage 5.2/5.3：ViewImageTool 迁入 HaloAgent.Tools 后按 D5 不再内置宿主适配器默认实现。
/// 生产由组合根 ServiceRegistration.AddTools 显式注入；测试不经过组合根，
/// 故在测试程序集加载时注入同一宿主适配器，保持既有 view_image 用例语义零变化。
/// </summary>
internal static class ViewImageStoreTestInitializer
{
    [ModuleInitializer]
    internal static void InjectStore() =>
        ViewImageTool.Store = new HostImageAttachmentStoreAdapter();
}
