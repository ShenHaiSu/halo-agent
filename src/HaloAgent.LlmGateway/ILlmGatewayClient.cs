using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.LlmGateway.Adapters;
using HaloAgent.LlmGateway.Models;

namespace HaloAgent.LlmGateway;

public interface ILlmGatewayClient
{
    IAsyncEnumerable<UnifiedStreamEvent> StreamAsync(
        UnifiedLlmRequest request,
        CancellationToken ct = default
    );
}
