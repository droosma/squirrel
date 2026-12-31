using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>A thing that a post presents (docs/pipeline-contract.md "Things").</summary>
public sealed record PostThing(string Kind, string Name, string? Maker, string? Said, string? Rating, IReadOnlyList<string> Seen)
{
    public string Status { get; init; } = ToolStatus.None;

    public string? Url { get; init; }

    public string? Title { get; init; }

    public IReadOnlyDictionary<string, object> Details { get; init; } = new Dictionary<string, object>();

    public string? Entity { get; init; }

    public string? EntityName { get; init; }

    public string? EntityMaker { get; init; }

    public string? Text { get; init; }

    public string? Search { get; init; }

    [JsonIgnore]
    public IReadOnlyList<ThingClue> Clues { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Trace { get; init; }
}

/// <summary>
/// Step <c>things</c> (docs/pipeline-contract.md "Things"): the readers give the text of the post, one call recognises the things of all kinds,
/// the finder of each kind gives candidates and one call chooses. In the first release it also writes the old <c>repos</c> result.
/// </summary>
public sealed partial class ThingsStep(IClaudeCli cli, IReadOnlyList<IPostReader> readers, IReadOnlyList<ThingKind> kinds,
    IReadOnlyList<IThingFinder> finders, IKnowledgeStore knowledge, IStepStore steps, IContentStore content, FallbackOwner instanceOwner,
    ClaudeOptions options, TimeProvider time, PostMediaFolder? media = null) : IHandler
{
    public const int MaxThings = 20;

    public const int MaxBlockChars = 8_000;

    public const int MaxSpeechChars = 40_000;

    public const int MaxCandidates = 8;

    public const int MaxEvidence = 1_000;

    public const int MaxPostChars = 2_000;

    public const double ConfirmThreshold = 0.8;

    public const double GuessThreshold = 0.5;

    private const string BookEntity = "book";
    private const int MaxName = 200;
    private const int MaxSaid = 500;
    private const int MaxRating = 40;
    private const int MaxDetails = 12;
    private const int MaxClues = 40;

    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static PromptFile Recognise => PromptFile.Load("things.recognise");

    private static PromptFile Choose => PromptFile.Load("things.choose");

    public string Step => PipelineSteps.Things;

    public string Name => "Things";

    public string Version => (Recognise.Version + Choose.Version + ScreenReader.Prompt.Version + kinds.Sum(k => k.Version) + finders.Sum(f => f.Version)).ToString(CultureInfo.InvariantCulture);

    public string Configuration =>
        $"model={options.Model}\nconfirm={ConfirmThreshold.ToString(CultureInfo.InvariantCulture)}\nguess={GuessThreshold.ToString(CultureInfo.InvariantCulture)}\n"
        + $"recognise={Recognise.SystemText(("kinds", KindsText()))}\nrecogniseSchema={Recognise.Schema}\nchoose={Choose.SystemText()}\nchooseSchema={Choose.Schema}"
        + $"\nscreen={ScreenReader.Prompt.SystemText()}\nscreenSchema={ScreenReader.Prompt.Schema}"
        + string.Concat(kinds.Select(k => $"\nkind={k.Name}\nmax={k.Max}\nfinder={k.Finder}"))
        + string.Concat(finders.Select(f => f.Configuration))
        + PromptFile.ModelOverrides(Recognise, Choose, ScreenReader.Prompt);

    public IReadOnlyList<string> Inputs => [Artifacts.Text];

    public bool CanHandle(CaptureItem item) => item.SourceType is SourceTypes.Instagram or SourceTypes.YouTube;

    private sealed class Run
    {
        public int Calls;
        public List<string> Errors { get; } = [];
        public JsonArray Readers { get; } = [];
        public List<string> Cut { get; } = [];
    }

    private sealed class Stopped(StepOutcome outcome) : Exception
    {
        public StepOutcome Outcome => outcome;
    }

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var run = new Run();
        var startedAt = Now();
        try
        {
            var blocks = await ReadAsync(context, run, cancellationToken);
            var earlier = await EarlierAsync(context.Item.Id, cancellationToken);
            var recognised = blocks.Count > 0 ? await RecogniseAsync(blocks, earlier, run, cancellationToken) : run.Readers.Count > 0 ? null : [];
            if (recognised is null)
            {
                return Outcome(earlier ?? [], run);
            }

            var things = Limit(Merge(recognised));
            things = await FindAndChooseAsync(context, things, blocks, earlier, run, cancellationToken);
            if (run.Readers.Count > 0 && earlier is not null)
            {
                // No match by order here: it would drop an earlier article that no new thing takes the place of.
                var same = SameThings(things, earlier, []);
                List<PostThing> all = [.. things, .. earlier.Where(e => !things.Any(t => IsSame(t, e)) && !same.Values.Any(s => ReferenceEquals(s, e)))];
                var inside = new HashSet<PostThing>(Limit([.. all.OrderBy(t => t.Status == ToolStatus.None)]), ReferenceEqualityComparer.Instance);
                things = all.Where(inside.Contains).ToList();
            }

            // Held over the writes: a merge of users can have moved the item, and the writes are for the owner that it has now.
            await using var hold = await knowledge.HoldItemAsync(context.Item.Id, cancellationToken);
            if (hold is null)
            {
                return StepOutcome.Done(new JsonObject());
            }

            var owner = await instanceOwner.HeldAsync(hold.Owner, cancellationToken);
            await context.ConfirmLeaseAsync(cancellationToken);
            await WriteEntitiesAsync(owner, context.Item.Id, things, cancellationToken);
            await steps.AddAsync(context.Item.Id, ReposResult(things, run, startedAt), cancellationToken);
            return Outcome(things, run);
        }
        catch (Stopped stopped)
        {
            return stopped.Outcome;
        }
    }

