using LLMGateway.Core.AgentProgress;

// No task labels, reporter capabilities, or child capabilities are accepted on argv.
if (!OperatingSystem.IsWindows() || args.Length != 1 || args[0] != "submit" || !Console.IsInputRedirected)
    return 2;

using var input = Console.OpenStandardInput();
var envelope = await AgentProgressPipeProtocol.ReadCliInputAsync(input, CancellationToken.None);
if (envelope is null) return 2;
var result = await AgentProgressPipeProtocol.SendAsync(envelope, CancellationToken.None);
Console.WriteLine(result);
return result switch
{
    AgentProgressResult.Applied or AgentProgressResult.Duplicate => 0,
    AgentProgressResult.Disabled or AgentProgressResult.Unavailable => 3,
    _ => 4
};
