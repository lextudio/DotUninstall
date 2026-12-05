using System.Diagnostics;
using System.Text;

namespace DotNetUninstall.Core.Providers;

/// <summary>A single command line to execute, expressed as a program plus separate arguments.</summary>
/// <param name="ExecutablePath">Absolute path to the executable. Never a shell command line.</param>
/// <param name="Arguments">Arguments passed verbatim via <c>ArgumentList</c>.</param>
/// <param name="WorkingDirectory">
/// Directory the child process starts in. Always set this explicitly for tools that infer
/// configuration (such as a <c>global.json</c>) from the current directory.
/// </param>
/// <param name="Environment">
/// Environment variables to add or override for the child process only. Null means "only the
/// runner's defaults"; an empty dictionary means the same. Set a variable to null to remove it.
/// </param>
public sealed record CliInvocation(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string?>? Environment = null);

/// <summary>Raw outcome of a command line execution.</summary>
public sealed record CliResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

/// <summary>Executes external command-line tools.</summary>
public interface ICliRunner
{
    Task<CliResult> RunAsync(
        CliInvocation invocation,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Shared process plumbing for every CLI-backed installation source.
/// </summary>
/// <remarks>
/// Centralises the hazards that are easy to get wrong once per adapter:
/// <list type="bullet">
/// <item>Arguments are passed through <see cref="ProcessStartInfo.ArgumentList"/>, so paths with
/// spaces, quotes or Unicode survive untouched and no shell parsing is involved.</item>
/// <item>Standard output and error are drained <b>concurrently</b>; reading one to completion first
/// deadlocks as soon as the child fills the other pipe.</item>
/// <item>Standard input is closed, so a tool that decides to prompt cannot hang the UI forever.</item>
/// <item>A timeout or cancellation kills the process tree and is reported as data.</item>
/// <item>Captured output is capped in size and stripped of terminal control sequences before it can
/// reach a log or the UI.</item>
/// </list>
/// </remarks>
public sealed class CliRunner : ICliRunner
{
    /// <summary>Maximum characters retained per stream.</summary>
    public const int MaxCapturedCharacters = 1_000_000;

    /// <summary>
    /// Standard opt-out for .NET tooling telemetry.
    /// </summary>
    /// <remarks>
    /// The app drives .NET tooling on the user's behalf, so it must not relay usage data to a third
    /// party as a side effect of a background refresh. Applied only when the variable is absent from
    /// this process's environment, so a user who deliberately opted in keeps that choice.
    /// </remarks>
    public const string TelemetryOptOutVariable = "DOTNET_CLI_TELEMETRY_OPTOUT";

    public async Task<CliResult> RunAsync(
        CliInvocation invocation,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentException.ThrowIfNullOrWhiteSpace(invocation.ExecutablePath);

        var startInfo = new ProcessStartInfo
        {
            FileName = invocation.ExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };

        if (!string.IsNullOrWhiteSpace(invocation.WorkingDirectory))
        {
            startInfo.WorkingDirectory = invocation.WorkingDirectory;
        }

        foreach (var argument in invocation.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        ApplyEnvironment(startInfo, invocation.Environment);

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                return new CliResult(-1, string.Empty, "Failed to start the process.", TimedOut: false);
            }
        }
        catch (Exception ex)
        {
            return new CliResult(-1, string.Empty, ex.Message, TimedOut: false);
        }

        // A tool that decides to prompt must not be able to block on a pipe nobody writes to.
        TryCloseStandardInput(process);

        // Start draining both pipes before waiting, otherwise a full pipe deadlocks the child.
        var standardOutput = ReadCappedAsync(process.StandardOutput);
        var standardError = ReadCappedAsync(process.StandardError);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);

            if (cancellationToken.IsCancellationRequested)
            {
                await DrainAsync(standardOutput, standardError).ConfigureAwait(false);
                throw;
            }

            timedOut = true;
        }
        catch (Exception ex)
        {
            Kill(process);
            await DrainAsync(standardOutput, standardError).ConfigureAwait(false);
            return new CliResult(-1, string.Empty, ex.Message, TimedOut: false);
        }

        var (stdout, stderr) = await DrainAsync(standardOutput, standardError).ConfigureAwait(false);

        return new CliResult(
            timedOut ? -1 : process.ExitCode,
            Sanitize(stdout),
            Sanitize(stderr),
            timedOut);
    }

    /// <summary>
    /// Applies the runner's environment defaults, then the caller's overrides.
    /// </summary>
    private static void ApplyEnvironment(
        ProcessStartInfo startInfo,
        IReadOnlyDictionary<string, string?>? overrides)
    {
        // Opt out of telemetry unless the user already made an explicit choice in their own
        // environment: the app must not cause third-party usage data to be sent on their behalf.
        if (Environment.GetEnvironmentVariable(TelemetryOptOutVariable) is null)
        {
            startInfo.Environment[TelemetryOptOutVariable] = "1";
        }

        if (overrides is null)
        {
            return;
        }

        foreach (var (name, value) in overrides)
        {
            if (value is null)
            {
                startInfo.Environment.Remove(name);
            }
            else
            {
                startInfo.Environment[name] = value;
            }
        }
    }

    private static void TryCloseStandardInput(Process process)    {
        try
        {
            process.StandardInput.Close();
        }
        catch
        {
            // Nothing to do: the child may never have opened stdin.
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // The process may have exited between the check and the kill.
        }
    }

    private static async Task<(string StdOut, string StdErr)> DrainAsync(Task<string> stdout, Task<string> stderr)
    {
        // Await both even when one of them faulted, so no reader task is left dangling.
        var results = await Task.WhenAll(
            Capture(stdout),
            Capture(stderr)).ConfigureAwait(false);

        return (results[0], results[1]);

        static async Task<string> Capture(Task<string> task)
        {
            try
            {
                return await task.ConfigureAwait(false);
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    private static async Task<string> ReadCappedAsync(StreamReader reader)
    {
        var buffer = new char[8192];
        var builder = new StringBuilder();

        while (true)
        {
            var read = await reader.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (builder.Length < MaxCapturedCharacters)
            {
                var take = Math.Min(read, MaxCapturedCharacters - builder.Length);
                builder.Append(buffer, 0, take);
            }
            // Beyond the cap the stream is still drained, just no longer retained.
        }

        return builder.ToString();
    }

    /// <summary>
    /// Removes ANSI escape sequences and non-printable control characters. Output from an external
    /// tool is untrusted text and must never be able to rewrite the UI or a log file.
    /// </summary>
    internal static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var index = 0;

        while (index < value.Length)
        {
            var character = value[index];

            // CSI / OSC / other escape sequences.
            if (character == '\u001b')
            {
                index++;
                if (index < value.Length && value[index] == '[')
                {
                    index++;
                    while (index < value.Length && (value[index] < '@' || value[index] > '~'))
                    {
                        index++;
                    }
                }

                if (index < value.Length)
                {
                    index++;
                }

                continue;
            }

            if (character == '\n' || character == '\r' || character == '\t' || character >= ' ')
            {
                builder.Append(character);
            }

            index++;
        }

        return builder.ToString();
    }
}