    private StepOutcome Outcome(IReadOnlyList<PostThing> things, Run run)
    {
        var result = new JsonObject
        {
            ["things"] = JsonSerializer.SerializeToNode(things, SquirrelJson.Options),
            ["kinds"] = new JsonArray([.. kinds.Select(k => (JsonNode)k.Name)]),
            ["readers"] = run.Readers.DeepClone(),
            ["calls"] = run.Calls,
        };
        if (run.Errors.Count > 0)
        {
            result["error"] = string.Join(" ", run.Errors);
        }

        if (run.Cut.Count > 0)
        {
            result["cut"] = new JsonArray([.. run.Cut.Select(source => (JsonNode)source)]);
        }

        return StepOutcome.Done(result);
    }

    private string Now() => CaptureValidator.FormatTimestamp(time.GetUtcNow());

    private CaptureStep ReposResult(IReadOnlyList<PostThing> things, Run run, string startedAt)
    {
        var tools = new JsonArray();
        foreach (var thing in things.Where(t => t.Kind == ThingKind.Tool))
        {
            var found = thing.Status != ToolStatus.None;
            tools.Add(new JsonObject
            {
                ["name"] = thing.Name,
                ["status"] = thing.Status,
                ["url"] = found ? thing.Url : null,
                ["title"] = found ? thing.Title : null,
            });
        }

        var result = new JsonObject { ["tools"] = tools, ["calls"] = run.Calls };
        if (run.Errors.Count > 0)
        {
            result["error"] = string.Join(" ", run.Errors);
        }

        return new CaptureStep(PipelineSteps.Repos, Name, Version, StepStatus.Done, startedAt, Now(), JsonSerializer.SerializeToElement(result), null);
    }

    private async Task<List<PostBlock>> ReadAsync(PipelineContext context, Run run, CancellationToken ct)
    {
        var item = context.Item;
        string? folder = null;
        Task<PostMedia?>? download = null;
        var source = new PostSource(item, token =>
        {
            if (media is null)
            {
                return Task.FromResult<PostMedia?>(null);
            }

            folder ??= media.Create();
            return download ??= media.DownloadAsync(item, folder, token);
        });
        var blocks = new List<PostBlock>();
        try
        {
            foreach (var reader in readers.Where(r => r.CanRead(item) && r.Source != PostSources.Screen))
            {
                blocks.AddRange(await TryReadAsync(reader, source, run, ct) ?? []);
            }

            blocks.AddRange(await ScreenAsync(context, source, () => download is { IsCompletedSuccessfully: true, Result: not null }, run, ct));
        }
        finally
        {
            if (folder is not null)
            {
                PostMediaFolder.Delete(folder);
            }
        }

        return blocks.Where(b => !string.IsNullOrWhiteSpace(b.Text)).OrderBy(b => SourceOrder(b.Source)).ToList();
    }

