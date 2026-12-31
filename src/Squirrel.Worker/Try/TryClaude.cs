using System.Diagnostics;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

public sealed class TryClaude(TryEnvironment environment, IJobQueries jobs) : IClaudeCli
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    private readonly IReadOnlyList<string?> lanes = QueueLanes.Parse(environment.Lanes);

    public int Calls { get; private set; }

    public int CharsIn { get; private set; }

    public int CharsOut { get; private set; }

    public TimeSpan Time { get; private set; }

    public async Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!environment.NoWait)
        {
            await WaitAsync(cancellationToken);
        }

        Calls++;
        CharsIn += arguments.Sum(a => a.Length) + stdin.Length;
        var clock = Stopwatch.StartNew();
        try
        {
            var result = await environment.Cli.RunAsync(arguments, stdin, timeout, cancellationToken);
            CharsOut += result.Stdout.Length;
            return result;
        }
        finally
        {
            Time += clock.Elapsed;
        }
    }

    private async Task WaitAsync(CancellationToken cancellationToken)
    {
        var start = environment.Time.GetTimestamp();
        var told = false;
        var hinted = false;
        for (int busy; (busy = await jobs.CountDueOrLeasedAsync(lanes, cancellationToken)) > 0;)
        {
            if (!told)
            {
                told = true;
                await environment.Output.WriteLineAsync($"Waiting: {(busy == 1 ? "1 job of the worker is" : $"{busy} jobs of the worker are")} running. Ctrl-C stops.");
            }

            if (!hinted && environment.Time.GetElapsedTime(start) >= Patience)
            {
                hinted = true;
                await environment.Output.WriteLineAsync("Still waiting after 10 minutes. To go on without waiting, stop with Ctrl-C and start again with --no-wait. The calls then run at the same time as those of the worker on your Claude plan: a usage limit can come sooner, and the jobs of the worker then wait for it.");
            }

            await Task.Delay(environment.Poll, cancellationToken);
        }
    }
}
