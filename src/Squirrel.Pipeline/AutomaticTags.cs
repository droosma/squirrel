using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// The tags of an item that needs no tap (D136, docs/pipeline-contract.md "Automatic tags"): an item with things and a found item.
/// The <c>found</c> step calls it at most once for each item.
/// </summary>
internal sealed class AutomaticTags(ICaptureStore items, IStepStore steps, IKnowledgeStore knowledge, IReadOnlyList<ThingKind> kinds)
{
    private const int MaxSuggested = 3;

    /// <summary>
    /// Adds the tags after those of the user, up to the tag limit. False when nothing is applied: the item has no things and is no found
    /// item, its latest summary is not done, or there is no tag to take. Then a later run tries again.
    /// </summary>
    public async Task<bool> ApplyAsync(CaptureItem item, KnowledgeOwner owner, OwnerScope scope, CancellationToken cancellationToken)
    {
        var names = await ThingNamesAsync(item.Id, cancellationToken);
        var isFound = item.Client == FoundItems.Client;
        if (names.Count == 0 && !isFound)
        {
            return false;
        }

        // Tags are applied once, so the thing names wait for the suggestions.
        var latest = await steps.LatestStepsAsync([item.Id], PipelineSteps.Summarise, cancellationToken);
        if (!latest.TryGetValue(item.Id, out var summary) || summary.Status != StepStatus.Done)
        {
            return false;
        }

        if (isFound)
        {
            names.InsertRange(0, await ViaAsync(item.Id, owner, cancellationToken));
        }

        var suggested = SuggestedTag.FromResult(summary.Result) ?? [];

        var match = SummaryPrompt.ExistingTagMatcher((await items.ListTagsAsync(scope, cancellationToken)).Select(t => t.Tag).ToList());
        List<string> Matched(IEnumerable<string> raw) =>
            raw.Select(TagRules.Normalize).Where(t => t.Length > 0).Select(t => match(t) ?? t).DistinctBy(TagRules.VariantKey).ToList();

        var tags = Matched(names);
        var nameKeys = tags.Select(TagRules.VariantKey).ToHashSet(StringComparer.Ordinal);
        tags.AddRange(Matched(suggested.Select(s => s.Tag)).Where(t => !nameKeys.Contains(TagRules.VariantKey(t))).Take(MaxSuggested));
        if (tags.Count == 0)
        {
            return false;
        }

        // The user-field update reads the item again, so a tag that the user added meanwhile is kept. updatedAt stays.
        return await items.UpdateAsync(scope, item.Id, current =>
        {
            var own = current.Tags.Select(TagRules.VariantKey).ToHashSet(StringComparer.Ordinal);
            var added = tags.Where(t => !own.Contains(TagRules.VariantKey(t))).Take(Math.Max(0, TagRules.MaxTags - current.Tags.Count));
            return current with { Tags = [.. current.Tags, .. added] };
        }, cancellationToken) is not null;
    }

    /// <summary>The names of the things of the post, in its order.</summary>
    private async Task<List<string>> ThingNamesAsync(string itemId, CancellationToken cancellationToken)
    {
        var things = await steps.LatestStepsAsync([itemId], PipelineSteps.Things, cancellationToken);
        var repos = await steps.LatestStepsAsync([itemId], PipelineSteps.Repos, cancellationToken);
        return StoredThing.Of(things.GetValueOrDefault(itemId), repos.GetValueOrDefault(itemId))
            .Where(t => kinds.FirstOrDefault(k => k.Name == t.Kind) is not { NameTag: false }).Select(t => t.Name).ToList();
    }

    /// <summary>
    /// The tag of the kind and the name of the thing of a found item, from the <c>found</c> results of the oldest item that mentions it
    /// (<c>foundVia</c>). A result of an earlier release has the name as <c>tool</c>.
    /// </summary>
    private async Task<List<string>> ViaAsync(string itemId, KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        var edges = await knowledge.ListItemEdgesAsync(owner, [itemId], cancellationToken);
        if (edges.FirstOrDefault(e => e.ToId == itemId) is not { } edge)
        {
            return [];
        }

        var entry = (await steps.ListAsync(edge.FromId, cancellationToken))
            .Where(s => s.Step == PipelineSteps.Found)
            .SelectMany(s => Entries(s.Result, "found"))
            .LastOrDefault(e => Text(e, "itemId") == itemId && (Text(e, "name") ?? Text(e, "tool")) is not null);
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var kind = kinds.FirstOrDefault(k => k.Name == Text(entry, "kind"));
        var name = kind is { NameTag: false } ? null : Text(entry, "name") ?? Text(entry, "tool");
        return new[] { kind?.Tag, name }.OfType<string>().ToList();
    }

    internal static IEnumerable<JsonElement> Entries(JsonElement? result, string name) =>
        result is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : [];

    internal static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
