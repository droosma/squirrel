using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The extract kinds (docs/pipeline-contract.md "Extracts"): facts from the learnings call, and a kind that exists only here.</summary>
public partial class LearningsStepTests
{
    private const string PageText = "ARTICLE The test ran on 12 May 2026 and caught 89% of the dangerous commands.";

    private static object Fact(string text, string detail = "", string quote = "") => new { text, detail, quote };

    private static string KindPrompt(int version) =>
        """
        ---
        version: VERSION
        older: none
        model: default
        kind: warnings
        ---
        # System
        List at most {limit} warnings of the page.
        # Request
        List them.
        # Schema
        {"type":"object","properties":{"entries":{"type":"array"}},"required":["entries"]}
        """.Replace("VERSION", version.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>What a new kind takes: one prompt file and one line in the list.</summary>
    private static Rig WithWarnings(int version = 1) => new(services: services =>
    {
        var contents = PromptFileTests.Contents();
        contents["extracts.warnings"] = KindPrompt(version);
        services.Replace(ServiceDescriptor.Singleton(PromptFile.Read(contents)));
        services.Replace(ServiceDescriptor.Singleton(new ExtractKinds(
            [.. ExtractKinds.Default.All, new ExtractKind("warnings", "Warnings", "warnings", 2, false)])));
    });

    private static Task<CaptureItem?> ApiAsync(Rig rig, string id) =>
        new CaptureService(rig.Items, rig.Get<IProcessingQueue>(), rig.Time, NullLogger<CaptureService>.Instance, rig.Get<IStepStore>(),
            extracts: rig.Get<IExtractStore>(), kinds: rig.Get<ExtractKinds>())
            .GetAsync(new OwnerScope(new ItemOwner("github", "1"), IncludeUnowned: true), id, Ct);

    private static async Task<IReadOnlyList<StoredExtract>> EntriesAsync(Rig rig, string id) => await rig.Get<IExtractStore>().ListAsync(id, Ct);

    private static async Task<CaptureStep> ExtractsResultAsync(Rig rig, string id) =>
        (await rig.Get<IStepStore>().LatestStepsAsync([id], PipelineSteps.Extracts, Ct))[id];

    [Fact]
    public async Task The_facts_of_an_article_come_from_the_call_of_the_learnings()
    {
        using var rig = new Rig();
        rig.Cli.Facts.Add(Fact("It caught 89% of the dangerous commands.", "A test of 12 May 2026.", "caught 89% of the dangerous commands"));
        rig.Cli.Facts.Add(Fact("  ", "A blank fact."));
        rig.Cli.Facts.Add(Fact("A\nsecond fact.", "", "not on the page"));
        await rig.SaveAsync("article", ArticleUrl, PageText);

        await rig.LearnAsync("article");

        Assert.Single(rig.Cli.Stdins);
        Assert.Contains("at most 8.", rig.Cli.Systems.Single());
        Assert.Equal(
            [
                new StoredExtract("facts", 0, "It caught 89% of the dangerous commands.", "A test of 12 May 2026.", "caught 89% of the dangerous commands", 3),
                new StoredExtract("facts", 1, "A second fact.", null, null, 3),
            ],
            await EntriesAsync(rig, "article"));
        var group = Assert.Single((await ApiAsync(rig, "article"))!.Extracts!);
        Assert.Equal(("facts", "Facts and numbers", 2), (group.Kind, group.Label, group.Entries.Count));
        Assert.DoesNotContain(await rig.Get<IStepStore>().ListAsync("article", Ct), s => s.Step == PipelineSteps.Extracts);
    }

    [Fact]
    public async Task A_reel_has_no_facts_and_an_article_at_most_eight()
    {
        using var rig = new Rig();
        rig.Cli.Facts.AddRange(Enumerable.Range(1, 10).Select(i => Fact($"Fact {i}.")));
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.SaveAsync("reel", ReelUrl, "REEL");

        await rig.LearnAsync("article");
        await rig.LearnAsync("reel");

        Assert.Equal(8, (await EntriesAsync(rig, "article")).Count);
        Assert.Empty(await EntriesAsync(rig, "reel"));
        Assert.Empty((await ApiAsync(rig, "reel"))!.Extracts!);
    }

    [Fact]
    public async Task A_kind_that_exists_only_here_is_stored_and_returned_in_the_order_of_the_list()
    {
        using var rig = WithWarnings();
        rig.Cli.Facts.Add(Fact("A fact."));
        rig.Cli.Kind = _ => LearningCli.Success(new { entries = new[] { Fact("Do not run it as root.", "It deletes."), Fact("Two."), Fact("Three.") } });
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");

        await rig.LearnAsync("article");

        Assert.Equal("List at most 2 warnings of the page.", rig.Cli.Systems.Last());
        Assert.Equal(
            [("Facts and numbers", "A fact."), ("Warnings", "Do not run it as root."), ("Warnings", "Two.")],
            (await ApiAsync(rig, "article"))!.Extracts!.SelectMany(g => g.Entries.Select(e => (g.Label, e.Text))));
        var result = await ExtractsResultAsync(rig, "article");
        Assert.Equal((StepStatus.Done, 2, 1), (result.Status, Number(result, "entries"), Number(result, "calls")));
    }

    [Fact]
    public async Task A_run_of_a_new_version_replaces_the_entries_of_that_kind_only()
    {
        using var rig = WithWarnings(version: 2);
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        var store = rig.Get<IExtractStore>();
        await store.ReplaceAsync("article", "warnings", [new ExtractEntry("Old.", null, null)], 1, Ct);
        await store.ReplaceAsync("article", "of-a-later-release", [new ExtractEntry("Kept.", null, null)], 1, Ct);
        rig.Cli.Kind = _ => LearningCli.Success(new { entries = new[] { Fact("New.") } });

        await rig.LearnAsync("article");

        Assert.Equal([("of-a-later-release", "Kept.", 1), ("warnings", "New.", 2)], (await EntriesAsync(rig, "article")).Select(e => (e.Kind, e.Text, e.Version)));
        Assert.Equal("warnings", Assert.Single((await ApiAsync(rig, "article"))!.Extracts!).Kind);
        Assert.Equal("2", (await ExtractsResultAsync(rig, "article")).Version);
    }

    [Theory]
    [InlineData(500, StepStatus.Done)]
    [InlineData(429, StepStatus.BlockedQuota)]
    [InlineData(401, StepStatus.BlockedAuth)]
    public async Task A_failed_call_of_a_kind_keeps_its_earlier_entries(int status, string expected)
    {
        using var rig = WithWarnings();
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.Get<IExtractStore>().ReplaceAsync("article", "warnings", [new ExtractEntry("Old.", null, null)], 1, Ct);
        rig.Cli.Kind = _ => LearningCli.Failure(status == 429 ? "Claude AI usage limit reached" : "boom", status);

        await rig.LearnAsync("article");

        var result = await ExtractsResultAsync(rig, "article");
        Assert.Equal(expected, result.Status);
        Assert.Equal("Old.", Assert.Single(await EntriesAsync(rig, "article")).Text);
        if (expected == StepStatus.Done)
        {
            Assert.Contains("warnings:", result.Result!.Value.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task Research_reads_the_entries_of_a_kind_that_is_in_research()
    {
        using var rig = new Rig();
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.Get<IExtractStore>().ReplaceAsync("article", "facts", [new ExtractEntry("Not in research.", null, null)], 1, Ct);
        await rig.Get<IExtractStore>().ReplaceAsync("article", "warnings", [new ExtractEntry("In research.", null, null)], 1, Ct);
        var topic = (await rig.Knowledge.CreateTopicAsync(Me, "gates", "topic", "active", null, null, Ct))!;
        await rig.Knowledge.AddLinkAsync(Me, new KnowledgeLink("item-topic", "article", topic.Id, "model", "article"), Ct);
        var kinds = new ExtractKinds([.. ExtractKinds.Default.All, new ExtractKind("warnings", "Warnings", "warnings", 2, true)]);
        var evidence = new ResearchEvidence(rig.Knowledge, rig.Get<IRecallStore>(), rig.Items, rig.Get<IContentStore>(), new OwnerPolicy(new ItemOwner("github", "1")), rig.Learnings,
            rig.Get<IExtractStore>(), kinds);
        var research = new Research("r", Me, topic.Id, "gates?", ResearchStatus.Running, false, null, [], "2026-12-27T10:00:00.000Z", null, null, false, null, 0);

        var found = await evidence.ReadAsync(research, false, Ct);

        Assert.Equal(["In research."], Assert.Single(found).Claims);
    }
}
