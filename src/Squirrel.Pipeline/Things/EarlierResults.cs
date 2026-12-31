using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

internal static class EarlierResults
{
    public static CaptureStep Repos(IReadOnlyList<PostThing> things, int calls, IReadOnlyList<string> errors, string name, string version,
        string startedAt, string finishedAt)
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

        var result = new JsonObject { ["tools"] = tools, ["calls"] = calls };
        if (errors.Count > 0)
        {
            result["error"] = string.Join(" ", errors);
        }

        return new CaptureStep(PipelineSteps.Repos, name, version, StepStatus.Done, startedAt, finishedAt, JsonSerializer.SerializeToElement(result), null);
    }

    /// <summary>The earlier things of the post (docs/pipeline-contract.md "Things", "Failure"), or null when it has none.</summary>
    public static async Task<IReadOnlyList<PostThing>?> ThingsAsync(IStepStore steps, string itemId, CancellationToken ct) =>
        Things(await steps.ListAsync(itemId, ct));

    private static IReadOnlyList<PostThing>? Things(IReadOnlyList<CaptureStep> all)
    {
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
}
