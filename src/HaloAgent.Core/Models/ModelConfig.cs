using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaloAgent.Core.Models;

/// <summary>
/// 单个大模型参数配置
/// </summary>
public sealed class ModelConfig
{
    /// <summary>
    /// 模型调用标识，例如 "gpt-4o", "o3-mini", "deepseek-chat"
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 界面展示别名（可选，为空则显示 Id）
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 协议类型：Chat ("chat") 或 Resp ("resp")
    /// </summary>
    public LlmProtocolType Protocol { get; set; } = LlmProtocolType.Chat;

    /// <summary>
    /// 最大上下文窗口 Token 数（用于上下文预算与裁剪，默认 128,000）
    /// </summary>
    public int MaxContextTokens { get; set; } = 128000;

    /// <summary>
    /// 单次回复最大输出 Token 数（用于请求体 max_tokens / max_output_tokens，默认 4,096）
    /// </summary>
    public int MaxOutputTokens { get; set; } = 4096;

    /// <summary>
    /// 默认采样温度（可选，部分推理模型可留空）
    /// </summary>
    public double? Temperature { get; set; } = 0.2;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// need09-03：是否支持视觉输入（多模态看图）。默认 false（纯文本模型）。
    /// </summary>
    public bool SupportsVision { get; set; } = false;

    /// <summary>
    /// need09-03：每轮最多发送图片数。0 = 默认 <see cref="VisionDefaults.DefaultMaxImages"/>（注意：与 need08 的 0=无限不同，图片无限会撑爆上下文）。
    /// 合法值 0..16，超限拒绝 PROVIDER_VALIDATION。
    /// </summary>
    public int MaxImagesPerTurn { get; set; } = 4;

    /// <summary>
    /// need09-03：图片清晰度透传（chat image_url.detail）。auto|low|high，缺失/非法网关回退 high（不拒绝，原图 base64 直发不压缩）。
    /// </summary>
    public string? VisionDetail { get; set; } = "high";

    /// <summary>
    /// 历史是否携带思考链：true=assistant.ReasoningContent 随上下文发出（默认开；空则省略零抖动）。
    /// </summary>
    public bool IncludeReasoningInHistory { get; set; } = true;

    /// <summary>
    /// 正文通道思维链标签的转写模式：Auto=出现标签即转入思考链（默认，无标签零抖动）；
    /// Off=关闭转写（问题提供商回退到整段正文）；On=与 Auto 同一条实现路径，仅用于显式声明该模型会写标签。
    /// </summary>
    public ThinkTagMode ThinkTagMode { get; set; } = ThinkTagMode.Auto;

    public ModelConfig Clone()
    {
        return new ModelConfig
        {
            Id = Id,
            DisplayName = DisplayName,
            Protocol = Protocol,
            MaxContextTokens = MaxContextTokens,
            MaxOutputTokens = MaxOutputTokens,
            Temperature = Temperature,
            Enabled = Enabled,
            SupportsVision = SupportsVision,
            MaxImagesPerTurn = MaxImagesPerTurn,
            VisionDetail = VisionDetail,
            IncludeReasoningInHistory = IncludeReasoningInHistory,
            ThinkTagMode = ThinkTagMode
        };
    }
}
