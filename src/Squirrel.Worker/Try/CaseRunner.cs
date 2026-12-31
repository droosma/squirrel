using System.Globalization;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

public sealed record CaseScore(string Case, string Step, int Run, int Expected, int Found, IReadOnlyList<string> Missing,
    IReadOnlyList<string> Unexpected, CaseCost Cost);

public sealed class CaseRunner(CaseSettings settings, TryEnvironment environment, ExtractKinds kinds, IJobQueries jobs)
{
    private const string Learnings = "learnings";
    private const string Together = "together";
    private const string Apart = "apart";
    private const string Articles = "articles";
    private const string Tools = "tools";
    private const string Things = "things.";
    private const string Repositories = "repositories";

    private readonly CasePipeline pipeline = new(settings, environment);
    private readonly TextWriter output = environment.Output;
    private CaseCost judged = new(0, 0);

    public async Task<int> RunAsync(int runs, bool fetch, string? json, bool yes, string? prompt, string? resume, CancellationToken ct)
    {
        var replaced = prompt is not null;
        var cases = ExtractionCase.Load(settings.Folder);
        var own = ItemExtracts.OwnKinds(kinds, environment.Prompts).Select(k => k.Kind).ToList();
        foreach (var one in cases)
        {
            if (one.Extracts?.Keys.FirstOrDefault(n => n != ExtractKinds.Facts && own.All(k => k.Name != n)) is { } unknown)
            {
                throw new TryCommand.Refused($"The case file {one.Name}.json is not right: there is no kind '{unknown}' with a prompt file {TrySteps.KindPrefix}{unknown}.md.");
            }
        }
        var thingKinds = WorkerSetup.LoadThingKinds();
        foreach (var one in cases)
        {
            if (one.Things?.Keys.FirstOrDefault(n => thingKinds.All(k => k.Name != n)) is { } unknown)
            {
                throw new TryCommand.Refused($"The case file {one.Name}.json is not right: there is no kind of thing '{unknown}'.");
            }
        }

        var resumed = resume is not null && File.Exists(resume);
        if (resumed && fetch)
        {
            throw new TryCommand.Refused($"--fetch does not go with the progress of an earlier command in {resume}.");
        }

        var progress = CaseProgress.Open(resume, settings.Cache, environment.Time, CaseProgress.Mark(Version(), runs, cases, prompt));

        var claude = new TryClaude(environment, jobs);
        var texts = new Dictionary<string, CaseText>(StringComparer.Ordinal);
        var errors = new List<string>();
        foreach (var url in cases.SelectMany(c => (c.Together ?? []).Select(t => t[0]).Prepend(c.Url)).Distinct())
        {
            if (await TextAsync(url, fetch, claude, ct) is { } text)
            {
                texts[url] = text;
            }
            else
            {
                errors.Add(url);
            }
        }

        var batches = Batches(cases, runs, texts, progress);
        var most = batches.Sum(b => b.Calls);
        if (resumed)
        {
            await output.WriteLineAsync($"Going on: {progress.Done.Count} of {runs * cases.Count} case run(s) are done.");
        }

        await output.WriteLineAsync($"cases: {cases.Count} case(s) x {runs} run(s), at most {most} calls to Claude{(batches.Count > 1 ? $", in {batches.Count} batches" : "")}.");
        foreach (var kind in own.Where(k => cases.All(c => c.Extracts?.ContainsKey(k.Name) != true)))
        {
            await output.WriteLineAsync($"{TrySteps.KindPrefix}{kind.Name}: no expected entries");
        }

        if (string.IsNullOrEmpty(environment.GitHub.Token))
        {
            await output.WriteLineAsync("There is no GitHub token (GitHub__Token): GitHub allows few requests without one, so repositories can be missing.");
        }

        if (!yes && !await TryCommand.GoOnAsync(environment, ct))
        {
            return 1;
        }

        var scores = progress.Done.SelectMany(d => d.Scores).ToList();
        var failed = errors.Count > 0;
        string? stopped = null;
        var named = 0;
        for (var run = 1; run <= runs && stopped is null; run++)
        {
            var outcomes = progress.Outcomes(run);
            var matches = progress.Matches(run);
            var ran = new HashSet<string>(outcomes.Keys, StringComparer.Ordinal);
            try
            {
                for (var index = 0; index < cases.Count; index++)
                {
                    var one = cases[index];
                    if (progress.Has(run, one.Name))
                    {
                        continue;
                    }

                    var batch = batches.FindIndex(b => b.Units.Contains((run, index))) + 1;
                    if (batches.Count > 1 && batch != named)
                    {
                        named = batch;
                        await output.WriteLineAsync($"batch {batch} of {batches.Count}: at most {batches[batch - 1].Calls} calls.");
                    }

                    var scored = await ScoreAsync(one, run, cases, own, texts, outcomes, matches, claude, ct);
                    scores.AddRange(scored);
                    var urls = (one.Together ?? []).Select(t => t[0]).Prepend(one.Url).ToList();
                    if (urls.All(u => outcomes.TryGetValue(u, out var o) && o.Errors.Count == 0))
                    {
                        progress.Add(run, one.Name, scored);
                    }

                    await progress.SaveAsync(run, outcomes, matches, claude);
                }
            }
            catch (Exception stop) when (stop is CaseStopped or InvalidOperationException && !ct.IsCancellationRequested)
            {
                stopped = $"Stopped at run {run}: {stop.Message}";
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                stopped = $"Stopped by Ctrl-C at run {run}.";
            }

            if (stopped is not null)
            {
                await progress.SaveAsync(run, outcomes, matches, claude);
            }

            foreach (var (url, outcome) in outcomes.Where(o => !ran.Contains(o.Key)))
            {
                foreach (var error in outcome.Errors)
                {
                    failed = true;
                    await output.WriteLineAsync(TryCommand.Plain($"error at run {run}, {url}: {error}"));
                }
            }
        }

        var complete = !failed && stopped is null;
        await PrintAsync(scores, runs, progress.Calls(claude), progress.Characters(claude), complete, replaced);
        if (stopped is not null)
        {
            await output.WriteLineAsync(TryCommand.Plain(stopped));
        }

        if (complete)
        {
            progress.Remove();
        }
        else if (progress.Kept)
        {
            await output.WriteLineAsync(resume is null
                ? $"The progress is kept. To go on with what is left, add --resume {progress.File} to the same command."
                : "The progress is kept. To go on with what is left, run the same command again.");
        }

        if (json is not null)
        {
            await TryCommand.WriteJsonAsync(json, new { scores, stopped });
        }

        return ct.IsCancellationRequested ? 130 : failed || stopped is not null ? 1 : 0;
    }

