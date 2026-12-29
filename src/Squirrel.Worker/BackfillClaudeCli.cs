using Squirrel.Pipeline;

namespace Squirrel.Worker;

/// <summary>Tells the backfill that a Claude call succeeded: after a login failure it waits for one (docs/pipeline-contract.md "Backfill").</summary>
public sealed class BackfillClaudeCli(IClaudeCli cli, BackfillBudget budget) : IClaudeCli
{
    public async Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await cli.RunAsync(arguments, standardInput, timeout, cancellationToken);
        if (ClaudeOutput.ParseEnvelope(result).Kind == ClaudeOutputKind.Success)
        {
            budget.CallSucceeded();
        }

        return result;
    }
}