    /// <summary>The blocks of the reader, or null when it failed: the other readers still run.</summary>
    private static async Task<IReadOnlyList<PostBlock>?> TryReadAsync(IPostReader reader, PostSource source, Run run, CancellationToken ct)
    {
        try
        {
            return await reader.ReadAsync(source, ct);
        }
        catch (ReaderStoppedException ex)
        {
            throw new Stopped(StepOutcome.Stop(ex.Status, ex.Message));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            run.Readers.Add(new JsonObject { ["source"] = reader.Source, ["error"] = ex.Message });
            run.Errors.Add($"{reader.Source}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The stored blocks of <c>screen</c> when their prompt version is the current one, else a new call that is stored (docs/pipeline-contract.md "Readers").</summary>
    private async Task<IReadOnlyList<PostBlock>> ScreenAsync(PipelineContext context, PostSource source, Func<bool> hasMedia, Run run, CancellationToken ct)
    {
        var stored = await ScreenBlocks.ReadAsync(content, source.Item.Id, ct);
        var version = ScreenReader.Prompt.Version;
        if (stored?.Version == version || readers.FirstOrDefault(r => r.Source == PostSources.Screen && r.CanRead(source.Item)) is not { } reader
            || await TryReadAsync(reader, source, run, ct) is not { } blocks || !hasMedia())
        {
            return stored?.Blocks ?? [];
        }

        await context.ConfirmLeaseAsync(ct);
        await content.SaveAsync(source.Item.Id, Artifacts.Screen, JsonSerializer.Serialize(new ScreenBlocks(version, blocks), SquirrelJson.Options), ct);
        return blocks;
    }

    private static int SourceOrder(string source) => PostSources.InOrder.ToList().IndexOf(source);

    private string KindsText() => string.Join("\n\n", kinds.Select(k => $"Kind \"{k.Name}\" (at most {k.Max}):\n{k.Recognise}"));

    private async Task<List<PostThing>?> RecogniseAsync(IReadOnlyList<PostBlock> blocks, IReadOnlyList<PostThing>? earlier, Run run, CancellationToken ct)
    {
        var nonce = SummaryPrompt.NewNonce();
        var input = new StringBuilder();
        foreach (var block in blocks)
        {
            var source = block.Source.ToUpperInvariant();
            var max = block.Source == PostSources.Speech ? MaxSpeechChars : MaxBlockChars;
            var text = block.Text;
            if (text.Length > max)
            {
                text = text[..max] + "\n[text cut]";
                run.Cut.Add(block.Source);
            }

            input.Append($"<<<{source}-{nonce} START>>>\n{text}\n<<<{source}-{nonce} END>>>\n");
        }

        var answer = await CallAsync(Recognise, input.ToString(), earlier, run, ct, ("kinds", KindsText()));
        return answer is null ? null : ReadThings(answer.Value);
    }

    private async Task<JsonElement?> CallAsync(PromptFile prompt, string stdin, IReadOnlyList<PostThing>? earlier, Run run, CancellationToken ct,
        params (string, string)[] values)
    {
        ClaudeEnvelope envelope;
        try
        {
            run.Calls++;
            var output = await cli.RunAsync(prompt.Arguments(options.Model, values), stdin, options.Timeout, ct);
            envelope = ClaudeOutput.ParseEnvelope(output);
        }
        catch (Exception ex) when (earlier is not null && !ct.IsCancellationRequested)
        {
            run.Errors.Add(ex.Message);
            return null;
        }

        switch (envelope.Kind)
        {
            case ClaudeOutputKind.AuthFailure:
                throw new Stopped(StepOutcome.Stop(StepStatus.BlockedAuth, envelope.Error!));
            case ClaudeOutputKind.QuotaLimit:
                throw new Stopped(StepOutcome.Stop(StepStatus.BlockedQuota, envelope.Error!));
            case ClaudeOutputKind.Error:
                return Failed(envelope.Error!, earlier, run);
        }

        if (envelope.Structured is not { ValueKind: JsonValueKind.Object } structured)
        {
            return Failed("The answer of the model has no structured output.", earlier, run);
        }

        return structured;
    }

    // Without an earlier result there is nothing to keep: the step fails, and the worker tries again.
    private static JsonElement? Failed(string error, IReadOnlyList<PostThing>? earlier, Run run)
    {
        if (earlier is null)
        {
            throw new InvalidOperationException(error);
        }

        run.Errors.Add(error);
        return null;
    }

    private List<PostThing> ReadThings(JsonElement root)
    {
        var things = new List<PostThing>();
        foreach (var o in Objects(root, "things"))
        {
            var kind = AutomaticTags.Text(o, "kind");
            var name = Clean(AutomaticTags.Text(o, "name"), MaxName);
            var seen = o.TryGetProperty("seen", out var array) && array.ValueKind == JsonValueKind.Array
                ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                    .Where(PostSources.InOrder.Contains).Distinct().OrderBy(SourceOrder).ToList()
                : [];
            if (name is null || seen.Count == 0 || kinds.All(k => k.Name != kind))
            {
                continue;
            }

            things.Add(new PostThing(kind!, name, Clean(AutomaticTags.Text(o, "maker"), MaxName), Clean(AutomaticTags.Text(o, "said"), MaxSaid),
                Rating(AutomaticTags.Text(o, "rating")), seen)
            {
                Clues = Objects(o, "clues")
                    .Select(c => (Key: Clean(AutomaticTags.Text(c, "key"), MaxName), Value: Clean(AutomaticTags.Text(c, "value"), MaxName)))
                    .Where(c => c.Key is not null && c.Value is not null)
                    .Select(c => new ThingClue(c.Key!, c.Value!))
                    .Take(MaxClues)
                    .ToList(),
            });
        }

        return things;
    }

    private static IEnumerable<JsonElement> Objects(JsonElement root, string name) => AutomaticTags.Entries(root, name);

    private static string? Clean(string? value, int max) =>
        CaptureValidator.Truncate(new string((value ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim(), max)!.Trim() is { Length: > 0 } text ? text : null;

    private static string? Rating(string? value) => Clean(value, MaxRating) is { } text && !Place().IsMatch(text) ? text : null;

    [GeneratedRegex(@"^(?:(?:#|No\.)\s*[0-9]+\.?|[0-9]+\.)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Place();

    private static bool IsSame(PostThing one, PostThing other) =>
        one.Kind == other.Kind && StoredThing.Key(one.Name) == StoredThing.Key(other.Name)
        && (one.Maker is null || other.Maker is null || StoredThing.Key(one.Maker) == StoredThing.Key(other.Maker));

    private static List<PostThing> Merge(IReadOnlyList<PostThing> entries)
    {
        var groups = new List<List<PostThing>>();
        var merged = new List<PostThing>();
        foreach (var entry in entries)
        {
            var at = merged.FindIndex(m => IsSame(m, entry));
            if (at < 0)
            {
                groups.Add([entry]);
                merged.Add(entry);
                continue;
            }

            groups[at].Add(entry);
            var bySource = groups[at].OrderBy(e => SourceOrder(e.Seen[0])).ToList();
            merged[at] = new PostThing(entry.Kind, bySource[0].Name,
                bySource.Select(e => e.Maker).FirstOrDefault(v => v is not null),
                bySource.Select(e => e.Said).FirstOrDefault(v => v is not null),
                bySource.Select(e => e.Rating).FirstOrDefault(v => v is not null),
                groups[at].SelectMany(e => e.Seen).Distinct().OrderBy(SourceOrder).ToList())
            {
                Clues = bySource.SelectMany(e => e.Clues).Distinct().Take(MaxClues).ToList(),
            };
        }

        return merged;
    }

    private List<PostThing> Limit(IReadOnlyList<PostThing> things)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        return things.Where(t => (counts[t.Kind] = counts.GetValueOrDefault(t.Kind) + 1) <= kinds.First(k => k.Name == t.Kind).Max)
            .Take(MaxThings).ToList();
    }

    private static List<NamedAddress> Addresses(IReadOnlyList<PostBlock> blocks) =>
    [
        .. from block in blocks
           from line in block.Text.Split('\n')
           from Match match in Address().Matches(line)
           select new NamedAddress("https://" + match.Groups["rest"].Value.TrimEnd('.', ',', ';', ':', '!', '?'), line),
    ];

    private async Task<List<PostThing>> FindAndChooseAsync(PipelineContext context, List<PostThing> things, IReadOnlyList<PostBlock> blocks,
        IReadOnlyList<PostThing>? earlier, Run run, CancellationToken ct)
    {
        var addresses = Addresses(blocks);
        var about = new FinderPost(context.Item, context.Summary ?? context.Item.Summary, string.Join("\n\n", blocks.Select(b => b.Text)));
        var answers = new FinderAnswer?[things.Count];
        foreach (var finder in finders)
        {
            var mine = Enumerable.Range(0, things.Count).Where(i => kinds.First(k => k.Name == things[i].Kind).Finder == finder.Name).ToList();
            if (mine.Count == 0)
            {
                continue;
            }

            var wanted = mine.Select(i => ToFind(things[i], addresses, about)).ToList();
            FinderResult result;
            try
            {
                result = await finder.CandidatesAsync(wanted, ct);
            }
            catch (FinderStoppedException ex)
            {
                throw new Stopped(StepOutcome.Stop(ex.Status, ex.Message));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                result = new FinderResult(mine.Select(_ => new FinderAnswer(ToolStatus.None, [], Failed: true)).ToList(), ex.Message);
            }

            run.Calls += result.Calls;
            if (result.Error is { } error)
            {
                run.Errors.Add(error);
            }

            foreach (var (i, answer, thing) in mine.Zip(result.Answers, wanted))
            {
                answers[i] = answer;
                things[i] = things[i] with { Search = finder.SearchAddress(thing) };
            }
        }

        var offered = Enumerable.Range(0, things.Count)
            .Where(i => answers[i] is { Status: null, Candidates.Count: > 0 })
            .ToDictionary(i => i, i => (IReadOnlyList<Candidate>)answers[i]!.Candidates.Take(MaxCandidates).ToList());
        var post = string.Join("\n\n", blocks.Where(b => b.Source == PostSources.Caption).Select(b => b.Text));
        var choices = offered.Count > 0 ? await ChooseAsync(context, post, things, offered, earlier, run, ct) : [];

        var failed = new List<int>();
        for (var i = 0; i < things.Count; i++)
        {
            var thing = things[i];
            var answer = answers[i];
            if (answer is { Failed: true } || (offered.ContainsKey(i) && choices is null))
            {
                failed.Add(i);
            }
            else if (answer is { Status: ToolStatus.Confirmed or ToolStatus.Guess })
            {
                things[i] = Found(thing, answer.Status, answer.Url, answer.Title, answer.Details, answer.Text, answer.Maker, answer.Entity, answer.EntityName);
            }
            else if (choices is not null && choices.TryGetValue(i, out var choice))
            {
                var (candidate, status) = choice;
                things[i] = Found(thing, status, candidate.Url, candidate.Title, candidate.Details, candidate.Text, candidate.Maker, answer!.Entity, candidate.EntityName);
            }
            else
            {
                things[i] = thing with { Url = thing.Search, Details = answer?.Details ?? thing.Details };
            }

            things[i] = things[i] with { Trace = answer?.Trace };
        }

        var same = SameThings(things, earlier ?? [], failed);
        foreach (var i in failed)
        {
            things[i] = Kept(things[i], same.GetValueOrDefault(i));
        }

        return things;
    }

    private static ThingToFind ToFind(PostThing thing, IReadOnlyList<NamedAddress> addresses, FinderPost post) =>
        new(thing.Kind, thing.Name, thing.Maker, thing.Said, addresses) { Clues = thing.Clues, Post = post };

    private static PostThing Found(PostThing thing, string status, string? url, string? title, IReadOnlyDictionary<string, object>? details,
        string? text, string? maker, string? entity, string? entityName)
    {
        var confirmed = status == ToolStatus.Confirmed;
        return thing with
        {
            Status = status,
            Url = url,
            Title = title,
            Details = confirmed && details is not null ? details.Take(MaxDetails).ToDictionary(d => d.Key, d => d.Value) : new Dictionary<string, object>(),
            Text = confirmed ? text : null,
            Maker = thing.Maker ?? (confirmed ? maker : null),
            Entity = entity,
            EntityName = entityName,
            EntityMaker = maker,
        };
    }

    /// <summary>
    /// The earlier thing that each new one is (docs/pipeline-contract.md "Same thing"). Only the things at <paramref name="open"/> take one of
    /// a kind with a free name by its order.
    /// </summary>
    private Dictionary<int, PostThing> SameThings(IReadOnlyList<PostThing> things, IReadOnlyList<PostThing> earlier, IEnumerable<int> open)
    {
        var same = new Dictionary<int, PostThing>();
        for (var i = 0; i < things.Count; i++)
        {
            if (earlier.Where(e => IsSame(e, things[i])).OrderBy(e => e.Status == ToolStatus.None).FirstOrDefault() is { } named)
            {
                same[i] = named;
            }
        }

        bool Free(PostThing old, int i) => old.Kind == things[i].Kind && !things.Any(t => IsSame(t, old)) && !same.Values.Any(s => ReferenceEquals(s, old));

        var renamed = Enumerable.Range(0, things.Count).Where(i => kinds.First(k => k.Name == things[i].Kind).FreeName).ToList();
        foreach (var i in renamed.Where(i => !same.ContainsKey(i) && things[i].Url is not null))
        {
            if (earlier.FirstOrDefault(e => Free(e, i) && e.Url == things[i].Url) is { } addressed)
            {
                same[i] = addressed;
            }
        }

        foreach (var i in open.Intersect(renamed).Where(i => !same.ContainsKey(i)))
        {
            if (earlier.FirstOrDefault(e => e.Status != ToolStatus.None && Free(e, i)) is { } next)
            {
                same[i] = next;
            }
        }

        return same;
    }

    private static PostThing Kept(PostThing thing, PostThing? earlier) =>
        earlier is { Status: ToolStatus.Confirmed or ToolStatus.Guess } old
            ? thing with
            {
                Status = old.Status,
                Url = old.Url,
                Title = old.Title,
                Details = old.Details,
                Entity = old.Entity,
                EntityName = old.EntityName,
                EntityMaker = old.EntityMaker,
                Text = old.Text,
                Maker = thing.Maker ?? old.Maker,
            }
            : thing with { Url = thing.Search };

    private async Task<Dictionary<int, (Candidate, string)>?> ChooseAsync(PipelineContext context, string post, IReadOnlyList<PostThing> things,
        IReadOnlyDictionary<int, IReadOnlyList<Candidate>> offered, IReadOnlyList<PostThing>? earlier, Run run, CancellationToken ct)
    {
        var posted = await PostDate.OfAsync(content, context.Item, ct);
        var nonce = SummaryPrompt.NewNonce();
        var input = JsonSerializer.Serialize(new
        {
            summary = context.Summary ?? context.Item.Summary,
            post = post.Length == 0 ? null : post.Length > MaxPostChars ? post[..MaxPostChars] : post,
            postDate = posted?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            things = offered.Select(o => new
            {
                id = o.Key,
                kind = things[o.Key].Kind,
                name = things[o.Key].Name,
                maker = things[o.Key].Maker,
                said = things[o.Key].Said,
                candidates = o.Value.Select(c => new
                {
                    url = c.Url,
                    title = c.Title,
                    evidence = c.Evidence.Length > MaxEvidence ? c.Evidence[..MaxEvidence] : c.Evidence,
                }),
            }),
        }, PlainJson);
        if (await CallAsync(Choose, $"<<<THINGS-{nonce} START>>>\n{input}\n<<<THINGS-{nonce} END>>>\n", earlier, run, ct) is not { } answer)
        {
            return null;
        }

        var choices = new Dictionary<int, (Candidate, string)>();
        var seen = new HashSet<int>();
        foreach (var o in Objects(answer, "choices"))
        {
            if (!o.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var index)
                || !offered.TryGetValue(index, out var list) || !seen.Add(index))
            {
                continue;
            }

            var url = AutomaticTags.Text(o, "candidate");
            var confidence = o.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 0;
            var candidate = list.FirstOrDefault(x => x.Url.Equals(url, StringComparison.OrdinalIgnoreCase));
            if (candidate is not null && confidence >= GuessThreshold)
            {
                choices[index] = (candidate, confidence >= ConfirmThreshold ? ToolStatus.Confirmed : ToolStatus.Guess);
            }
        }

        return choices;
    }

    private async Task WriteEntitiesAsync(KnowledgeOwner owner, string itemId, IReadOnlyList<PostThing> things, CancellationToken ct)
    {
        foreach (var thing in things.Where(t => t.Status != ToolStatus.None && t.Url is not null && t.Entity is not null))
        {
            var entity = thing.Entity == BookEntity
                ? await BookEntityAsync(owner, thing, ct)
                : (await NamedAsync(owner, thing.EntityName ?? thing.Name, ct)).OrderByDescending(e => e.Type == thing.Entity).FirstOrDefault()
                    ?? await knowledge.UpsertEntityAsync(owner, thing.Entity!, thing.EntityName ?? thing.Name, [], ct);
            if (entity is null)
            {
                continue;
            }

            await knowledge.AddLinkAsync(owner, new KnowledgeLink("item-entity", itemId, entity.Id, "model", itemId), ct);
            // Items share entities by name: the guess of one item never replaces the confirmed address of another.
            if (thing.Status == ToolStatus.Confirmed
                || await knowledge.GetEntityAsync(owner, entity.Id, ct) is not { Status: EntityStatus.Confirmed, Url: not null })
            {
                await knowledge.SetEntityCheckAsync(owner, entity.Id, thing.Url,
                    thing.Status == ToolStatus.Confirmed ? EntityStatus.Confirmed : EntityStatus.Unconfirmed, ct);
            }
        }
    }

    private async Task<IReadOnlyList<KnowledgeEntity>> NamedAsync(KnowledgeOwner owner, string name, CancellationToken ct) =>
        (await knowledge.FindEntityCandidatesAsync(owner, name, 20, ct))
            .Where(e => KnowledgeModel.Key(e.Name) == KnowledgeModel.Key(name)
                || e.Aliases.Any(a => KnowledgeModel.Key(a) == KnowledgeModel.Key(name)))
            .ToList();

    /// <summary>
    /// The entity of one book (docs/pipeline-contract.md "The entity of a book"): of type <c>book</c>, by title and author, never by the
    /// address alone. A confirmed thing merges the entities of its book. Null when another book has the title and no author tells them apart.
    /// </summary>
    private async Task<KnowledgeEntity?> BookEntityAsync(KnowledgeOwner owner, PostThing thing, CancellationToken ct)
    {
        var title = thing.EntityName ?? thing.Name;
        var confirmed = thing.Status == ToolStatus.Confirmed;
        string[] titles = confirmed && KnowledgeModel.Key(thing.Name) != KnowledgeModel.Key(title) ? [title, thing.Name] : [title];
        var makers = new[] { thing.EntityMaker, thing.Maker }.OfType<string>().ToList();

        var found = new Dictionary<string, KnowledgeEntity>(StringComparer.Ordinal);
        foreach (var prefix in titles.SelectMany(BookFinder.Spellings).Distinct().SelectMany(t => new[] { t, $"{t} by ", $"{t} (" }))
        {
            foreach (var e in await knowledge.FindEntityCandidatesAsync(owner, prefix, 20, ct))
            {
                if (e.Type == BookEntity)
                {
                    found[e.Id] = e;
                }
            }
        }

        var same = new List<KnowledgeEntity>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in found.Values)
        {
            var keys = e.Aliases.Prepend(e.Name).Select(BookFinder.TitleKey).ToList();
            var has = titles.Where(t => keys.Contains(BookFinder.TitleKey(t))).ToList();
            var authors = titles.SelectMany(t => keys.Select(k => AuthorAfter(k, BookFinder.TitleKey(t)))).OfType<string>().ToList();
            if (has.Count == 0 && authors.Count == 0)
            {
                continue;
            }

            if (IsSameBook(e, authors, makers, thing.Url))
            {
                same.Add(e);
            }
            else
            {
                taken.UnionWith(has);
            }
        }

        var existing = same.OrderByDescending(e => BookFinder.TitleKey(e.Name) == BookFinder.TitleKey(title))
            .ThenBy(e => e.Name, StringComparer.Ordinal).FirstOrDefault();
        var maker = makers.FirstOrDefault();
        var name = existing?.Name ?? title;
        if (existing is null && taken.Contains(title))
        {
            if (maker is null)
            {
                return null;
            }

            name = $"{title} ({maker})";
        }

        var aliases = new List<string>();
        if (confirmed)
        {
            foreach (var other in same.Where(e => e.Id != existing?.Id))
            {
                await knowledge.MergeEntityAsync(owner, other.Id, existing!.Id, ct);
            }

            aliases.AddRange(titles.Where(t => !taken.Contains(t)));
            if (maker is not null)
            {
                aliases.Add($"{title} by {maker}");
            }
        }

        return await knowledge.UpsertEntityAsync(owner, BookEntity, name, aliases, ct);
    }

    internal static string? AuthorAfter(string key, string title) =>
        key.StartsWith($"{title} by ", StringComparison.Ordinal) ? key[(title.Length + 4)..]
        : key.StartsWith($"{title} (", StringComparison.Ordinal) && key.EndsWith(')') ? key[(title.Length + 2)..^1]
        : null;

    private static bool IsSameBook(KnowledgeEntity entity, IReadOnlyList<string> authors, IReadOnlyList<string> makers, string? url)
    {
        if (entity.Url is not null && entity.Url == url)
        {
            return true;
        }

        if (authors.Count > 0 && makers.Count > 0)
        {
            return authors.Any(a => makers.Any(m => BookFinder.SameAuthor(m, a)));
        }

        return entity.Status != EntityStatus.Confirmed || entity.Url is null || BookFinder.IsReplaceable(entity.Url);
    }

    /// <summary>The earlier things of the post (docs/pipeline-contract.md "Things", "Failure"), or null when it has none.</summary>
    private async Task<IReadOnlyList<PostThing>?> EarlierAsync(string itemId, CancellationToken ct)
    {
        var all = await steps.ListAsync(itemId, ct);
        var done = all.Where(s => s.Status == StepStatus.Done).ToList();
        CaptureStep? latest = null;
        List<PostThing>? things = null;
        foreach (var step in done.Where(s => s.Step == PipelineSteps.Things).Reverse())
        {
            if (step.Result is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("things", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                (latest, things) = (step, array.Deserialize<List<PostThing>>(SquirrelJson.Options));
                break;
            }
        }

        things ??= ToolInfo.FromResult(done.LastOrDefault(s => s.Step == PipelineSteps.Repos)?.Result)
            ?.Select(t => new PostThing(ThingKind.Tool, t.Name, null, null, null, [])
            {
                Status = t.Status,
                Url = t.Url,
                Title = t.Title,
            }).ToList();

        var articles = StoredThing.ReplacesArticles(latest) ? [] : OldArticles(all.LastOrDefault(s => s.Step == PipelineSteps.Articles));
        return articles.Count > 0 ? [.. things ?? [], .. articles] : things;
    }

    /// <summary>The articles of an <c>articles</c> result of an earlier release that have an address.</summary>
    private static List<PostThing> OldArticles(CaptureStep? step) =>
        step is not { Status: StepStatus.Done } ? []
        : (from entry in AutomaticTags.Entries(step.Result, "articles")
           let name = AutomaticTags.Text(entry, "about")
           let status = AutomaticTags.Text(entry, "status")
           let url = AutomaticTags.Text(entry, "url")
           where name is not null && url is not null && status is ToolStatus.Confirmed or ToolStatus.Guess
           select new PostThing(StoredThing.ArticleKind, name, null, null, null, [])
           {
               Status = status,
               Url = url,
               Title = AutomaticTags.Text(entry, "title"),
               Details = entry.TryGetProperty("facts", out var facts)
                   ? new Dictionary<string, object> { ["facts"] = facts.Clone() }
                   : new Dictionary<string, object>(),
           }).ToList();

    [GeneratedRegex(@"(?<![\p{L}\p{N}.@-])(?:https?://)?(?<rest>(?:[a-z0-9-]+\.)+[a-z]{2,}/[^\s""'<>()\[\]]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