    private int MaxCalls(CaseText text) =>
        (text.Artifacts[Artifacts.Text].Length > environment.Claude.MaxInputChars ? ClaudeCodeHeadless.MaxParts + 1 : 1) + 2 + 2 + 4 + 3;

    private List<(int Calls, HashSet<(int, int)> Units)> Batches(IReadOnlyList<ExtractionCase> cases, int runs,
        IReadOnlyDictionary<string, CaseText> texts, CaseProgress progress)
    {
        var batches = new List<(int Calls, HashSet<(int, int)> Units)>();
        for (var run = 1; run <= runs; run++)
        {
            var seen = progress.Outcomes(run).Keys.ToHashSet(StringComparer.Ordinal);
            for (var index = 0; index < cases.Count; index++)
            {
                var one = cases[index];
                if (progress.Has(run, one.Name))
                {
                    continue;
                }

                var calls = 1 + 3 * (one.Together?.Count ?? 0) + 2 * (one.Apart?.Count ?? 0)
                    + (one.Extracts?.Keys.Sum(n => n == ExtractKinds.Facts ? 1 : 2) ?? 0)
                    + (one.Together ?? []).Select(t => t[0]).Prepend(one.Url).Where(u => texts.ContainsKey(u) && seen.Add(u)).Sum(u => MaxCalls(texts[u]));
                if (batches.Count == 0 || batches[^1].Calls + calls > TryCommand.MaxCalls)
                {
                    batches.Add((0, []));
                }

                batches[^1].Units.Add((run, index));
                batches[^1] = (batches[^1].Calls + calls, batches[^1].Units);
            }
        }

        return batches;
    }

    private async Task<CaseText?> TextAsync(string url, bool fetch, IClaudeCli claude, CancellationToken ct)
    {
        var kept = pipeline.Read(url);
        if (kept is not null && !fetch)
        {
            return kept;
        }

        await output.WriteLineAsync(TryCommand.Plain($"Reading {url}"));
        var (text, error) = await pipeline.FetchAsync(url, claude, ct);
        if (text is not null)
        {
            await pipeline.KeepAsync(text);
            return text;
        }

        await output.WriteLineAsync(TryCommand.Plain(kept is null
            ? $"error: {url} could not be read: {error}"
            : $"{url} could not be read ({error}). The kept text of {kept.FetchedAt} is used."));
        return kept;
    }

