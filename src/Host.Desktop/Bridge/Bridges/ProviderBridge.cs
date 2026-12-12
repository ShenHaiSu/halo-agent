using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using CefSharp;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;
using HaloAgent.Tools;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Services;

namespace Host.Desktop.Bridge;

/// <summary>need21-B02: Provider 配置。</summary>
public sealed partial class HostBridgeFacade
{
    private ProviderExportService? _providerExportService;
    private ProviderImportService? _providerImportService;

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>> GetProvidersConfig()
    {
        try
        {
            var doc = _providerConfigService.GetProvidersConfigForClient();
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Success(doc)
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetProvidersConfig failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "PROVIDERS_GET_ERROR",
                    ex.Message
                )
            );
        }
    }

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>> SaveProvidersConfig(
        string configJson
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(configJson))
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                        "PROVIDERS_SAVE_INVALID",
                        "Provider 配置参数不能为空"
                    )
                );
            }

            var incoming = JsonSerializer.Deserialize<ProvidersConfigDocument>(
                configJson,
                HaloJsonOptions.IndentedCamelCase
            );
            if (incoming == null)
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                        "PROVIDERS_SAVE_INVALID",
                        "Provider 配置 JSON 解析失败"
                    )
                );
            }

            var saved = _providerConfigService.SaveProvidersConfig(incoming);
            JsEventDispatcher.Publish("config:providers-changed", saved);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Success(
                    saved,
                    "大模型服务商与模型配置已安全加密落盘"
                )
            );
        }
        catch (ProviderConfigValidationException vex)
        {
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "PROVIDER_VALIDATION",
                    $"字段 [{vex.Field}]：{vex.Message}"
                )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SaveProvidersConfig failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "PROVIDERS_SAVE_ERROR",
                    ex.Message
                )
            );
        }
    }

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>> UpsertProvider(
        string providerJson
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(providerJson))
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                        "PROVIDER_UPSERT_INVALID",
                        "Provider 参数不能为空"
                    )
                );
            }

            var provider = JsonSerializer.Deserialize<ProviderConfig>(
                providerJson,
                HaloJsonOptions.IndentedCamelCase
            );
            if (provider == null)
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                        "PROVIDER_UPSERT_INVALID",
                        "Provider JSON 解析失败"
                    )
                );
            }

            var saved = _providerConfigService.UpsertProvider(provider);
            JsEventDispatcher.Publish("config:providers-changed", saved);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Success(
                    saved,
                    $"服务商 [{provider.Name}] 已保存"
                )
            );
        }
        catch (ProviderConfigValidationException vex)
        {
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "PROVIDER_VALIDATION",
                    $"字段 [{vex.Field}]：{vex.Message}"
                )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("UpsertProvider failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "PROVIDER_UPSERT_ERROR",
                    ex.Message
                )
            );
        }
    }

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>> DeleteProvider(
        string providerId
    )
    {
        try
        {
            var saved = _providerConfigService.DeleteProvider(providerId);
            try
            {
                if (_modelCatalogIgnoreStore != null)
                {
                    _modelCatalogIgnoreStore.RemoveProvider(providerId);
                }
                else if (_storageManager != null)
                {
                    var ignoreStore = new Infrastructure.Config.ModelCatalogIgnoreStore(
                        _storageManager
                    );
                    ignoreStore.RemoveProvider(providerId);
                }
            }
            catch (Exception ex)
            {
                HaloLogger.App.Warn($"DeleteProvider 清理模型忽视表失败：{ex.Message}");
            }
            JsEventDispatcher.Publish("config:providers-changed", saved);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Success(
                    saved,
                    "服务商已删除"
                )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"DeleteProvider failed for '{providerId}'", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "PROVIDER_DELETE_ERROR",
                    ex.Message
                )
            );
        }
    }

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>> SetActiveModel(
        string providerId,
        string modelId
    )
    {
        try
        {
            var saved = _providerConfigService.SetActiveModel(providerId, modelId);
            JsEventDispatcher.Publish("config:providers-changed", saved);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Success(
                    saved,
                    $"已切换至模型 {modelId}"
                )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SetActiveModel failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "ACTIVE_MODEL_ERROR",
                    ex.Message
                )
            );
        }
    }

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProviderEndpointPreviewDto>> PreviewProviderResolution(
        string providerJson,
        string? modelId = null,
        string? sessionId = null,
        string? workspacePath = null
    )
    {
        try
        {
            var provider = JsonSerializer.Deserialize<ProviderConfig>(
                providerJson,
                HaloJsonOptions.IndentedCamelCase
            );
            if (provider == null)
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<ProviderEndpointPreviewDto>.Fail(
                        "PREVIEW_INVALID",
                        "Provider JSON 解析失败"
                    )
                );
            }

            var preview = _providerConfigService.PreviewProviderEndpointsAndHeaders(
                provider,
                modelId,
                sessionId,
                workspacePath
            );
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProviderEndpointPreviewDto>.Success(
                    preview
                )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("PreviewProviderResolution failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<ProviderEndpointPreviewDto>.Fail(
                    "PREVIEW_ERROR",
                    ex.Message
                )
            );
        }
    }

    /// <summary>
    /// 前端发起会话流式请求：
    /// 后台启动 IAsyncEnumerable 管道消费并将事件转换为 SessionStreamEventDto 通过 JsEventDispatcher 推送至前端。
    /// </summary>

    /// <summary>
    /// 导出服务商配置为单文件（不含任何密钥）。弹出原生保存对话框，取消返回 EXPORT_CANCELLED。
    /// </summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<string>> ExportProviders(
        string password
    )
    {
        try
        {
            var service = _providerExportService ??= new ProviderExportService(
                _providerConfigService,
                UsageMetricsServiceInternal,
                _storageManager
            );

            string? chosen = await InvokeOnUiThreadAsync(
                    () =>
                        PromptSavePath(service.DefaultExportDirectory, service.DefaultExportPath())
                )
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(chosen))
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<string>.Fail(
                    "EXPORT_CANCELLED",
                    "已取消导出"
                );
            }

            string path = await service
                .ExportAsync(password ?? string.Empty, chosen)
                .ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<string>.Success(path, "导出完成");
        }
        catch (OperationCanceledException)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<string>.Fail(
                "EXPORT_CANCELLED",
                "已取消导出"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ExportProviders failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<string>.Fail(
                "EXPORT_FAILED",
                ex.Message
            );
        }
    }

    private static string? PromptSavePath(string initialDirectory, string defaultPath)
    {
        using var dialog = new SaveFileDialog
        {
            Title = "导出服务商配置",
            Filter = "配置迁移文件 (*.haloexport)|*.haloexport",
            DefaultExt = "haloexport",
            AddExtension = true,
            FileName = Path.GetFileName(defaultPath),
            InitialDirectory = Directory.Exists(initialDirectory) ? initialDirectory : null
        };
        return dialog.ShowDialog() == DialogResult.OK ? dialog.FileName : null;
    }

    /// <summary>
    /// 解密导出文件并生成导入清单（含 manifestToken）。文件不存在或口令错误按错误码返回。
    /// </summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<ImportManifest>> DecodeExportFile(
        string filePath,
        string password
    )
    {
        try
        {
            var service = ResolveImportService();
            ImportManifest manifest = await service
                .DecodeAsync(filePath, password)
                .ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<ImportManifest>.Success(
                manifest,
                "解密完成"
            );
        }
        catch (ImportManifestException ex)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<ImportManifest>.Fail(
                ex.Code,
                ex.Message
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("DecodeExportFile failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<ImportManifest>.Fail(
                "EXPORT_FAILED",
                ex.Message
            );
        }
    }

    /// <summary>
    /// 按清单令牌应用导入：按 baseUrl 去重复写 Provider 并合并用量历史。
    /// 成功后由 SaveProvidersConfig 链路发布 config:providers-changed。
    /// </summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>> ApplyImport(
        string requestJson
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(requestJson))
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "IMPORT_APPLY_FAILED",
                    "导入请求不能为空"
                );
            }

            var request = JsonSerializer.Deserialize<ApplyImportRequest>(
                requestJson,
                HaloJsonOptions.CompactCamelCase
            );
            if (request == null)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                    "IMPORT_APPLY_FAILED",
                    "导入请求解析失败"
                );
            }

            var service = ResolveImportService();
            int usageSkipped = 0;
            ProvidersConfigDocument saved = await Task.Run(
                    () => service.ApplyAsync(request, out usageSkipped),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            JsEventDispatcher.Publish("config:providers-changed", saved);
            string message =
                usageSkipped > 0 ? $"导入完成，用量 {usageSkipped} 行因 Provider 未导入被跳过" : "导入完成";
            return HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Success(
                saved,
                message
            );
        }
        catch (ImportManifestException ex)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                ex.Code,
                ex.Message
            );
        }
        catch (ProviderConfigValidationException vex)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                "PROVIDER_VALIDATION",
                $"字段 [{vex.Field}]：{vex.Message}"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ApplyImport failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<ProvidersConfigDocument>.Fail(
                "IMPORT_APPLY_FAILED",
                ex.Message
            );
        }
    }

    private ProviderImportService ResolveImportService() =>
        _providerImportService ??= new ProviderImportService(
            _providerConfigService,
            UsageMetricsServiceInternal
        );

    /// <summary>
    /// 弹出原生文件对话框选择导出文件（仅返回路径，文件内容由后端读取）。
    /// </summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<string?>> SelectExportFileDialog(
        string? initialPath = null
    )
    {
        try
        {
            string? selected = await InvokeOnUiThreadAsync<string?>(() =>
                {
                    using var dialog = new OpenFileDialog
                    {
                        Title = "选择配置迁移文件",
                        Filter = "配置迁移文件 (*.haloexport)|*.haloexport|所有文件 (*.*)|*.*",
                        DefaultExt = "haloexport",
                        CheckFileExists = true,
                        InitialDirectory =
                            !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
                                ? initialPath
                                : _storageManager.ExportsDirectory
                    };

                    var form = _mainForm;
                    var result = form != null ? dialog.ShowDialog(form) : dialog.ShowDialog();
                    return result == DialogResult.OK ? dialog.FileName : null;
                })
                .ConfigureAwait(false);

            return HaloAgent.Bridge.Contracts.BridgeResponse<string?>.Success(selected);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SelectExportFileDialog failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<string?>.Fail(
                "FILE_DIALOG_ERROR",
                ex.Message
            );
        }
    }
}
