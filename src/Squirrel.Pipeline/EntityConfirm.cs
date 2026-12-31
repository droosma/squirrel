using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Settings of the confirm step (D92).</summary>
public sealed class ConfirmOptions(FallbackOwner instanceOwner)
{
    /// <summary>The owner of the knowledge of items without an owner.</summary>
    public FallbackOwner InstanceOwner { get; } = instanceOwner;
}

/// <summary>
/// Confirm v1 (D92): checks the entities of the item. A <c>project</c> with a GitHub URL (its own, or a confirmed item link of the same
/// repository name) goes to the GitHub API. A <c>skill</c> is <c>unverified</c>, no request. A <c>book</c> is not looked up: the book finder of
/// the step <c>things</c> does that. An entity whose repository the repos step set (D133) is not changed.
/// Each entity is written as it is checked. A GitHub error ends the step as done with <c>error</c>; the entities not reached keep their state.
/// </summary>
public sealed class EntityConfirm(IKnowledgeStore knowledge, IGitHubClient github, ConfirmOptions options) : IHandler
{
    public string Step => PipelineSteps.Confirm;

    public string Name => "EntityConfirm";

    public string Version => "3";

    public string Configuration => "";

    public bool CanHandle(CaptureItem item) => true;

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var item = context.Item;
        var owner = options.InstanceOwner.Current.For(item);
        var results = new JsonArray();
        string? error = null;
        var neighbours = await knowledge.NeighboursAsync(owner, KnowledgeModel.Item, item.Id, 1, cancellationToken);
        try
        {
            var entities = new List<KnowledgeEntity>();
            foreach (var neighbour in neighbours.Where(n => n.Type == KnowledgeModel.Entity))
            {
                if (await knowledge.GetEntityAsync(owner, neighbour.Id, cancellationToken) is { } found)
                {
                    entities.Add(found);
                }
            }

            foreach (var entity in entities.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (await CheckAsync(entity, item, cancellationToken) is not var (url, status))
                {
                    continue;
                }

                // A merge of users during the lookup can have moved the item: write for the owner that it has now.
                await using (var hold = await knowledge.HoldItemAsync(item.Id, cancellationToken))
                {
                    var current = hold is null ? owner : await options.InstanceOwner.HeldAsync(hold.Owner, cancellationToken);
                    await context.ConfirmLeaseAsync(cancellationToken);
                    var written = await knowledge.SetEntityCheckAsync(current, entity.Id, url, status, cancellationToken);
                    if (!written && current != owner)
                    {
                        var kept = await knowledge.UpsertEntityAsync(current, entity.Type, entity.Name, [], cancellationToken);
                        written = await knowledge.SetEntityCheckAsync(current, kept.Id, url, status, cancellationToken);
                    }

                    if (!written)
                    {
                        continue;
                    }
                }

                results.Add(new JsonObject { ["name"] = entity.Name, ["type"] = entity.Type, ["status"] = status, ["url"] = url });
            }
        }
        catch (Exception ex) when ((ex is GitHubUnavailableException or HttpRequestException or JsonException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            error = ex.Message;
        }

        var result = new JsonObject { ["entities"] = results };
        if (error is not null)
        {
            result["error"] = error;
        }

        return new StepOutcome(StepStatus.Done, result, null);
    }

    /// <summary>The new url and status of the entity, or null when this step does not check it.</summary>
    private async Task<(string? Url, string Status)?> CheckAsync(KnowledgeEntity entity, CaptureItem item, CancellationToken cancellationToken)
    {
        // What the repos step set stays (D133): a guess, and the repository of a skill.
        if (entity.Url is not null && (entity.Status == EntityStatus.Unconfirmed || entity.Type == "skill"))
        {
            return null;
        }

        switch (entity.Type)
        {
            case "skill":
                return (null, EntityStatus.Unverified);
            case "project" when GitHubPath(entity, item) is var (repoOwner, repo):
                return await github.GetRepoAsync(repoOwner, repo, cancellationToken) is { } found ? (found.HtmlUrl, EntityStatus.Confirmed) : (null, EntityStatus.Unconfirmed);
            default:
                return null;
        }
    }

    private static (string Owner, string Repo)? GitHubPath(KnowledgeEntity entity, CaptureItem item)
    {
        var url = entity.Url ?? item.Links?.FirstOrDefault(l => l.Status == LinkStatus.Confirmed && l.Title.Split('/').Last().Equals(entity.Name, StringComparison.OrdinalIgnoreCase))?.Url;
        return PageAddress.RepositoryOf(url) is { } repository ? (repository.Owner, repository.Name) : null;
    }
}