    private async Task<IReadOnlyList<CaseScore>> ScoreAsync(ExtractionCase one, int run, IReadOnlyList<ExtractionCase> cases,
        IReadOnlyList<ExtractKind> own, IReadOnlyDictionary<string, CaseText> texts, Dictionary<string, CaseOutcome> outcomes,
        Dictionary<string, IReadOnlyDictionary<string, int>> matches, TryClaude claude, CancellationToken ct)
    {
        var scores = new List<CaseScore>();
        var outcome = await OutcomeAsync(one.Url);
        if (outcome is null)
        {
            Unread(Articles, one.Article is null ? [] : [one.Article]);
            Unread(Tools, one.Tools);
            foreach (var (name, expected) in one.Things ?? new Dictionary<string, IReadOnlyList<string>>())
            {
                Unread(Things + name, expected);
            }

            Unread(Repositories, one.Repositories);
            Unread(Learnings, one.Learnings);
            Unread(Together, one.Together?.Select(p => p[1]).ToList());
            Unread(Apart, one.Apart?.Select(p => $"{p[0]} + {p[1]}").ToList());
            foreach (var (name, expected) in one.Extracts ?? new Dictionary<string, IReadOnlyList<string>>())
            {
                Unread(TrySteps.KindPrefix + name, expected);
            }

            return scores;
        }

        if (one.Article is not null)
        {
            Add(Articles, Compare([one.Article], outcome.Articles, a => PageAddress.Of(a).Key), Cost(PipelineSteps.Things));
        }

        if (one.Tools is not null)
        {
            Add(Tools, Compare(one.Tools, outcome.Tools, Named(one)), Cost(PipelineSteps.Things));
        }

        foreach (var (name, expected) in one.Things ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            Add(Things + name, Compare(expected, outcome.Things.GetValueOrDefault(name) ?? [], Named(one)), Cost(PipelineSteps.Things));
        }

        if (one.Repositories is not null)
        {
            Add(Repositories, Compare(one.Repositories, outcome.Repositories, r => PageAddress.Of(r).Key.ToLowerInvariant()),
                Cost(PipelineSteps.Things) + Cost(PipelineSteps.Found));
        }

        if (one.Learnings is not null)
        {
            var before = judged;
            var match = await MatchAsync(one.Url);
            var cost = Cost(PipelineSteps.Learnings) + Since(before);
            var used = one.Learnings.Where(match.ContainsKey).Select(e => match[e]).ToHashSet();
            Add(Learnings, (one.Learnings.Count, one.Learnings.Count(match.ContainsKey), one.Learnings.Where(e => !match.ContainsKey(e)).ToList(),
                outcome.Learnings.Where((_, i) => !used.Contains(i)).Select(l => l.Text).ToList()), cost);
        }

        foreach (var (name, expected) in one.Extracts ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            var before = judged;
            var found = outcome.Extracts[name];
            var match = await SameAsync(found.Select(t => new CaseLearning(t, "", null)).ToList(), expected, claude, ct);
            var used = match.Values.ToHashSet();
            var step = TrySteps.KindPrefix + name;
            Add(step, (expected.Count, expected.Count(match.ContainsKey), expected.Where(e => !match.ContainsKey(e)).ToList(),
                found.Where((_, i) => !used.Contains(i)).ToList()), Cost(step) + Since(before));
        }

        if (one.Together is { Count: > 0 } together)
        {
            var before = judged;
            var missing = new List<string>();
            foreach (var pair in together)
            {
                var other = await OutcomeAsync(pair[0]);
                var mine = await FoundAsync(one.Url, pair[1]);
                var theirs = await MatchAsync(pair[0]);
                if (mine is null || other is null || !theirs.TryGetValue(pair[1], out var index))
                {
                    missing.Add($"{pair[1]} (not in the learnings of {(mine is null ? one.Url : pair[0])})");
                }
                else if (await JoinsAsync(mine, other.Learnings, claude, ct) != index)
                {
                    missing.Add($"{pair[1]} (not joined with {pair[0]})");
                }
            }

            Add(Together, (together.Count, together.Count - missing.Count, missing, []), Since(before));
        }

        if (one.Apart is { Count: > 0 } apart)
        {
            var before = judged;
            var joined = new List<string>();
            foreach (var pair in apart)
            {
                var first = await FoundAsync(one.Url, pair[0]) ?? new CaseLearning(pair[0], "", null);
                var second = await FoundAsync(one.Url, pair[1]);
                foreach (var link in one.Together ?? [])
                {
                    second ??= await FoundAsync(link[0], pair[1]);
                }

                if (await JoinsAsync(first, [second ?? new CaseLearning(pair[1], "", null)], claude, ct) is not null)
                {
                    joined.Add($"joined: {pair[0]} + {pair[1]}");
                }
            }

            Add(Apart, (apart.Count, apart.Count - joined.Count, [], joined), Since(before));
        }

        return scores;

        void Unread(string step, IReadOnlyList<string>? expected)
        {
            if (expected is { Count: > 0 })
            {
                Add(step, (expected.Count, 0, expected, []), new CaseCost(0, 0));
            }
        }

        void Add(string step, (int Expected, int Found, IReadOnlyList<string> Missing, IReadOnlyList<string> Unexpected) score, CaseCost cost) =>
            scores.Add(new CaseScore(one.Name, step, run, score.Expected, score.Found, score.Missing, score.Unexpected, cost));

        CaseCost Cost(string step) => outcome!.Costs.GetValueOrDefault(step) ?? new CaseCost(0, 0);

        CaseCost Since(CaseCost before) => new(judged.Calls - before.Calls, judged.Characters - before.Characters);

        async Task<CaseOutcome?> OutcomeAsync(string url)
        {
            if (!outcomes.TryGetValue(url, out var known) && texts.TryGetValue(url, out var text))
            {
                var wanted = own.Where(k => cases.Any(c => c.Url == url && c.Extracts?.ContainsKey(k.Name) == true)).ToList();
                outcomes[url] = known = await pipeline.RunAsync(text, wanted, claude, ct);
            }

            return known;
        }

        async Task<IReadOnlyDictionary<string, int>> MatchAsync(string url)
        {
            if (matches.TryGetValue(url, out var known))
            {
                return known;
            }

            var expected = cases.Where(c => c.Url == url).SelectMany(c => (c.Learnings ?? []).Concat((c.Apart ?? []).SelectMany(p => p)))
                .Concat(cases.SelectMany(c => (c.Together ?? []).Where(t => c.Url == url || t[0] == url).Select(t => t[1])))
                .Distinct().ToList();
            var found = (await OutcomeAsync(url))?.Learnings ?? [];
            return matches[url] = await SameAsync(found, expected, claude, ct);
        }

        async Task<CaseLearning?> FoundAsync(string url, string text) =>
            (await MatchAsync(url)).TryGetValue(text, out var index) ? outcomes[url].Learnings[index] : null;
    }

