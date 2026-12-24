using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// The tags of an item that needs no tap (D136, docs/pipeline-contract.md "Automatic tags"): an item with tools and a found item.
/// The <c>found</c> step calls it at most once for each item.
/// </summary>
internal sealed class AutomaticTags(ICaptureStore items, IStepStore steps, IKnowledgeStore knowledge)
{
    private const int MaxSuggested = 3;
    private const int MaxTools = 8;

    /// <summary>
    /// Adds the tags after those of the user, up to the tag limit. False when nothing is applied: the item has no tools and is no found
    /// item, its latest summary is not done, or there is no tag to take. Then a later run tries again.
    /// </summary>
    public async Task<bool> ApplyAsync(CaptureItem item, KnowledgeOwner owner, OwnerScope scope, CancellationToken cancellationToken)
    {
        var tools = await ToolNamesAsync(item.Id, cancellationToken);
        var isFound = item.Client == FoundItems.Client;
        if (tools.Count == 0 && !isFound)
        {
            return false;
        }

        // Tags are applied once, so the tool names wait for the suggestions.
        var latest = await steps.LatestStepsAsync([item.Id], PipelineSteps.Summarise, cancellationToken);
        if (!latest.TryGetValue(item.Id, out var summary) || summary.Status != StepStatus.Done)
        {
            return false;
        }

        if (isFound && await ViaToolAsync(item.Id, owner, cancellationToken) is { } via)
        {
            tools.Insert(0, via);
        }

        var suggested = SuggestedTag.FromResult(summary.Result) ?? [];

        var match = SummaryPrompt.ExistingTagMatcher((await items.ListTagsAsync(scope, cancellationToken)).Select(t => t.Tag).ToList());
        List<string> Matched(IEnumerable<string> raw) =>
            raw.Select(TagRules.Normalize).Where(t => t.Length > 0).Select(t => match(t) ?? t).DistinctBy(SummaryPrompt.VariantKey).ToList();

        var tags = Matched(tools);
        var toolKeys = tags.Select(SummaryPrompt.VariantKey).ToHashSet(StringComparer.Ordinal);
        tags.AddRange(Matched(suggested.Select(s => s.Tag)).Where(t => !toolKeys.Contains(SummaryPrompt.VariantKey(t))).Take(MaxSuggested));
        if (tags.Count == 0)
        {
            return false;
        }

        // The user-field update reads the item again, so a tag that the user added meanwhile is kept. updatedAt stays.
        await items.UpdateAsync(scope, item.Id, current =>
        {
            var own = current.Tags.Select(SummaryPrompt.VariantKey).ToHashSet(StringComparer.Ordinal);
            var added = tags.Where(t => !own.Contains(SummaryPrompt.VariantKey(t))).Take(Math.Max(0, TagRules.MaxTags - current.Tags.Count));
            return current with { Tags = [.. current.Tags, .. added] };
        }, cancellationToken);
        return true;
    }

    /// <summary>The names of the tools of the latest <c>repos</c> result, in its order.</summary>
    private async Task<List<string>> ToolNamesAsync(string itemId, CancellationToken cancellationToken)
    {
        var latest = await steps.LatestStepsAsync([itemId], PipelineSteps.Repos, cancellationToken);
        return latest.TryGetValue(itemId, out var repos) && repos.Status == StepStatus.Done
            ? Entries(repos.Result, "tools").Select(t => Text(t, "name")).OfType<string>().Take(MaxTools).ToList()
            : [];
    }

    /// <summary>The tool name of a found item: from the <c>found</c> results of the oldest item that mentions it (<c>foundVia</c>).</summary>
    private async Task<string?> ViaToolAsync(string itemId, KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        var edges = await knowledge.ListItemEdgesAsync(owner, [itemId], cancellationToken);
        if (edges.FirstOrDefault(e => e.ToId == itemId) is not { } edge)
        {
            return null;
        }

        return (await steps.ListAsync(edge.FromId, cancellationToken))
            .Where(s => s.Step == PipelineSteps.Found)
            .SelectMany(s => Entries(s.Result, "found"))
            .Where(e => Text(e, "itemId") == itemId)
            .Select(e => Text(e, "tool"))
            .LastOrDefault(t => t is not null);
    }

    internal static IEnumerable<JsonElement> Entries(JsonElement? result, string name) =>
        result is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : [];

    internal static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
