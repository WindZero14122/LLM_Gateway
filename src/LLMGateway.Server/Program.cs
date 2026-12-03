using LLMGateway.Server;
using LLMGateway.Server.Logging;

// Standalone gateway process. The desktop app hosts the same host in-process
// via GatewayHost.CreateHost, so this file only builds and runs the host.
try
{
    await GatewayHost.CreateHost().RunAsync();
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(GatewayLogPrivacy.FormatException(GatewayLogEvent.BackendStartupFailure, exception));
    return 1;
}
