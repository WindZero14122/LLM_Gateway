using LLMGateway.Server.Logging;

namespace LLMGateway.App;

internal static class UiAsyncEventGuard
{
    internal static void RunSafe(
        Action action,
        string component,
        Action<Exception>? showError = null)
    {
        try
        {
            action();
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            // Preserve cancellation as a normal completion.
        }
        catch (Exception exception)
        {
            ReportFailure(exception, component, showError);
        }
    }

    internal static async Task RunSafeAsync(
        Func<Task> action,
        string component,
        Action<Exception>? showError = null,
        Action<OperationCanceledException>? onCanceled = null)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            if (onCanceled is null) return;
            try
            {
                onCanceled(exception);
            }
            catch (Exception cancellationCallbackException)
            {
                App.WriteDiagnosticLog(
                    GatewayLogEvent.ApplicationFailure,
                    cancellationCallbackException,
                    component + ".cancellation");
            }
        }
        catch (Exception exception)
        {
            ReportFailure(exception, component, showError);
        }
    }

    private static void ReportFailure(Exception exception, string component, Action<Exception>? showError)
    {
        App.WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, component);
        if (showError is null) return;

        try
        {
            showError(exception);
        }
        catch (Exception notificationException)
        {
            App.WriteDiagnosticLog(
                GatewayLogEvent.ApplicationFailure,
                notificationException,
                component + ".notification");
        }
    }
}
