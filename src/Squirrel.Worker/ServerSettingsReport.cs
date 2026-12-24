using System.ComponentModel;
using System.Diagnostics;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

/// <summary>
/// What the heartbeat says of the server configuration of this worker (docs/pipeline-contract.md "Worker heartbeat"): set or not
/// set, never a value, stored settings not counted. With <paramref name="claudeUser"/> the worker cannot read the Claude token
/// file of the server (D82), so <paramref name="claudeRunner"/> answers as that user.
/// </summary>
public sealed class ServerSettingsReport(IConfiguration config, string? claudeUser, string claudeRunner, ILogger<ServerSettingsReport> logger)
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    public async Task<ServerSettings> ReadAsync(CancellationToken cancellationToken)
    {
        var claude = claudeUser is null ? IsSet("CLAUDE_CODE_OAUTH_TOKEN") : await CheckClaudeTokenAsync(cancellationToken);
        return new ServerSettings(claude, IsSetMedia("Enabled"), IsSetMedia("AzureSpeech:Endpoint"), IsSetMedia("AzureSpeech:Key"));
    }

    private bool IsSet(string key) => !string.IsNullOrEmpty(config.ServerValue(key));

    // D84: the older YouTube:* keys also give media settings.
    private bool IsSetMedia(string key) => IsSet("Media:" + key) || IsSet("YouTube:" + key);

    private async Task<bool?> CheckClaudeTokenAsync(CancellationToken cancellationToken)
    {
        var (file, arguments) = ChildUser.Wrap(claudeUser, claudeRunner, ["--check-token"]);
        var answer = await RunAsync(file, arguments, CheckTimeout, cancellationToken);
        if (answer is null)
        {
            // Without the output of the check: an error of the shell can quote a line of the token file.
            logger.LogWarning("The check of the Claude token of the server failed; the Settings page shows it as unknown.");
        }

        return answer;
    }

    /// <summary>True for the output <c>set</c>, false for <c>not set</c>, null for a failed or slow command or any other output.</summary>
    public static async Task<bool?> RunAsync(string file, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var start = new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using var process = Process.Start(start)!;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var errors = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                await errors;
                var answer = (await output).Trim();
                return process.ExitCode != 0 ? null : answer switch { "set" => true, "not set" => false, _ => null };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Fails for a child of another user; the check ends on its own.
                process.Kill(entireProcessTree: true);
                return null;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            return null;
        }
    }
}
