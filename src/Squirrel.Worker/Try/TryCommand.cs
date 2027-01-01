using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

public sealed record TryEnvironment(ClaudeOptions Claude, FetchOptions Fetch, OwnerPolicy Owners, string Lanes, IClaudeCli Cli, TextReader Input, TextWriter Output)
{
    public TimeProvider Time { get; init; } = TimeProvider.System;

    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);

    public bool NoWait { get; init; }

    public Func<HttpMessageHandler>? Web { get; init; }

    public CaseSettings? Cases { get; init; }

    public GitHubOptions GitHub { get; init; } = new();

    public string? GoogleBooksApiKey { get; init; }

    public IReadOnlyDictionary<string, PromptFile> Prompts { get; init; } = PromptFile.LoadAll();
}

public static class TryCommand
{
    public const int MaxCalls = 200;

    public const string Usage = """
        usage: squirrel-try <step> (--item <id or address> | --items newest:<n> | --items topic:<name>)
               [--runs <n>] [--prompt <file>] [--against stored] [--owner <provider:userId>] [--json <file>] [--yes] [--no-wait]
        steps: summarise, distil, things, learnings, and extracts.<name> for a kind with a prompt file
           or: squirrel-try --cases [--runs <n>] [--prompt <file>] [--fetch] [--json <file>] [--resume <file>] [--yes] [--no-wait]
        """;

    private sealed record Arguments(string Step, string? Item, string? Items, int Runs, string? Prompt, bool AgainstStored, string? Owner, string? Json, bool Yes, bool Cases, bool Fetch, bool NoWait, string? Resume);

    internal sealed class Refused(string message) : Exception(message);

