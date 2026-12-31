using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Worker;

internal sealed record DoneCase(int Run, string Case, IReadOnlyList<CaseScore> Scores);

internal sealed record RunResults(Dictionary<string, CaseOutcome> Outcomes, Dictionary<string, IReadOnlyDictionary<string, int>> Matches);

internal sealed record ProgressData(string Mark, int Calls, int Characters, List<DoneCase> Done, Dictionary<int, RunResults> Runs);

/// <summary>What a command of the cases has done, so that a later one goes on after a stop.</summary>
internal sealed class CaseProgress(string file, ProgressData data)
{
    private readonly int calls = data.Calls;
    private readonly int characters = data.Characters;

    public string File => file;

    public bool Kept => System.IO.File.Exists(file);

    public IReadOnlyList<DoneCase> Done => data.Done;

    public static string Mark(string version, int runs, IReadOnlyList<ExtractionCase> cases, string? prompt)
    {
        var all = JsonSerializer.Serialize(new
        {
            version,
            runs,
            cases = cases.Select(c => new { c.Name, c }),
            prompt = prompt is null ? null : new[] { Path.GetFileName(prompt), System.IO.File.ReadAllText(prompt) },
        }, SquirrelJson.Options);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all)));
    }

    public static CaseProgress Open(string? given, string folder, TimeProvider time, string mark)
    {
        var file = given ?? Path.Combine(folder, $"unfinished-{time.GetUtcNow():yyyyMMdd-HHmmss}-{Environment.ProcessId}.json");
        if (!System.IO.File.Exists(file))
        {
            return new CaseProgress(file, new ProgressData(mark, 0, 0, [], []));
        }

        ProgressData? read;
        try
        {
            read = JsonSerializer.Deserialize<ProgressData>(System.IO.File.ReadAllText(file), SquirrelJson.Options);
        }
        catch (JsonException)
        {
            read = null;
        }

        if (read is not { Mark: not null, Done: not null, Runs: not null })
        {
            throw new TryCommand.Refused($"{file} is not a progress file of the cases.");
        }

        return read.Mark == mark
            ? new CaseProgress(file, read)
            : throw new TryCommand.Refused($"{file} is of another version, number of runs, case files or --prompt. Start without it.");
    }

    public bool Has(int run, string name) => data.Done.Any(d => d.Run == run && d.Case == name);

    public void Add(int run, string name, IReadOnlyList<CaseScore> scores) => data.Done.Add(new DoneCase(run, name, scores));

    public Dictionary<string, CaseOutcome> Outcomes(int run) => new(data.Runs.GetValueOrDefault(run)?.Outcomes ?? [], StringComparer.Ordinal);

    public Dictionary<string, IReadOnlyDictionary<string, int>> Matches(int run) =>
        new(data.Runs.GetValueOrDefault(run)?.Matches ?? [], StringComparer.Ordinal);

    public int Calls(TryClaude claude) => calls + claude.Calls;

    public int Characters(TryClaude claude) => characters + claude.CharsIn + claude.CharsOut;

    public async Task SaveAsync(int run, IReadOnlyDictionary<string, CaseOutcome> outcomes,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> matches, TryClaude claude)
    {
        var good = outcomes.Where(o => o.Value.Errors.Count == 0).ToDictionary(StringComparer.Ordinal);
        data.Runs[run] = new RunResults(good, matches.Where(m => good.ContainsKey(m.Key)).ToDictionary(StringComparer.Ordinal));
        if (data.Done.Count == 0 && data.Runs.Values.All(r => r.Outcomes.Count == 0))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var next = file + ".new";
        await TryCommand.WriteJsonAsync(next, data with { Calls = Calls(claude), Characters = Characters(claude) });
        System.IO.File.Move(next, file, true);
    }

    public void Remove() => System.IO.File.Delete(file);
}
