using System.Net;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Infrastructure.Network;

namespace Host.Desktop.ModelCatalog.ModelsDev;

/// <summary>
/// models.dev 公网客户端（辅路）：GET https://models.dev/api.json?type=all。
/// 复用代理决策（HaloHttpClientFactory），但绝不带 Authorization Bearer 与用户自定义头；
/// 禁止调用 HeaderVariableResolver.ApplyCustomHeaders（公网端点，不外泄秘密头——Code Review 红线）。
/// 独立超时 8s + 独立配额 16MB（ModelsDevMaxBytes，不用主路 MaxBodyBytes）。
/// </summary>
public class ModelsDevClient
{
    public const string EndpointUrl = "https://models.dev/api.json?type=all";

    public const string UserAgent = "HaloAgent/1.0 (Win7-Win11; CefSharp109)";

    /// <summary>辅路独立配额 16MB（主路 2MB 不动）。</summary>
    public const int ModelsDevMaxBytes = 16 * 1024 * 1024;

    /// <summary>辅路独立超时 8s。</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private readonly HaloHttpClientFactory _httpClientFactory;

    public ModelsDevClient(HaloHttpClientFactory httpClientFactory)
    {
        _httpClientFactory =
            httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    }

    public sealed class FetchResult
    {
        public FetchResult(string body, string? etag, bool notModified)
        {
            Body = body;
            Etag = etag;
            NotModified = notModified;
        }

        public string Body { get; }

        public string? Etag { get; }

        public bool NotModified { get; }
    }

    /// <summary>
    /// 条件请求：etag 非空则带 If-None-Match；304 时 Body 为空且 NotModified=true。
    /// 任何网络/协议异常直接抛给 Cache 层降级（内部异常，不出桥）。
    /// virtual 供单测 Fake 注入（不触公网验证 TTL/ETag/降级语义）。
    /// </summary>
    public virtual async Task<FetchResult> GetAsync(
        ProviderConfig? provider,
        string? etag,
        CancellationToken ct = default
    )
    {
        using var client = _httpClientFactory.CreateClient(provider);
        client.Timeout = RequestTimeout;

        using var request = new HttpRequestMessage(HttpMethod.Get, EndpointUrl);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(etag))
        {
            // ETag 条件请求：命中则 304 零流量续期。
            request.Headers.IfNoneMatch.ParseAdd(etag.Trim());
        }

        // 红线：此处禁止 Authorization 与 ApplyCustomHeaders。

        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return new FetchResult(string.Empty, etag, notModified: true);
        }

        response.EnsureSuccessStatusCode();

        string? responseEtag = response.Headers.ETag?.ToString();
        string body = await ReadBodyWithQuotaAsync(response, ct).ConfigureAwait(false);
        return new FetchResult(body, responseEtag, notModified: false);
    }

    private static async Task<string> ReadBodyWithQuotaAsync(
        HttpResponseMessage response,
        CancellationToken ct
    )
    {
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        char[] buffer = new char[8192];
        var builder = new System.Text.StringBuilder();
        long totalBytes = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            totalBytes += System.Text.Encoding.UTF8.GetByteCount(buffer, 0, read);
            if (totalBytes > ModelsDevMaxBytes)
            {
                throw new ModelsDevUnavailableException(
                    $"models.dev 响应超限（>{ModelsDevMaxBytes} bytes），已截断丢弃"
                );
            }

            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }
}

/// <summary>models.dev 辅路内部异常（不出桥，由编排层记 Warn 降级）。</summary>
public sealed class ModelsDevUnavailableException : Exception
{
    public ModelsDevUnavailableException(string message)
        : base(message) { }

    public ModelsDevUnavailableException(string message, Exception inner)
        : base(message, inner) { }
}
