using System.Diagnostics;
using System.Text;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarConPtySessionNativeFixtureTests
{
    [Fact]
    public async Task DisposeAbortsAWaitingChildWithoutBlockingAndCompletesOutput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string commandProcessor = Path.Combine(systemDirectory, "cmd.exe");
        Assert.True(File.Exists(commandProcessor), $"Windows command processor is missing: {commandProcessor}");

        using var session = SidebarConPtySession.Start(
            commandProcessor,
            "/d /q /c \"echo FIXTURE_WAITING&set /p line=&exit /b 23\"",
            systemDirectory,
            columns: 100,
            rows: 30);
        using var outputBytes = new MemoryStream();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task outputReader = Task.Run(async () =>
        {
            await foreach (byte[] chunk in session.Output.ReadAllAsync())
            {
                lock (outputBytes)
                {
                    outputBytes.Write(chunk);
                    if (Encoding.ASCII.GetString(outputBytes.GetBuffer(), 0, checked((int)outputBytes.Length)).Contains("FIXTURE_WAITING", StringComparison.Ordinal))
                    {
                        waiting.TrySetResult();
                    }
                }
            }
        });

        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var stopwatch = Stopwatch.StartNew();
            session.Dispose();
            stopwatch.Stop();

            _ = await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await outputReader.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
            Assert.True(session.Output.Completion.IsCompleted);
        }
        finally
        {
            session.Dispose();
            try
            {
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
            }

            try
            {
                await outputReader.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task NativeConPtyCapturesChildOutputAndCompletesAtEof()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string commandProcessor = Path.Combine(systemDirectory, "cmd.exe");
        Assert.True(File.Exists(commandProcessor), $"Windows command processor is missing: {commandProcessor}");

        using var session = SidebarConPtySession.Start(
            commandProcessor,
            "/d /q /c \"echo FIXTURE_OUTPUT&exit /b 23\"",
            systemDirectory,
            columns: 100,
            rows: 30);
        using var outputBytes = new MemoryStream();
        Task outputReader = Task.Run(async () =>
        {
            await foreach (byte[] chunk in session.Output.ReadAllAsync())
            {
                lock (outputBytes)
                {
                    outputBytes.Write(chunk);
                }
            }
        });

        try
        {
            int exitCode = await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await outputReader.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(23, exitCode);
            lock (outputBytes)
            {
                string output = new UTF8Encoding(false, true).GetString(outputBytes.ToArray());
                Assert.Contains("FIXTURE_OUTPUT", output, StringComparison.Ordinal);
            }
        }
        finally
        {
            session.Dispose();
            try
            {
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
            }

            try
            {
                await outputReader.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task NativeConPtyTransfersInputAndOutputAndCompletesAtEof()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string commandProcessor = Path.Combine(systemDirectory, "cmd.exe");
        Assert.True(File.Exists(commandProcessor), $"Windows command processor is missing: {commandProcessor}");

        string arguments = "/d /q /v:on /c \"chcp 65001>nul&echo FIXTURE_READY&set /p line=&echo FIXTURE_ECHO:!line!&exit /b 23\"";
        using var session = SidebarConPtySession.Start(commandProcessor, arguments, systemDirectory, columns: 100, rows: 30);
        using var outputBytes = new MemoryStream();
        Task outputReader = Task.Run(async () =>
        {
            await foreach (byte[] chunk in session.Output.ReadAllAsync())
            {
                lock (outputBytes)
                {
                    outputBytes.Write(chunk);
                }
            }
        });

        try
        {
            Assert.True(session.TryWriteInput("fixture"));
            Assert.True(session.TryWriteInput(" "));
            Assert.True(session.TryWriteInput("roundtrip-测试"));
            Assert.True(session.TryWriteInput("\r"));
            Assert.True(session.TryWriteInput("\n"));

            int exitCode = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            await outputReader.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(23, exitCode);
            string output;
            lock (outputBytes)
            {
                output = new UTF8Encoding(false, true).GetString(outputBytes.ToArray());
            }

            Assert.Contains("FIXTURE_ECHO:fixture roundtrip-测试", output, StringComparison.Ordinal);
            Assert.True(session.Output.Completion.IsCompleted);
        }
        finally
        {
            session.Dispose();
            try
            {
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
            }

            try
            {
                await outputReader.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }

        }
    }
}
