using System.Collections.Concurrent;
using System.Text.Json;
using LLMGateway.Server.Logging;
using AppStub = LLMGateway.App.App;
using LLMGateway.App;

namespace LLMGateway.App
{
    internal static class App
    {
        private static readonly ConcurrentQueue<string> DiagnosticEntries = new();

        internal static void WriteDiagnosticLog(GatewayLogEvent kind, Exception? exception, string? component = null)
            => DiagnosticEntries.Enqueue(GatewayLogPrivacy.FormatException(kind, exception, component));

        internal static string[] ReadDiagnosticEntries() => DiagnosticEntries.ToArray();

        internal static void ClearDiagnosticEntries()
        {
            while (DiagnosticEntries.TryDequeue(out _))
            {
            }
        }
    }
}

namespace LLMGateway.Tests
{
    public sealed class UiAsyncEventGuardTests
    {
        [Fact]
        public async Task Successful_actions_run_without_logging()
        {
            AppStub.ClearDiagnosticEntries();
            var syncInvoked = false;
            var asyncInvoked = false;

            UiAsyncEventGuard.RunSafe(() => syncInvoked = true, "UiAsyncEventGuardTests.SyncSuccess");
            await UiAsyncEventGuard.RunSafeAsync(() =>
            {
                asyncInvoked = true;
                return Task.CompletedTask;
            }, "UiAsyncEventGuardTests.AsyncSuccess");

            Assert.True(syncInvoked);
            Assert.True(asyncInvoked);
            Assert.Empty(AppStub.ReadDiagnosticEntries());
        }

        [Fact]
        public async Task Requested_cancellation_is_silent()
        {
            AppStub.ClearDiagnosticEntries();
            var showErrorCalled = false;
            var cancellationToken = new CancellationToken(canceled: true);

            await UiAsyncEventGuard.RunSafeAsync(
                () => Task.FromException(new OperationCanceledException(cancellationToken)),
                "UiAsyncEventGuardTests.CanceledAction",
                _ => showErrorCalled = true);

            Assert.False(showErrorCalled);
            Assert.Empty(AppStub.ReadDiagnosticEntries());
        }

        [Fact]
        public async Task Regular_exception_is_logged_and_shown()
        {
            AppStub.ClearDiagnosticEntries();
            var failure = new InvalidOperationException("synthetic failure");

            Exception? shownException = null;
            await UiAsyncEventGuard.RunSafeAsync(
                () => Task.FromException(failure),
                "UiAsyncEventGuardTests.RegularFailure",
                exception => shownException = exception);

            Assert.Same(failure, shownException);
            AssertDiagnosticEntry(
                Assert.Single(AppStub.ReadDiagnosticEntries()),
                "UiAsyncEventGuardTests.RegularFailure",
                nameof(InvalidOperationException));
        }

        [Fact]
        public async Task Non_canceled_operation_canceled_exception_is_logged_and_shown()
        {
            AppStub.ClearDiagnosticEntries();
            var failure = new OperationCanceledException(new CancellationToken(canceled: false));

            Exception? shownException = null;
            await UiAsyncEventGuard.RunSafeAsync(
                () => Task.FromException(failure),
                "UiAsyncEventGuardTests.UncanceledOperationCanceled",
                exception => shownException = exception);

            Assert.Same(failure, shownException);
            AssertDiagnosticEntry(
                Assert.Single(AppStub.ReadDiagnosticEntries()),
                "UiAsyncEventGuardTests.UncanceledOperationCanceled",
                nameof(OperationCanceledException));
        }

        [Fact]
        public async Task Exception_from_show_error_does_not_escape()
        {
            AppStub.ClearDiagnosticEntries();
            var actionFailure = new InvalidOperationException("synthetic action failure");
            var guardedTask = UiAsyncEventGuard.RunSafeAsync(
                () => Task.FromException(actionFailure),
                "UiAsyncEventGuardTests.ShowErrorFailure",
                _ => throw new ArgumentException("synthetic notification failure"));

            await guardedTask;

            var entries = AppStub.ReadDiagnosticEntries();
            Assert.Equal(2, entries.Length);
            AssertDiagnosticEntry(entries[0], "UiAsyncEventGuardTests.ShowErrorFailure", nameof(InvalidOperationException));
            AssertDiagnosticEntry(entries[1], "UiAsyncEventGuardTests.ShowErrorFailure.notification", nameof(ArgumentException));
        }

        [Fact]
        public void Format_exception_filters_invalid_component_values()
        {
            using var valid = JsonDocument.Parse(GatewayLogPrivacy.FormatException(
                GatewayLogEvent.ApplicationFailure,
                new InvalidOperationException(),
                "UiAsyncEventGuardTests.Valid_component.1"));
            using var maximumLength = JsonDocument.Parse(GatewayLogPrivacy.FormatException(
                GatewayLogEvent.ApplicationFailure,
                new InvalidOperationException(),
                new string('A', 96)));
            using var invalidCharacter = JsonDocument.Parse(GatewayLogPrivacy.FormatException(
                GatewayLogEvent.ApplicationFailure,
                new InvalidOperationException(),
                "UiAsyncEventGuardTests.Invalid/component"));
            using var excessiveLength = JsonDocument.Parse(GatewayLogPrivacy.FormatException(
                GatewayLogEvent.ApplicationFailure,
                new InvalidOperationException(),
                new string('A', 97)));

            Assert.Equal("UiAsyncEventGuardTests.Valid_component.1", valid.RootElement.GetProperty("component").GetString());
            Assert.Equal(new string('A', 96), maximumLength.RootElement.GetProperty("component").GetString());
            Assert.False(invalidCharacter.RootElement.TryGetProperty("component", out _));
            Assert.False(excessiveLength.RootElement.TryGetProperty("component", out _));
        }

        private static void AssertDiagnosticEntry(string json, string component, string exceptionType)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            Assert.Equal("application_failure", root.GetProperty("event").GetString());
            Assert.Equal(component, root.GetProperty("component").GetString());
            Assert.Equal(exceptionType, root.GetProperty("exceptionType").GetString());
        }
    }
}
