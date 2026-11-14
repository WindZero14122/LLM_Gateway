using LLMGateway.Server.Acp;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.App;

public partial class App
{
    internal AcpApiAdapter GetAcpApiAdapter()
        => (_gateway?.Services ?? throw new InvalidOperationException("网关未运行，请先启动网关服务。"))
            .GetRequiredService<AcpApiAdapter>();
}
