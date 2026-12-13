using Host.Desktop.Plugins;

namespace Host.Desktop.Bridge;

/// <summary>插件生命周期操作结果（桥信封 data，直接映射 PluginOpResult）。</summary>
public sealed class PluginOpResultDto
{
    public bool Ok { get; set; }
    public string? Code { get; set; }
    public string? Message { get; set; }

    public static PluginOpResultDto From(PluginOpResult result) =>
        new()
        {
            Ok = result.Ok,
            Code = result.Code,
            Message = result.Message
        };
}