    private static string NameKey(string name) => new(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static Func<string, string> Named(ExtractionCase one)
    {
        var same = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, others) in one.Same ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            foreach (var other in others)
            {
                same[NameKey(other)] = NameKey(name);
            }
        }

        return name => same.GetValueOrDefault(NameKey(name)) ?? NameKey(name);
    }

    private static (int, int, IReadOnlyList<string>, IReadOnlyList<string>) Compare(IReadOnlyList<string> expected, IReadOnlyList<string> found,
        Func<string, string> key)
    {
        var wanted = expected.Select(key).ToHashSet(StringComparer.Ordinal);
        var given = found.Select(key).ToHashSet(StringComparer.Ordinal);
        var missing = expected.Where(e => !given.Contains(key(e))).ToList();
        return (expected.Count, expected.Count - missing.Count, missing, found.Where(f => !wanted.Contains(key(f))).ToList());
    }

    private async Task<IReadOnlyDictionary<string, int>> SameAsync(IReadOnlyList<CaseLearning> found, IReadOnlyList<string> expected, TryClaude claude,
        CancellationToken ct)
    {
        var same = new Dictionary<string, int>(StringComparer.Ordinal);
        if (found.Count == 0 || expected.Count == 0)
        {
            return same;
        }

        var fresh = Compared("n", found);
        var known = expected.Select((text, i) => new ComparedLearning($"e{i + 1}", text, "", null)).ToList();
        var stdout = await CallAsync(LearningPrompt.Compare, LearningPrompt.CompareInput(fresh, known), claude, ct);
        foreach (var decision in LearningPrompt.Decisions(stdout, fresh, known).Where(d => d.KnownId is not null))
        {
            same[expected[known.FindIndex(k => k.Id == decision.KnownId)]] = fresh.FindIndex(f => f.Id == decision.NewId);
        }

        return same;
    }

    private async Task<int?> JoinsAsync(CaseLearning learning, IReadOnlyList<CaseLearning> others, TryClaude claude, CancellationToken ct)
    {
        var fresh = Compared("n", [learning]);
        var known = Compared("k", others);
        var decisions = LearningPrompt.Decisions(await CallAsync(LearningPrompt.Compare, LearningPrompt.CompareInput(fresh, known), claude, ct), fresh, known);
        if (LearningPrompt.ConfirmInput(decisions, fresh, known) is { } doubtful)
        {
            decisions = LearningPrompt.Confirmed(await CallAsync(LearningPrompt.Confirm, doubtful, claude, ct), decisions);
        }

        return decisions[0].Action == LearningAction.Join ? known.FindIndex(k => k.Id == decisions[0].KnownId) : null;
    }

    private static List<ComparedLearning> Compared(string prefix, IReadOnlyList<CaseLearning> learnings) =>
        learnings.Select((l, i) => new ComparedLearning($"{prefix}{i + 1}", l.Text, l.Why, l.How)).ToList();

    private async Task<string> CallAsync(PromptFile prompt, string stdin, TryClaude claude, CancellationToken ct)
    {
        var (calls, characters) = (claude.Calls, claude.CharsIn + claude.CharsOut);
        var result = await claude.RunAsync(prompt.Arguments(environment.Claude.Model), stdin, environment.Claude.Timeout, ct);
        judged += new CaseCost(claude.Calls - calls, claude.CharsIn + claude.CharsOut - characters);
        var envelope = ClaudeOutput.ParseEnvelope(result);
        return envelope.Kind == ClaudeOutputKind.Success ? result.Stdout : throw new CaseStopped(envelope.Error!);
    }

    private async Task PrintAsync(IReadOnlyList<CaseScore> scores, int runs, int calls, int characters, bool complete, bool replaced)
    {
        await output.WriteLineAsync();
        var width = scores.Select(s => s.Case.Length).Append(4).Max();
        var steps = scores.Select(s => s.Step.Length).Append(12).Max();
        await output.WriteLineAsync($"{"case".PadRight(width)}  {"step".PadRight(steps)}  found      missing  not expected  calls  characters");
        foreach (var row in scores.GroupBy(s => (s.Case, s.Step)))
        {
            var found = $"{row.Sum(s => s.Found)} of {row.Sum(s => s.Expected)}";
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{row.Key.Case.PadRight(width)}  {row.Key.Step.PadRight(steps)}  {found,-9}  {row.Sum(s => s.Missing.Count),7}  {row.Sum(s => s.Unexpected.Count),12}  {row.Sum(s => s.Cost.Calls),5}  {row.Sum(s => s.Cost.Characters),10}"));
            foreach (var (label, values) in new[] { ("missing", row.SelectMany(s => s.Missing)), ("not expected", row.SelectMany(s => s.Unexpected)) })
            {
                foreach (var value in values.GroupBy(v => v))
                {
                    await output.WriteLineAsync(TryCommand.Plain($"    {label}: {value.Key} ({value.Count()} of {runs} run(s))"));
                }
            }
        }

        var version = string.Create(CultureInfo.InvariantCulture, $"{Version()} ({environment.Time.GetUtcNow():yyyy-MM-dd})");
        var now = new ScoreRow(version, runs, scores.Sum(s => s.Found), scores.Sum(s => s.Expected), scores.Sum(s => s.Unexpected.Count),
            calls, characters);
        await output.WriteLineAsync();
        await output.WriteLineAsync($"total: {now.Text}, {now.Calls} calls, {now.Characters} characters.");
        if (!complete || now.Expected == 0)
        {
            await output.WriteLineAsync("This score is not complete: it is not compared and there is no row to keep.");
            return;
        }

        await output.WriteLineAsync(ScoreRow.Last(settings.Scores) is { } last
            ? $"last score ({last.Version}): {last.Text}. Now it is {now.Against(last)}."
            : "There is no earlier score in docs/extraction-scores.md.");
        await output.WriteLineAsync(replaced
            ? "A prompt is replaced: there is no row to keep."
            : $"row for docs/extraction-scores.md: {now.Line}");
    }

    private static string Version()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "..", "VERSION");
        return File.Exists(file) ? File.ReadAllText(file).Trim() : "dev";
    }
}
