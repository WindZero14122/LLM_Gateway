namespace LLMGateway.Server;

internal enum RaceStreamTerminalKind
{
    None,
    Completed,
    Incomplete,
    Failed
}

internal interface IRaceStreamDeliveryFeature
{
    bool OutputStarted { get; }
    RaceStreamTerminalKind DeliveredTerminal { get; }

    Task FailAsync(string code, string message, CancellationToken cancellationToken);
}
