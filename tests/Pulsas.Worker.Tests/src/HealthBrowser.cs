using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Pulsas.Worker.Tests;

// xUnit serializes cases within the class. Each case keeps its own Gateway alive
// until both browsers have checked that case's database.
public class HealthBrowser : IAsyncLifetime
{
    private Process? runner;
    private Task<string>? errors;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task CheckAsync(
        string gateway,
        string panel,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        if (runner is null)
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Pulsas.slnx")))
            {
                root = root.Parent;
            }
            Assert.NotNull(root);
            runner = Process.Start(
                new ProcessStartInfo("node", "tests/health-browser.mjs")
                {
                    WorkingDirectory = Path.Combine(root.FullName, "projects/Web"),
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                }
            )!;
            errors = runner.StandardError.ReadToEndAsync();
        }
        string? result;
        try
        {
            var request = JsonSerializer.Serialize(
                new
                {
                    gateway,
                    panel,
                    id,
                }
            );
            await runner.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken);
            result = await runner.StandardOutput.ReadLineAsync(cancellationToken);
            if (result is null)
            {
                throw new IOException($"{panel}: {await errors!.WaitAsync(cancellationToken)}");
            }
        }
        catch
        {
            // An unread reply must never be attributed to the next panel.
            var interrupted = runner;
            runner = null;
            using (interrupted)
            {
                if (!interrupted.HasExited)
                {
                    interrupted.Kill(entireProcessTree: true);
                }
                await interrupted.WaitForExitAsync();
            }
            throw;
        }
        Assert.True(result == panel, $"{panel}: {result}");
    }

    public async Task DisposeAsync()
    {
        if (runner is null)
        {
            return;
        }
        using (runner)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try
            {
                runner.StandardInput.Close();
                await runner.WaitForExitAsync(timeout.Token);
                Assert.True(runner.ExitCode == 0, await errors!);
            }
            finally
            {
                if (!runner.HasExited)
                {
                    runner.Kill(entireProcessTree: true);
                    await runner.WaitForExitAsync();
                }
            }
        }
    }
}
