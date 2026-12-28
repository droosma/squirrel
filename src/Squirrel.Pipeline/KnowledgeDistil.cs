using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Distil v1 (D83; docs/design/knowledge-graph.md 3.2, 4.1, 4.2): one structured Claude Code call per item for topics, entities, tools, claims and questions,
/// and a second small call only when known entities are candidates for an extracted one. Every model string is validated before it is stored.
/// An auth failure gives blocked-auth, a usage limit gives blocked-quota; both come before any write. Any other CLI failure throws, so the worker retries.
/// </summary>
public sealed partial class KnowledgeDistil(IClaudeCli cli, IKnowledgeStore knowledge, FallbackOwner instanceOwner, ClaudeOptions options,
    IResearchStore research, IProcessingQueue queue, ILogger<KnowledgeDistil> log) : IHandler
{
    /// <summary>The page text goes to the model cut to this many characters.</summary>
    public const int MaxTextChars = 8_000;

    public const int MaxTopics = 3;
    public const int MaxQuestions = 5;
    public const int MaxClaims = 10;
    public const int MaxEntities = 10;
    public const int MaxTools = ToolInfo.MaxTools;
    public const int MaxHintLength = 100;
    public const int MaxCandidates = 5;
    public const int MaxStringLength = 200;
    public const int MaxArticles = 2;
    public const int MaxSites = 3;
    public const int MaxNames = 4;
    public const int MaxSearches = 3;
    public const int MaxFacts = 5;
    public const int MaxSearchLength = 100;
    private const int MaxTopicsInPrompt = 100;

    /// <summary>A choice of a candidate at or above this confidence adds an alias; below it, the choice is a proposal (a same-as link).</summary>
    public const double MergeThreshold = 0.8;

    public string Step => PipelineSteps.Distil;

    public string Name => "KnowledgeDistil";

    private static PromptFile Extract => PromptFile.Load("distil.extract");

    private static PromptFile Resolve => PromptFile.Load("distil.resolve");

    /// <summary>The handler version. The backfill queues an item whose latest distil result has another version (D94).</summary>
    public static readonly string CurrentVersion = PromptFile.HandlerVersion(Extract, Resolve);

    public string Version => CurrentVersion;

    public string Configuration =>
        $"model={options.Model}\nmaxTextChars={MaxTextChars}\nmaxCandidates={MaxCandidates}\nmergeThreshold={MergeThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n"
        + $"extractPrompt={Extract.SystemText()}\nextractSchema={Extract.Schema}\nresolvePrompt={Resolve.SystemText()}\nresolveSchema={Resolve.Schema}"
        + PromptFile.ModelOverrides(Extract, Resolve);

    public IReadOnlyList<string> Inputs => [Artifacts.Text, Artifacts.Title];

    public IReadOnlyList<string> Outputs => [Artifacts.Tools, Artifacts.Articles];

    public bool CanHandle(CaptureItem item) => true;

    /// <summary>The item text cut to <see cref="MaxTextChars"/>, then the excerpts of the followed pages (D90, D91). All of it goes into the untrusted page block.</summary>
    private static string PageWithFollowed(string text, string? followedJson)
    {
        var page = new StringBuilder(text.Length > MaxTextChars ? text[..MaxTextChars] + "\n[text cut]" : text);
        IReadOnlyList<FollowedLink> followed;
        try
        {
            followed = followedJson is null ? [] : JsonSerializer.Deserialize<List<FollowedLink>>(followedJson, SquirrelJson.Options) ?? [];
        }
        catch (JsonException)
        {
            followed = [];
        }

        foreach (var link in followed.Where(l => l.Error is null && !string.IsNullOrWhiteSpace(l.Excerpt)))
        {
            page.Append($"\n\n[Linked page {link.FinalUrl ?? link.Url}] {link.Title}\n{link.Excerpt}");
        }

        return page.ToString();
    }

    private sealed record Topic(string Name, bool FromNote, string Kind = "topic");

    private sealed record Entity(string Name, string Type);

    private sealed record Tool(string Name, string? Hint);

    private sealed record Claim(string Text, string? Quote, string? EntityName);

    private sealed record Decision(string Candidate, double Confidence);

    /// <summary>The tally of the calls of one run.</summary>
    private sealed class Usage
    {
        public int Calls;
        public int CharsIn;
        public int CharsOut;
        public string? Model;
    }

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var item = context.Item;
        var owner = instanceOwner.Current.For(item);
        var text = context.Text ?? throw new InvalidOperationException("The distil step needs extracted text.");
        var summary = context.Summary ?? item.Summary ?? throw new InvalidOperationException("The distil step needs a summary.");
        var topics = await knowledge.ListTopicsAsync(owner, null, cancellationToken);
        var nonce = SummaryPrompt.NewNonce();
        var usage = new Usage();

        var extractInput = $"<<<SUMMARY-{nonce} START>>>\n{summary}\n<<<SUMMARY-{nonce} END>>>\n"
            + SummaryPrompt.Input(item.Url, context.Title, PageWithFollowed(text, context.Get(Artifacts.Followed)), int.MaxValue, nonce, item.Note);
        var existing = JsonSerializer.Serialize(topics.Select(t => t.Topic.Name).Take(MaxTopicsInPrompt), PlainJson);
        var (extracted, stop) = await CallAsync(Extract.Arguments(options.Model, ("topics", existing)), extractInput, usage, cancellationToken);
        if (stop is not null)
        {
            return stop;
        }

        var picked = ReadTopics(extracted!.Value, item.Note);
        var listed = ReadEntities(extracted.Value);
        var tools = ReadTools(extracted.Value);
        var entities = listed.Take(MaxEntities).ToList();
        // Each tool is also an entity (D133). The entity cap does not drop one, and one the model did not list is a project.
        var toolEntities = tools.Select(t => EntityFor(t, entities) ?? EntityFor(t, listed) ?? new Entity(t.Name, "project")).ToList();
        entities.AddRange(toolEntities.Where(e => !entities.Contains(e)));
        var claims = ReadClaims(extracted.Value);
        var questions = ReadStrings(extracted.Value, "questions").Where(q => !UrlPattern().IsMatch(q)).Take(MaxQuestions).ToList();

        var candidates = new Dictionary<Entity, IReadOnlyList<KnowledgeEntity>>();
        foreach (var entity in entities)
        {
            var found = await knowledge.FindEntityCandidatesAsync(owner, entity.Name, MaxCandidates, cancellationToken);
            if (found.Count > 0)
            {
                candidates[entity] = found;
            }
        }

        var decisions = new Dictionary<string, Decision>(StringComparer.Ordinal);
        if (candidates.Count > 0)
        {
            var list = candidates.Select(c => new
            {
                name = c.Key.Name,
                type = c.Key.Type,
                candidates = c.Value.Select(e => new { id = e.Id, name = e.Name, type = e.Type, aliases = e.Aliases }),
            });
            var resolveInput = $"<<<SUMMARY-{nonce} START>>>\n{summary}\n<<<SUMMARY-{nonce} END>>>\n"
                + $"<<<ENTITIES-{nonce} START>>>\n{JsonSerializer.Serialize(list, PlainJson)}\n<<<ENTITIES-{nonce} END>>>\n";
            var (resolved, resolveStop) = await CallAsync(Resolve.Arguments(options.Model), resolveInput, usage, cancellationToken);
            if (resolveStop is not null)
            {
                return resolveStop;
            }

            foreach (var r in Objects(resolved!.Value, "resolutions"))
            {
                if (Text(r, "name") is { Length: > 0 } name && Text(r, "candidate") is { } candidate)
                {
                    decisions[name] = new Decision(candidate, r.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 0);
                }
            }
        }

        // Every model call is done: from here on the step only writes.
        // The item can be gone by now, with everything its user owns (D116). Topics and entities hang on no item,
        // so the step holds the item until its last write: a delete of the user waits, and then removes them too.
        await using var hold = await knowledge.HoldItemAsync(item.Id, cancellationToken);
        if (hold is null)
        {
            return StepOutcome.Done(new JsonObject());
        }

        // A merge of users can have moved the item: write for the owner that it has now, with the topics of that one.
        if (await instanceOwner.HeldAsync(hold.Owner, cancellationToken) is var held && held != owner)
        {
            (owner, topics) = (held, await knowledge.ListTopicsAsync(held, null, cancellationToken));
        }

        // Backstop: a project entity the owner names in the note is a project topic, even when the model gave no topic for it.
        var squashedNote = Squash(item.Note ?? "");
        foreach (var entity in entities.Where(e => e.Type == "project" && Squash(e.Name).Length > 0 && squashedNote.Contains(Squash(e.Name), StringComparison.Ordinal)))
        {
            var name = TagRules.Normalize(entity.Name);
            var at = picked.FindIndex(t => TagRules.VariantKey(t.Name) == TagRules.VariantKey(name));
            if (at >= 0)
            {
                picked[at] = picked[at] with { FromNote = true, Kind = "project" };
            }
            else if (name.Length > 0)
            {
                picked.Add(new Topic(name, true, "project"));
            }
        }

        var topicResults = new JsonArray();
        var topicIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var topic in picked)
        {
            if (await LinkTopicAsync(owner, item.Id, topic, topics, cancellationToken) is { } written)
            {
                topicResults.Add(written.Result);
                topicIds[TagRules.VariantKey(topic.Name)] = written.TopicId;
            }
        }

        var entityResults = new JsonArray();
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var storedIds = new Dictionary<Entity, string>();
        foreach (var entity in entities)
        {
            var (stored, resolution) = await StoreEntityAsync(owner, item.Id, entity, candidates.GetValueOrDefault(entity), decisions.GetValueOrDefault(entity.Name), cancellationToken);
            ids[KnowledgeModel.Key(entity.Name)] = stored.Id;
            storedIds[entity] = stored.Id;
            entityResults.Add(new JsonObject { ["name"] = stored.Name, ["type"] = stored.Type, ["resolution"] = resolution });
            if (entity.Type == "project" && topicIds.TryGetValue(TagRules.VariantKey(TagRules.Normalize(entity.Name)), out var topicId) && picked.Any(t => t.Kind == "project" && t.FromNote && TagRules.VariantKey(t.Name) == TagRules.VariantKey(TagRules.Normalize(entity.Name))))
            {
                await knowledge.AddLinkAsync(owner, new KnowledgeLink("entity-topic", stored.Id, topicId, "owner", item.Id), cancellationToken);
            }
        }

        var known = (await knowledge.ListClaimsAsync(owner, item.Id, cancellationToken)).Select(c => c.Text).ToHashSet(StringComparer.Ordinal);
        foreach (var claim in claims.Where(c => known.Add(c.Text)))
        {
            var subject = claim.EntityName is null ? null : ids.GetValueOrDefault(KnowledgeModel.Key(claim.EntityName));
            await knowledge.AddClaimAsync(owner, item.Id, claim.Text, claim.Quote, subject, cancellationToken);
        }

        var presented = tools.Select((t, i) => new FoundTool(t.Name, storedIds[toolEntities[i]], t.Hint)).ToList();
        context.Set(Artifacts.Tools, JsonSerializer.Serialize(presented, SquirrelJson.Options));
        var articles = item.SourceType is SourceTypes.Instagram or SourceTypes.YouTube ? ReadArticles(extracted.Value, text) : [];
        context.Set(Artifacts.Articles, JsonSerializer.Serialize(articles, SquirrelJson.Options));

        // After every write, so the run sees the new link.
        await RenewResearchAsync(owner, topicIds.Values.ToHashSet(StringComparer.Ordinal), cancellationToken);

        return StepOutcome.Done(new JsonObject
        {
            ["topics"] = topicResults,
            ["entities"] = entityResults,
            ["claims"] = claims.Count,
            ["questions"] = new JsonArray(questions.Select(q => (JsonNode)q).ToArray()),
            ["model"] = usage.Model ?? (options.Model.Length == 0 ? null : options.Model),
            ["calls"] = usage.Calls,
            ["charsIn"] = usage.CharsIn,
            ["charsOut"] = usage.CharsOut,
        });
    }

    /// <summary>Asks for a run of each running research on these topics (docs/pipeline-contract.md "Renewal").</summary>
    private async Task RenewResearchAsync(KnowledgeOwner owner, HashSet<string> topicIds, CancellationToken cancellationToken)
    {
        foreach (var running in (await research.ListAsync(owner, cancellationToken)).Where(r => !r.Stopped && topicIds.Contains(r.TopicId)))
        {
            // The store marks the run as queued, so a shutdown must not come between the mark and the job.
            if (!await research.RequestRunAsync(running.Id, CancellationToken.None))
            {
                continue;
            }

            try
            {
                await queue.EnqueueAsync(ResearchJobs.Run(running.Id),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Research {ResearchId}: the run could not be queued.", running.Id);
                await research.FailRunAsync(running.Id, "The research could not be queued.", null, CancellationToken.None);
            }
        }
    }

    /// <summary>One CLI call. A stop outcome for an auth failure or usage limit; any other failure throws.</summary>
    private async Task<(JsonElement? Structured, StepOutcome? Stop)> CallAsync(IReadOnlyList<string> arguments, string stdin, Usage usage, CancellationToken cancellationToken)
    {
        var output = await cli.RunAsync(arguments, stdin, options.Timeout, cancellationToken);
        usage.Calls++;
        usage.CharsIn += arguments.Sum(a => a.Length) + stdin.Length;
        usage.CharsOut += output.Stdout.Length;
        var envelope = ClaudeOutput.ParseEnvelope(output);
        usage.Model ??= envelope.Model;
        return envelope.Kind switch
        {
            ClaudeOutputKind.AuthFailure => (null, StepOutcome.Stop(StepStatus.BlockedAuth, envelope.Error!)),
            ClaudeOutputKind.QuotaLimit => (null, StepOutcome.Stop(StepStatus.BlockedQuota, envelope.Error!)),
            ClaudeOutputKind.Error => throw new InvalidOperationException(envelope.Error),
            _ => (envelope.Structured, null),
        };
    }

    /// <summary>Links the item to the topic: an existing one (case, hyphen, plural) or a new topic in state proposed. Null when the topic cannot be stored.</summary>
    private async Task<(JsonObject Result, string TopicId)?> LinkTopicAsync(KnowledgeOwner owner, string itemId, Topic topic, IReadOnlyList<KnowledgeTopicSummary> existing, CancellationToken cancellationToken)
    {
        var key = TagRules.VariantKey(topic.Name);
        var match = existing.Select(t => t.Topic).FirstOrDefault(t => TagRules.VariantKey(TagRules.Normalize(t.Name)) == key);
        var created = match is null;
        match ??= await knowledge.CreateTopicAsync(owner, topic.Name, topic.Kind, "proposed", null, null, cancellationToken)
            ?? (await knowledge.ListTopicsAsync(owner, null, cancellationToken)).Select(t => t.Topic).FirstOrDefault(t => KnowledgeModel.Key(t.Name) == KnowledgeModel.Key(topic.Name));
        if (match is null)
        {
            return null;
        }

        await knowledge.AddLinkAsync(owner, new KnowledgeLink("item-topic", itemId, match.Id, topic.FromNote ? "owner" : "model", itemId), cancellationToken);
        return (new JsonObject { ["name"] = match.Name, ["state"] = match.State, ["existing"] = !created }, match.Id);
    }

    /// <summary>
    /// Stores the entity and links the item to it. A chosen candidate of the same type at or above <see cref="MergeThreshold"/> gets the name as an alias;
    /// below it, the entity stays separate and a same-as link proposes the merge. A candidate that was not offered, or has another type, is ignored.
    /// </summary>
    private async Task<(KnowledgeEntity Entity, string Resolution)> StoreEntityAsync(
        KnowledgeOwner owner, string itemId, Entity entity, IReadOnlyList<KnowledgeEntity>? offered, Decision? decision, CancellationToken cancellationToken)
    {
        var candidate = decision is null ? null : offered?.FirstOrDefault(c => c.Id == decision.Candidate && c.Type == entity.Type);
        KnowledgeEntity stored;
        var resolution = "new";
        if (candidate is not null && decision!.Confidence >= MergeThreshold)
        {
            stored = await knowledge.UpsertEntityAsync(owner, entity.Type, candidate.Name, [entity.Name], cancellationToken);
            resolution = "merged";
        }
        else
        {
            stored = await knowledge.UpsertEntityAsync(owner, entity.Type, entity.Name, [], cancellationToken);
            if (candidate is not null && candidate.Id != stored.Id)
            {
                await knowledge.AddLinkAsync(owner, new KnowledgeLink("same-as", stored.Id, candidate.Id, "model", itemId, Math.Clamp(decision!.Confidence, 0, 1)), cancellationToken);
                resolution = "proposed";
            }
        }

        await knowledge.AddLinkAsync(owner, new KnowledgeLink("item-entity", itemId, stored.Id, "model", itemId), cancellationToken);
        return (stored, resolution);
    }

    private static List<Topic> ReadTopics(JsonElement root, string? note)
    {
        var squashedNote = Squash(note ?? "");
        var topics = new List<Topic>();
        foreach (var o in Objects(root, "topics"))
        {
            var name = TagRules.Normalize(Clean(Text(o, "name")));
            if (name.Length > 0 && topics.All(t => TagRules.VariantKey(t.Name) != TagRules.VariantKey(name)))
            {
                // The model says the owner named it; the note must hold the name.
                var fromNote = o.TryGetProperty("fromNote", out var f) && f.ValueKind == JsonValueKind.True && squashedNote.Contains(Squash(name), StringComparison.Ordinal);
                topics.Add(new Topic(name, fromNote, fromNote && Text(o, "kind") == "project" ? "project" : "topic"));
            }
        }

        return topics.Take(MaxTopics).ToList();
    }

    private static List<Entity> ReadEntities(JsonElement root)
    {
        var entities = new List<Entity>();
        foreach (var o in Objects(root, "entities"))
        {
            var name = Clean(Text(o, "name"));
            var type = Text(o, "type") ?? "";
            if (name.Length > 0 && KnowledgeModel.EntityTypes.Contains(type) && entities.All(e => e.Type != type || KnowledgeModel.Key(e.Name) != KnowledgeModel.Key(name)))
            {
                entities.Add(new Entity(name, type));
            }
        }

        return entities;
    }

    /// <summary>The tools in text order: blank names go, names that differ only in case are one, at most <see cref="MaxTools"/>.</summary>
    private static List<Tool> ReadTools(JsonElement root) =>
        Objects(root, "tools")
            .Select(o => new Tool(Clean(Text(o, "name")), NullIfEmpty(CaptureValidator.Truncate(Clean(Text(o, "hint")), MaxHintLength)!.Trim())))
            .Where(t => t.Name.Length > 0)
            .DistinctBy(t => KnowledgeModel.Key(t.Name))
            .Take(MaxTools)
            .ToList();

    /// <summary>The clues of the articles that the item presents (D910). A site is a host name; an IP address is none.</summary>
    private static List<ArticleClue> ReadArticles(JsonElement root, string text) =>
        Objects(root, "articles")
            .Select(o => new ArticleClue(
                Clean(Text(o, "about")),
                Clean(Text(o, "publisher")),
                ReadStrings(o, "sites").Select(Site).OfType<string>().Distinct().Take(MaxSites).ToList(),
                ReadStrings(o, "searches").Select(s => CaptureValidator.Truncate(s, MaxSearchLength)!.Trim())
                    .Where(s => !s.Contains("://", StringComparison.Ordinal) && !s.Contains('@')).Distinct().Take(MaxSearches).ToList(),
                ReadStrings(o, "facts").Distinct().Take(MaxFacts).ToList(),
                ReadStrings(o, "heard").Select(Site).OfType<string>().Distinct().Where(host => Writes(text, host)).Take(MaxSites).ToList(),
                ReadStrings(o, "names").Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxNames).ToList()))
            .Where(a => a.About.Length > 0)
            .Take(MaxArticles)
            .ToList();

    /// <summary>The text writes the host, not only a longer name that holds it.</summary>
    private static bool Writes(string text, string host) =>
        Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}-]){Regex.Escape(host)}(?![\p{{L}}\p{{N}}-]|\.[\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? Site(string value)
    {
        var text = value.Contains("://", StringComparison.Ordinal) ? value : "https://" + value;
        if (value.Contains('@') || !Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.HostNameType != UriHostNameType.Dns)
        {
            return null;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host.Contains('.') ? host : null;
    }

    /// <summary>The entity with the name of the tool: a project before another type. Null when there is none.</summary>
    private static Entity? EntityFor(Tool tool, IReadOnlyList<Entity> entities) =>
        entities.Where(e => KnowledgeModel.Key(e.Name) == KnowledgeModel.Key(tool.Name)).OrderByDescending(e => e.Type == "project").FirstOrDefault();

    private static List<Claim> ReadClaims(JsonElement root)
    {
        var claims = new List<Claim>();
        foreach (var o in Objects(root, "claims"))
        {
            var text = Clean(Text(o, "text"));
            if (text.Length > 0 && claims.All(c => c.Text != text))
            {
                claims.Add(new Claim(text, NullIfEmpty(Clean(Text(o, "quote"))), NullIfEmpty(Clean(Text(o, "entity")))));
            }
        }

        return claims.Take(MaxClaims).ToList();
    }

    private static IEnumerable<string> ReadStrings(JsonElement root, string name) =>
        root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => Clean(e.GetString())).Where(s => s.Length > 0)
            : [];

    private static IEnumerable<JsonElement> Objects(JsonElement root, string name) =>
        root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A model string as one trimmed line of plain text, at most <see cref="MaxStringLength"/> characters. Blank gives "".</summary>
    private static string Clean(string? value) =>
        CaptureValidator.Truncate(new string((value ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim(), MaxStringLength)!.Trim();

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    /// <summary>Lower-case letters and digits only, so "Free-Range" and "freerange" are the same.</summary>
    private static string Squash(string text) => new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"https?://|www\.", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();
}
