using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.LlmGateway.Adapters;

/// <summary>IGatewayLogDirectory 宿主适配器：LogsDirectory 由 StoragePathManager 提供。</summary>
public sealed class HostLogDirectoryAdapter : IGatewayLogDirectory
{
    private readonly StoragePathManager _storage;

    public HostLogDirectoryAdapter(StoragePathManager storage) => _storage = storage;

    public string LogsDirectory => _storage.LogsDirectory;
}
