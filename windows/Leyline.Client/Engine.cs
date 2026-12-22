// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Diagnostics;

namespace Leyline.Client;

/// <summary>Starts and stops the daemon through <c>ley daemon</c>, which already knows where it lives,
/// how to detach it and how to ask it to go (docs/design/windows.md, "Stopping the daemon").</summary>
public sealed class Engine(string? leyPath = null)
{
    private static string ExeName => OperatingSystem.IsWindows() ? "ley.exe" : "ley";

    /// <summary>The <c>ley</c> named, <c>LEYLINE_LEY</c>'s, the one beside this program, or null for PATH's.</summary>
    private string Ley { get; } = leyPath
        ?? Environment.GetEnvironmentVariable("LEYLINE_LEY")
        ?? (File.Exists(Path.Combine(AppContext.BaseDirectory, ExeName))
            ? Path.Combine(AppContext.BaseDirectory, ExeName)
            : ExeName);

    public Task StartAsync(string socket, CancellationToken cancel = default) => RunAsync(socket, "start", cancel);

    public Task StopAsync(string socket, CancellationToken cancel = default) => RunAsync(socket, "stop", cancel);

    private async Task RunAsync(string socket, string verb, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(Ley, ["daemon", verb])
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["LEYLINE_SOCKET"] = socket, ["NO_COLOR"] = "1" },
        };
        try
        {
            using var process = Process.Start(start)!;
            var said = process.StandardError.ReadToEndAsync(cancel);
            _ = process.StandardOutput.ReadToEndAsync(cancel);
            await process.WaitForExitAsync(cancel).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new LeylineException("ENGINE", $"The engine did not {verb}: {(await said.ConfigureAwait(false)).Trim()}");
            }
        }
        catch (Win32Exception e)
        {
            throw new LeylineException("ENGINE", $"Cannot run {Ley}: {e.Message}. Put ley beside Leyline or on PATH", "", e);
        }
    }
}
