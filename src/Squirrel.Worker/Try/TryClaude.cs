using System.Diagnostics;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

public sealed class TryClaude(IClaudeCli cli, IProcessingQueue queue, IReadOnlyList<string?> lanes, TimeSpan poll, TextWriter output) : IClaudeCli
{
    public int Calls { get; private set; }

    public int CharsIn { get; private set; }

    public int CharsOut { get; private set; }

    public TimeSpan Time { get; private set; }

    public async Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        for (var told = false; !await queue.IsEmptyAsync(lanes, cancellationToken); told = true)
        {
            if (!told)
            {
                await output.WriteLineAsync("Waiting: the worker has jobs in its queue. Ctrl-C stops.");
            }

            await Task.Delay(poll, cancellationToken);
        }

        Calls++;
        CharsIn += arguments.Sum(a => a.Length) + stdin.Length;
        var clock = Stopwatch.StartNew();
        try
        {
            var result = await cli.RunAsync(arguments, stdin, timeout, cancellationToken);
            CharsOut += result.Stdout.Length;
            return result;
        }
        finally
        {
            Time += clock.Elapsed;
        }
    }
}