    public static async Task<int> RunProcessAsync(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        void Stop(PosixSignalContext signal)
        {
            signal.Cancel = true;
            cancel.Cancel();
        }

        // Each signal ends the run as Ctrl-C does, so that the work folders go (#1283).
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var hangUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
        using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Stop);
        try
        {
            var builder = Host.CreateApplicationBuilder();
            var config = builder.Configuration;
            config["Postgres:ReadOnly"] = "true";
            await config.AddStoredSettingsAsync(cancel.Token);
            var services = new ServiceCollection();
            services.AddSquirrelStorage(config);
            await using var provider = services.BuildServiceProvider();
            var claude = config.GetSection("Claude").Get<ClaudeOptions>() ?? new ClaudeOptions();
            var fetch = config.GetSection("Fetch").Get<FetchOptions>() ?? new FetchOptions();
            if (fetch.AllowPrivateAddresses && !builder.Environment.IsDevelopment())
            {
                throw new InvalidOperationException("Fetch:AllowPrivateAddresses is allowed only in the Development environment.");
            }

            var environment = new TryEnvironment(claude, fetch,
                OwnerPolicy.FromConfiguration(config["Auth:Owner"], config["Knowledge:Owner"]),
                (config.GetSection("Worker").Get<WorkerOptions>() ?? new WorkerOptions()).Lanes, new ProcessClaudeCli(claude.Path), Console.In, Console.Out)
            {
                Cases = new CaseSettings(config, builder.Environment),
                GitHub = config.GetSection("GitHub").Get<GitHubOptions>() ?? new GitHubOptions(),
                GoogleBooksApiKey = config["GoogleBooks:ApiKey"],
            };
            return await RunAsync(args, provider, environment, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"error: {Plain(ex.Message)}");
            return 1;
        }
    }

    public static async Task<int> RunAsync(string[] args, IServiceProvider storage, TryEnvironment environment, CancellationToken ct)
    {
        var output = environment.Output;
        try
        {
            var kinds = storage.GetRequiredService<ExtractKinds>();
            var arguments = Parse(args, kinds, environment.Prompts);
            (var replaced, environment) = ReplacePrompt(arguments, environment);
            using var prompt = replaced;
            environment = environment with { NoWait = arguments.NoWait };
            if (arguments.Cases)
            {
                return await new CaseRunner(environment.Cases ?? throw new Refused("The cases are not set up."), environment, kinds,
                    storage.GetRequiredService<IJobQueries>()).RunAsync(arguments.Runs, arguments.Fetch, arguments.Json, arguments.Yes, arguments.Prompt, arguments.Resume, ct);
            }

            var sources = new TrySources(storage.GetRequiredService<ICaptureStore>(), storage.GetRequiredService<IContentStore>(),
                storage.GetRequiredService<IStepStore>(), storage.GetRequiredService<IKnowledgeStore>(), storage.GetRequiredService<ILearningStore>(),
                storage.GetRequiredService<IResearchStore>(), storage.GetRequiredService<IProcessingQueue>(), storage.GetRequiredService<IExtractStore>());
            if (storage.GetService<IUserLogins>() is { } logins)
            {
                await environment.Owners.FollowAsync(logins, ct);
            }

            var owner = OwnerOf(arguments, environment.Owners);
            var steps = new TrySteps(sources, environment, new KnowledgeOwner(owner.Provider, owner.UserId), kinds);
            var items = await SelectAsync(arguments, sources, steps, environment.Owners.ScopeFor(new CallerIdentity(owner.Provider, owner.UserId, null)), output, ct);

            var most = 0;
            foreach (var item in items)
            {
                most += arguments.Runs * await steps.MaxCallsAsync(arguments.Step, item, ct);
            }

            await output.WriteLineAsync($"{arguments.Step}: {items.Count} item(s) x {arguments.Runs} run(s), at most {most} calls to Claude.");
            if (most > MaxCalls)
            {
                throw new Refused($"That is above the limit of {MaxCalls} calls. Take fewer items or runs.");
            }

            if (arguments.Step == PipelineSteps.Things)
            {
                await output.WriteLineAsync("The step things asks the sources of its finders again: it fetches from the web.");
            }

            if (!arguments.Yes && !await GoOnAsync(environment, ct))
            {
                return 1;
            }

            return await RunItemsAsync(arguments, items, steps, storage.GetRequiredService<IJobQueries>(), environment, ct);
        }
        catch (Refused refused)
        {
            await output.WriteLineAsync(string.Join('\n', refused.Message.Split('\n').Select(Plain)));
            return 2;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 130;
        }
    }

    internal static async Task<bool> GoOnAsync(TryEnvironment environment, CancellationToken ct)
    {
        await environment.Output.WriteAsync("Go on? [y/N] ");
        if ((await Task.Run(environment.Input.ReadLine, CancellationToken.None).WaitAsync(ct))?.Trim() is "y" or "Y" or "yes")
        {
            return true;
        }

        await environment.Output.WriteLineAsync("Nothing was run.");
        return false;
    }

    private static async Task<int> RunItemsAsync(Arguments arguments, IReadOnlyList<CaptureItem> items, TrySteps steps, IJobQueries jobs,
        TryEnvironment environment, CancellationToken ct)
    {
        var output = environment.Output;
        var claude = new TryClaude(environment, jobs);
        var file = new List<object>();
        string? stopped = null;
        var failed = false;
        for (var index = 0; index < items.Count && stopped is null; index++)
        {
            var item = items[index];
            await output.WriteLineAsync();
            await output.WriteLineAsync(Plain($"== {index + 1}/{items.Count}  {item.SourceType}  {item.Url}  ({item.Id})"));
            var runs = new List<TryRun>();
            for (var run = 1; run <= arguments.Runs && stopped is null; run++)
            {
                TryRun result;
                try
                {
                    result = await steps.RunAsync(arguments.Step, item, run, claude, ct);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    stopped = $"Stopped by Ctrl-C at run {run} of item {index + 1}.";
                    break;
                }

                runs.Add(result);
                failed |= result.Errors.Count > 0;
                if (result.Stops)
                {
                    stopped = $"Stopped at run {run} of item {index + 1}: {string.Join("; ", result.Errors)}";
                }
            }

            var stored = arguments.AgainstStored ? await steps.StoredAsync(arguments.Step, item, CancellationToken.None) : null;
            await PrintAsync(output, runs, stored);
            file.Add(new { item.Id, item.Url, stored, runs });
        }

        if (stopped is not null)
        {
            await output.WriteLineAsync();
            await output.WriteLineAsync(Plain(stopped));
        }

        if (arguments.Json is { } path)
        {
            await WriteJsonAsync(path, new { step = arguments.Step, items = file, stopped });
        }

        return ct.IsCancellationRequested ? 130 : failed ? 1 : 0;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static async Task WriteJsonAsync(string path, object value)
    {
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, Json), CancellationToken.None);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static async Task PrintAsync(TextWriter output, IReadOnlyList<TryRun> runs, IReadOnlyList<TryLine>? stored)
    {
        await output.WriteLineAsync("run  calls  chars in  chars out  seconds");
        foreach (var run in runs)
        {
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{run.Run,3}  {run.Calls,5}  {run.CharsIn,8}  {run.CharsOut,9}  {run.Seconds,7:0.0}"));
            foreach (var error in run.Errors)
            {
                await output.WriteLineAsync(Plain($"     error: {error}"));
            }
        }

        var good = runs.Where(r => r.Errors.Count == 0).ToList();
        if (good.Count == 0)
        {
            return;
        }

        if (stored is not null)
        {
            foreach (var run in good)
            {
                await output.WriteLineAsync($"run {run.Run} against stored:");
                await PrintAgainstAsync(output, stored, run.Lines);
            }

            return;
        }

        await output.WriteLineAsync($"result (columns: run {string.Join(", ", good.Select(r => r.Run))}; x = this run gave it, - = it did not)");
        foreach (var line in good.SelectMany(r => r.Lines).Distinct())
        {
            await output.WriteLineAsync($"  {string.Join(' ', good.Select(r => r.Lines.Contains(line) ? "x" : "-"))}  {Plain($"{line.Kind}: {line.Text}")}");
        }

        if (good.All(r => r.Lines.Count == 0))
        {
            await output.WriteLineAsync("  (nothing)");
        }
    }

    private static async Task PrintAgainstAsync(TextWriter output, IReadOnlyList<TryLine> stored, IReadOnlyList<TryLine> now)
    {
        var before = stored.ToLookup(l => (l.Kind, l.Key));
        var after = now.ToLookup(l => (l.Kind, l.Key));
        var same = 0;
        foreach (var key in before.Select(g => g.Key).Union(after.Select(g => g.Key)))
        {
            var gone = before[key].Except(after[key]).ToList();
            var added = after[key].Except(before[key]).ToList();
            same += before[key].Intersect(after[key]).Count();
            var changed = Math.Min(gone.Count, added.Count);
            for (var i = 0; i < changed; i++)
            {
                await output.WriteLineAsync(Plain(key.Kind == key.Key ? $"  changed  {key.Kind}" : $"  changed  {key.Kind}: {key.Key}"));
                await output.WriteLineAsync(Plain($"             stored: {gone[i].Value}"));
                await output.WriteLineAsync(Plain($"             now:    {added[i].Value}"));
            }

            foreach (var line in gone.Skip(changed))
            {
                await output.WriteLineAsync(Plain($"  gone     {line.Kind}: {line.Text}"));
            }

            foreach (var line in added.Skip(changed))
            {
                await output.WriteLineAsync(Plain($"  new      {line.Kind}: {line.Text}"));
            }
        }

        await output.WriteLineAsync($"  same     {same}");
    }

    internal static string Plain(string text) => new(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private static Arguments Parse(string[] args, ExtractKinds kinds, IReadOnlyDictionary<string, PromptFile> prompts)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var yes = false;
        var cases = false;
        var fetch = false;
        var noWait = false;
        string? step = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--yes")
            {
                yes = true;
            }
            else if (arg == "--cases")
            {
                cases = true;
            }
            else if (arg == "--fetch")
            {
                fetch = true;
            }
            else if (arg == "--no-wait")
            {
                noWait = true;
            }
            else if (arg is "--item" or "--items" or "--runs" or "--prompt" or "--against" or "--owner" or "--json" or "--resume")
            {
                if (++i == args.Length || !values.TryAdd(arg, args[i]))
                {
                    throw new Refused($"{arg} takes one value, once.\n{Usage}");
                }
            }
            else if (step is null && !arg.StartsWith('-'))
            {
                step = arg;
            }
            else
            {
                throw new Refused($"'{arg}' is not known.\n{Usage}");
            }
        }

        if (cases && (step is not null || values.Keys.Any(k => k is "--item" or "--items" or "--against" or "--owner")))
        {
            throw new Refused($"--cases takes no step, --item, --items, --against and --owner.\n{Usage}");
        }

        if (fetch && !cases)
        {
            throw new Refused($"--fetch goes with --cases.\n{Usage}");
        }

        if (values.ContainsKey("--resume") && !cases)
        {
            throw new Refused($"--resume goes with --cases.\n{Usage}");
        }

        if (step is null && !cases)
        {
            throw new Refused(Usage);
        }

        if (!cases && !TrySteps.All.Contains(step!))
        {
            RequireKindStep(step!, kinds, prompts);
        }

        if (!cases && values.ContainsKey("--item") == values.ContainsKey("--items"))
        {
            throw new Refused($"Give --item or --items.\n{Usage}");
        }

        var runs = 1;
        if (values.TryGetValue("--runs", out var count) && (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out runs) || runs is < 1 or > MaxCalls))
        {
            throw new Refused($"--runs is a whole number from 1 to {MaxCalls}.");
        }

        if (values.TryGetValue("--against", out var against) && against != "stored")
        {
            throw new Refused("--against takes only 'stored'.");
        }

        return new Arguments(step ?? "", values.GetValueOrDefault("--item"), values.GetValueOrDefault("--items"), runs, values.GetValueOrDefault("--prompt"),
            against is not null, values.GetValueOrDefault("--owner"), values.GetValueOrDefault("--json"), yes, cases, fetch, noWait,
            values.GetValueOrDefault("--resume"));
    }

    private static void RequireKindStep(string step, ExtractKinds kinds, IReadOnlyDictionary<string, PromptFile> prompts)
    {
        var own = ItemExtracts.OwnKinds(kinds, prompts).Select(k => TrySteps.KindPrefix + k.Kind.Name).ToList();
        if (own.Contains(step))
        {
            return;
        }

        var name = step.StartsWith(TrySteps.KindPrefix, StringComparison.Ordinal) ? step[TrySteps.KindPrefix.Length..] : null;
        var why = name is null ? $"Unknown step '{step}'."
            : kinds.Find(name) is null ? $"Unknown step '{step}': there is no kind '{name}'."
            : $"The kind '{name}' has no prompt file {step}.md, so it has no call of its own.";
        var more = own.Count == 0 ? "" : $" And for a kind: {string.Join(", ", own)}.";
        throw new Refused($"{why} squirrel-try runs: {string.Join(", ", TrySteps.All)}.{more}");
    }

    private static (IDisposable?, TryEnvironment) ReplacePrompt(Arguments arguments, TryEnvironment environment)
    {
        if (arguments.Prompt is not { } path)
        {
            return (null, environment);
        }

        if (!File.Exists(path))
        {
            throw new Refused($"There is no prompt file {path}.");
        }

        var name = Path.GetFileNameWithoutExtension(path);
        var names = environment.Prompts.Keys.Where(n => arguments.Cases || n == arguments.Step || n.Split('.')[0] == arguments.Step)
            .Order(StringComparer.Ordinal).ToList();
        if (Path.GetExtension(path) != ".md" || !names.Contains(name))
        {
            throw new Refused($"{Path.GetFileName(path)} is not a prompt file{(arguments.Cases ? "" : $" of the step {arguments.Step}")}. {(arguments.Cases ? "The files are" : "Its files are")}: {string.Join(", ", names.Select(n => n + ".md"))}.");
        }

        try
        {
            var content = File.ReadAllText(path);
            if (environment.Prompts[name].Kind is null)
            {
                return (PromptFile.Replace(name, content), environment);
            }

            var prompts = new Dictionary<string, PromptFile>(environment.Prompts) { [name] = PromptFile.ParseKind(name, content) };
            return (null, environment with { Prompts = prompts });
        }
        catch (InvalidOperationException ex)
        {
            throw new Refused(ex.Message);
        }
    }

    private static ItemOwner OwnerOf(Arguments arguments, OwnerPolicy owners)
    {
        if (arguments.Owner is { } given)
        {
            return ItemOwner.Parse(given) ?? throw new Refused("--owner has the form provider:userId.");
        }

        return owners.InstanceOwner ?? throw new Refused("This server has no instance owner. Name the user with --owner provider:userId.");
    }

    private static async Task<IReadOnlyList<CaptureItem>> SelectAsync(Arguments arguments, TrySources sources, TrySteps steps, OwnerScope scope,
        TextWriter output, CancellationToken ct)
    {
        if (arguments.Item is { } wanted)
        {
            var item = await FindAsync(sources.Captures, scope, wanted, ct);
            return await steps.UnusableAsync(arguments.Step, item, ct) is { } why
                ? throw new Refused($"The item {item.Id} cannot be tried: {why}.")
                : [item];
        }

        var (kind, value) = arguments.Items!.Split(':', 2) is [var k, var v] ? (k, v) : ("", "");
        IAsyncEnumerable<CaptureItem> candidates;
        var limit = int.MaxValue;
        if (kind == "newest" && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var newest) && newest > 0)
        {
            limit = Math.Min(newest, MaxCalls + 1);
            candidates = NewestAsync(sources.Captures, scope, ct);
        }
        else if (kind == "topic" && value.Length > 0)
        {
            var owner = new KnowledgeOwner(scope.Owner.Provider, scope.Owner.UserId);
            var topics = await sources.Knowledge.ListTopicsAsync(owner, null, ct);
            var topic = topics.Select(t => t.Topic).FirstOrDefault(t => string.Equals(t.Name, value, StringComparison.OrdinalIgnoreCase))
                ?? throw new Refused($"There is no topic '{value}' of {scope.Owner.Provider}:{scope.Owner.UserId}.");
            candidates = (await sources.Knowledge.ListItemsAfterAsync(owner, topic.Id, null, ct)).Reverse().ToAsyncEnumerable();
        }
        else
        {
            throw new Refused("--items is newest:<n> or topic:<name>.");
        }

        var items = new List<CaptureItem>();
        var skipped = 0;
        await foreach (var item in candidates)
        {
            if (await steps.UnusableAsync(arguments.Step, item, ct) is null)
            {
                items.Add(item);
            }
            else
            {
                skipped++;
            }

            if (items.Count == limit || items.Count > MaxCalls)
            {
                break;
            }
        }

        if (skipped > 0)
        {
            await output.WriteLineAsync($"Skipped {skipped} item(s) that the step {arguments.Step} cannot run.");
        }

        return items.Count > 0 ? items : throw new Refused($"No item that the step {arguments.Step} can run.");
    }

    private static async IAsyncEnumerable<CaptureItem> NewestAsync(ICaptureStore captures, OwnerScope scope,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var query = new CaptureQuery([], [], null, CaptureQuery.MaxPageSize);
        do
        {
            var page = await captures.ListAsync(scope, query, ct);
            foreach (var listed in page.Items)
            {
                if (await captures.GetAsync(scope, listed.Id, ct) is { } item)
                {
                    yield return item;
                }
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);
    }

    private static async Task<CaptureItem> FindAsync(ICaptureStore captures, OwnerScope scope, string wanted, CancellationToken ct)
    {
        var who = $"{scope.Owner.Provider}:{scope.Owner.UserId}";
        var id = wanted;
        if (wanted.Contains("://", StringComparison.Ordinal) && UrlResolver.Normalize(wanted) is { } url)
        {
            id = await AddressItems.FindAsync(captures, scope, PageAddress.Page(url) ?? PageAddress.Of(url), null, ct)
                ?? throw new Refused($"No item of {who} has this address. An item of another user needs --owner provider:userId.");
        }

        return await captures.GetAsync(scope, id, ct)
            ?? throw new Refused(await captures.GetAsync(id, ct) is null
                ? $"There is no item '{wanted}'."
                : $"The item {id} is not an item of {who}. An item of another user needs --owner provider:userId.");
    }
}
