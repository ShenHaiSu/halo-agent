using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services.Roleplay;

namespace Host.Desktop.Bridge;

/// <summary>角色扮演快照分支桥路由；其余空间会话方法由后续阶段独立实现。</summary>
public sealed partial class HostBridgeFacade
{
    public async Task<BridgeResponse<SpaceBranchResult>> BranchSpaceSession(
        BranchSpaceSessionRequest request
    )
    {
        try
        {
            var factory = new RoleplaySnapshotFactory(new RoleplayStorageRoot(_storageManager));
            RoleplaySnapshotOperationResult result = await Task.Run(
                    () => factory.CreateFromBranchAsync(request ?? new BranchSpaceSessionRequest())
                )
                .ConfigureAwait(false);
            if (result.Success && result.Branch != null)
            {
                return BridgeResponse<SpaceBranchResult>.Success(result.Branch);
            }
            return BridgeResponse<SpaceBranchResult>.Fail(
                result.ErrorCode ?? HaloErrorCodes.RoleplayBranchNoSnapshot,
                result.ErrorMessage ?? "分支失败"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("BranchSpaceSession failed", ex);
            return BridgeResponse<SpaceBranchResult>.Fail(
                HaloErrorCodes.Internal,
                "分支失败：" + ex.Message
            );
        }
    }

    /// <summary>导入角色卡：后端弹出原生文件选择器，读取并解析 PNG/JSON 角色卡，返回预览结果。</summary>
    public async Task<BridgeResponse<CardPreviewDto>> ImportRoleplayCard()
    {
        string? filePath = null;
        try
        {
            // CEF JS 桥调用运行在后台线程，弹原生 WinForms 对话框必须切回 UI 线程
            filePath = await InvokeOnUiThreadAsync(() =>
            {
                using var dialog = new OpenFileDialog
                {
                    Filter = "角色卡文件|*.png;*.json|PNG 图片|*.png|JSON 文件|*.json",
                    Title = "选择角色卡文件",
                    Multiselect = false,
                    CheckFileExists = true
                };
                return dialog.ShowDialog() == DialogResult.OK ? dialog.FileName : null;
            });
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ImportRoleplayCard picker failed", ex);
            return BridgeResponse<CardPreviewDto>.Fail("PICKER_FAILED", "文件选择器失败：" + ex.Message);
        }

        if (string.IsNullOrEmpty(filePath))
            return BridgeResponse<CardPreviewDto>.Fail("FILE_PICK_CANCELLED", "已取消选择");

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(filePath);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"ImportRoleplayCard read failed: {filePath}");
            HaloLogger.App.Error("ImportRoleplayCard read failed", ex);
            return BridgeResponse<CardPreviewDto>.Fail("READ_FAILED", "无法读取所选文件：" + ex.Message);
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        RoleCardParser.PreviewResult result;
        try
        {
            result =
                ext == ".png"
                    ? RoleCardParser.ParsePng(bytes, Path.GetFileName(filePath))
                    : RoleCardParser.ParseJson(
                        Encoding.UTF8.GetString(bytes),
                        Path.GetFileName(filePath)
                    );
        }
        catch (RoleCardParser.ParseError ex)
        {
            HaloLogger.App.Warn(
                $"ImportRoleplayCard parse failed: {filePath} -> {ex.Code}: {ex.Message}"
            );
            return BridgeResponse<CardPreviewDto>.Fail(ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"ImportRoleplayCard parse exception: {filePath}", ex);
            return BridgeResponse<CardPreviewDto>.Fail("PARSE_FAILED", "解析失败：" + ex.Message);
        }

        if (!result.Ok)
            return BridgeResponse<CardPreviewDto>.Fail(
                result.Code ?? "ROLECARD_BAD_FORMAT",
                result.Reason ?? "解析失败"
            );

        return BridgeResponse<CardPreviewDto>.Success(
            new CardPreviewDto
            {
                Ok = true,
                Name = result.Name,
                PersonalityFields = result.PersonalityFields is null
                    ? null
                    : new Dictionary<string, string>(result.PersonalityFields)
            }
        );
    }
}
