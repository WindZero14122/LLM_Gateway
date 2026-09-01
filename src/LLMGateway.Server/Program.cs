using LLMGateway.Server;

// Standalone gateway process. The desktop app hosts the same host in-process
// via GatewayHost.CreateHost, so this file only builds and runs the host.
GatewayHost.CreateHost().Run();
