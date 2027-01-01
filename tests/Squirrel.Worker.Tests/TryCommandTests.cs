using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

[Trait("Backend", "Postgres")]
public class TryCommandTests : IAsyncLifetime
{
    private const string Me = "github:42";
    private const string Text = "Put rules that must never break in code. A prompt is a wish, a gate is a rule.";
    private static readonly KnowledgeOwner Owner = new("github", "42");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private string connectionString = null!;
    private ServiceProvider seed = null!;

    public async Task InitializeAsync()
    {
        connectionString = await TestServers.NewPostgresDatabaseAsync();
        await using (var db = await TestServers.Contexts(connectionString).CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        seed = Storage(readOnly: false);
        await AddItemAsync("reel", "https://www.instagram.com/reel/abc/", "2026-11-30T10:00:00.000Z");
        await AddItemAsync("page", "https://example.com/gates", "2026-11-29T10:00:00.000Z");
        await AddItemAsync("theirs", "https://example.com/theirs", "2026-11-28T10:00:00.000Z", new ItemOwner("github", "43"));
        var steps = seed.GetRequiredService<IStepStore>();
        await steps.AddAsync("reel", Step(PipelineSteps.Extract, new { author = "sam_tools" }), Ct);
        await steps.AddAsync("page", Step(PipelineSteps.Summarise, new { title = "Old title", suggestedTags = new[] { new { tag = "ai", kind = "new" } } }), Ct);
        await steps.AddAsync("page", Step(PipelineSteps.Distil, new { topics = new[] { new { name = "gates" } }, entities = Array.Empty<object>(), questions = Array.Empty<string>() }), Ct);

        var knowledge = seed.GetRequiredService<IKnowledgeStore>();
        var topic = (await knowledge.CreateTopicAsync(Owner, "gates", "topic", "active", null, null, Ct))!;
        await knowledge.AddLinkAsync(Owner, new KnowledgeLink("item-topic", "page", topic.Id, "model", "page"), Ct);
        await knowledge.AddClaimAsync(Owner, "page", "Gates beat prompts.", null, null, Ct);
        await seed.GetRequiredService<IResearchStore>().StartAsync(Owner, topic.Id, "Do gates work?", false, Ct);
        await seed.GetRequiredService<ILearningStore>().ReplaceForItemAsync(Owner, "page",
            [new LearningEntry("Turn rules into gates", "gates", null, null, 0), new LearningEntry("Old advice", "old", null, null, 1)], Ct);
    }

    public async Task DisposeAsync() => await seed.DisposeAsync();

    private async Task AddItemAsync(string id, string url, string received, ItemOwner? owner = null)
    {
        var captures = seed.GetRequiredService<ICaptureStore>();
        await captures.CreateIfAbsentAsync(Items.New(id, "summarised", received, url) with { Owner = owner ?? new ItemOwner("github", "42") }, Ct);
        await captures.UpdatePipelineAsync(id, i => i with { Summary = "Rules belong in code." }, Ct);
        var content = seed.GetRequiredService<IContentStore>();
        await content.SaveAsync(id, Artifacts.Text, Text, Ct);
        await content.SaveAsync(id, Artifacts.Title, "Rules in code", Ct);
    }

    private static CaptureStep Step(string step, object result) =>
        new(step, "Handler", "1", StepStatus.Done, "2026-11-29T10:00:00.000Z", "2026-11-29T10:00:00.000Z", JsonSerializer.SerializeToElement(result), null, "run");

    private ServiceProvider Storage(bool readOnly, ExtractKinds? kinds = null)
    {
        var services = new ServiceCollection();
        if (kinds is not null)
        {
            services.AddSingleton(kinds);
        }

        services.AddSquirrelStorage(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "Postgres",
            ["Queue:Provider"] = "Postgres",
            ["Postgres:ConnectionString"] = connectionString,
            ["Postgres:ReadOnly"] = readOnly ? "true" : null,
        }).Build());
        return services.BuildServiceProvider();
    }

    private sealed class Claude : IClaudeCli
    {
        public List<(IReadOnlyList<string> Arguments, string Stdin)> Calls { get; } = [];

        public Func<int, string, ClaudeCliResult?> Answer { get; set; } = (_, _) => null;

        public bool Article { get; init; }

        public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add((arguments, stdin));
            var schema = arguments[arguments.ToList().IndexOf("--json-schema") + 1];
            return Task.FromResult(Answer(Calls.Count, schema) ?? (Article && schema.Contains("\"things\"", StringComparison.Ordinal) ? TheArticle() : Default(schema, stdin)));
        }

        private static ClaudeCliResult TheArticle() => LearningCli.Success(new
        {
            things = new[]
            {
                new
                {
                    kind = "article", name = "the gates article", maker = "Acme", said = "", rating = "", seen = new[] { "caption" },
                    clues = new[] { new { key = "search", value = "gates" }, new { key = "fact", value = "90% of rules" }, new { key = "fact", value = "40 hooks" } },
                },
            },
        });

        private static ClaudeCliResult Default(string schema, string stdin)
        {
            if (schema.Contains("\"choices\"", StringComparison.Ordinal))
            {
                return LearningCli.Success(new { choices = new[] { new { article = 0, candidates = new[] { "c1" } } } });
            }

            if (schema.Contains("\"verdicts\"", StringComparison.Ordinal))
            {
                return LearningCli.Success(new { verdicts = new[] { new { article = 0, candidate = "c1", verdict = "confirmed", confidence = 0.95 } } });
            }

            if (schema.Contains("\"pairs\"", StringComparison.Ordinal))
            {
                var lists = stdin.Split('\n').Where(l => l.StartsWith('[')).Select(l => JsonNode.Parse(l)!.AsArray()).ToList();
                return LearningCli.Success(new
                {
                    pairs = lists[0].Select(n =>
                    {
                        var known = lists[1].FirstOrDefault(k => (string?)k!["why"] == (string?)n!["why"]);
                        return new { @new = (string)n!["id"]!, known = (string?)known?["id"], verdict = known is null ? "none" : "same", doubt = false, reason = "" };
                    }),
                });
            }

            if (schema.Contains("\"learnings\"", StringComparison.Ordinal))
            {
                return Learnings("Let code enforce your rules");
            }

            if (schema.Contains("\"things\"", StringComparison.Ordinal))
            {
                return LearningCli.Success(new
                {
                    things = new[] { new { kind = "tool", name = "Stryker", maker = "", said = "", rating = "", seen = new[] { "caption" } } },
                });
            }

            if (schema.Contains("\"topics\"", StringComparison.Ordinal))
            {
                return LearningCli.Success(new
                {
                    topics = new[] { new { name = "hooks", kind = "topic", fromNote = false } },
                    entities = new[] { new { name = "Stryker", type = "project" } },
                    claims = new[] { new { text = "Code can block a commit.", quote = "", entity = "Stryker" } },
                    questions = new[] { "Which rules?" },
                });
            }

            return LearningCli.Success(new { summary = "Rules belong in code, not in prompts.", title = "Gates", tags = new[] { "ai" } });
        }
    }

    private static ClaudeCliResult Learnings(string text) =>
        LearningCli.Success(new
        {
            learnings = new[] { new { text, why = "gates", how = "", quote = "" } },
            facts = new[] { new { text = "90% of rules hold", detail = "in code", quote = "" } },
        });

    private const string Article = "https://example.org/gates-article";

    private static HttpMessageHandler Web() => new StubHttp(request => request.RequestUri!.Host switch
    {
        "api.github.com" => StubHttp.Html("""{"items":[]}""", "application/json"),
        "hn.algolia.com" => StubHttp.Html(
            $$"""{"hits":[{"objectID":"1","title":"The gates article","url":"{{Article}}","created_at":"2026-11-28T10:00:00Z"}]}""", "application/json"),
        "example.org" => StubHttp.Html($"<html><head><title>The gates article</title></head><body><article><h1>The gates article</h1><p>{string.Join(' ', Enumerable.Repeat("In our study 90% of rules hold when code enforces them with 40 hooks.", 30))}</p></article></body></html>"),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
    });

    private async Task<(int Exit, string Output)> TryAsync(Claude claude, string command, string input = "y", bool readOnly = false,
        TextReader? reader = null, TextWriter? writer = null, CancellationToken ct = default, bool warnings = false, TimeProvider? time = null)
    {
        await using var storage = Storage(readOnly, warnings ? Warnings.Kinds() : null);
        var output = writer ?? new StringWriter();
        var environment = new TryEnvironment(new ClaudeOptions(), new FetchOptions { MinInterval = TimeSpan.Zero }, OwnerPolicy.FromConfiguration(Me, null),
            new WorkerOptions().Lanes, claude, reader ?? new StringReader(input), output)
        {
            Poll = TimeSpan.FromMilliseconds(20),
            Time = time ?? TimeProvider.System,
            Web = Web,
            Prompts = warnings ? Warnings.Prompts() : PromptFile.LoadAll(),
        };
        var exit = await TryCommand.RunAsync(command.Split(' '), storage, environment, ct);
        return (exit, output.ToString()!);
    }

    private sealed class Watched : StringWriter
    {
        private readonly TaskCompletionSource seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string wanted;

        public Watched(string wanted) => this.wanted = wanted;

        public Task Seen => seen.Task;

        public override Task WriteLineAsync(string? value) => Note(base.WriteLineAsync(value), value);

        public override Task WriteAsync(string? value) => Note(base.WriteAsync(value), value);

        private Task Note(Task written, string? value)
        {
            if (value?.Contains(wanted, StringComparison.Ordinal) == true)
            {
                seen.TrySetResult();
            }

            return written;
        }
    }

    private sealed class Unanswered(ManualResetEventSlim answer) : TextReader
    {
        public override string? ReadLine()
        {
            answer.Wait();
            return null;
        }
    }

    private async Task<string> DatabaseAsync()
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname = 'public' ORDER BY 1", connection))
        await using (var reader = await list.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var all = new List<string>();
        foreach (var table in tables)
        {
            await using var rows = new NpgsqlCommand($"SELECT coalesce(string_agg(t::text, E'\\n' ORDER BY t::text), '') FROM \"{table}\" t", connection);
            all.Add($"{table}: {await rows.ExecuteScalarAsync()}");
        }

        return string.Join('\n', all);
    }

    [Theory]
    [InlineData("summarise", false, "summary: Rules belong in code, not in prompts.")]
    [InlineData("distil", false, "claim: Code can block a commit.")]
    [InlineData("distil", true, "claim: Code can block a commit.")]
    [InlineData("learnings", false, "same as: Let code enforce your rules: Turn rules into gates")]
    [InlineData("summarise", true, "tag: ai")]
    [InlineData("things", false, "tool: Stryker none https://github.com/search?type=repositories&q=stryker")]
    [InlineData("things", true, "tool: Stryker none https://github.com/search?type=repositories&q=stryker")]
    [InlineData("learnings", true, "same as: Let code enforce your rules: Turn rules into gates")]
    public async Task A_run_changes_no_row_also_on_a_database_that_would_accept_the_write(string step, bool readOnly, string line)
    {
        var before = await DatabaseAsync();

        var (exit, output) = await TryAsync(new Claude(), $"{step} --item reel --runs 2", readOnly: readOnly);

        Assert.True(exit == 0, output);
        Assert.Contains("x x  " + line, output, StringComparison.Ordinal);
        Assert.Equal(before, await DatabaseAsync());
    }

    [Fact]
    public async Task The_database_of_squirrel_try_refuses_a_write()
    {
        await using var storage = Storage(readOnly: true);

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => storage.GetRequiredService<IContentStore>().SaveAsync("page", "text", "other", Ct));

        Assert.Contains("read-only", refused.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_store_call_that_is_not_a_read_throws()
    {
        var store = ReadOnlyStore.Over(seed.GetRequiredService<ICaptureStore>());
        var before = await DatabaseAsync();

        var refused = await Assert.ThrowsAsync<NotSupportedException>(() => store.UpdatePipelineAsync("page", i => i with { Summary = "x" }, Ct));

        Assert.Contains("ICaptureStore.UpdatePipelineAsync", refused.Message, StringComparison.Ordinal);
        Assert.NotNull(await store.GetAsync("page", Ct));
        Assert.Equal(before, await DatabaseAsync());
    }

    [Fact]
    public async Task Three_runs_show_what_differs()
    {
        var claude = new Claude { Answer = (call, schema) => schema.Contains("\"title\"", StringComparison.Ordinal) ? FakeClaudeCli.WithTitle("Same summary.", $"Title {call}") : null };

        var (exit, output) = await TryAsync(claude, "summarise --item page --runs 3");

        Assert.Equal(0, exit);
        Assert.Contains("x x x  summary: Same summary.", output, StringComparison.Ordinal);
        Assert.Contains("x - -  title: Title 1", output, StringComparison.Ordinal);
        Assert.Contains("- x -  title: Title 2", output, StringComparison.Ordinal);
        Assert.Contains("- - x  title: Title 3", output, StringComparison.Ordinal);
        Assert.Contains("  1      1", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("summarise")]
    [InlineData("learnings")]
    [InlineData("distil")]
    [InlineData("things")]
    public async Task A_usage_limit_stops_and_the_runs_before_it_are_shown(string step)
    {
        var limit = new ClaudeCliResult(1, """{"is_error":true,"result":"Claude usage limit reached"}""", "");
        var seen = 0;
        var claude = new Claude();
        var first = await TryAsync(claude, $"{step} --item reel --yes");
        var callsOfOneRun = claude.Calls.Count;
        claude = new Claude { Answer = (call, _) => call > callsOfOneRun && Interlocked.Increment(ref seen) > 0 ? limit : null };

        var (exit, output) = await TryAsync(claude, $"{step} --items newest:2 --runs 3");

        Assert.Equal(0, first.Exit);
        Assert.Equal(1, exit);
        Assert.Equal(1, seen);
        Assert.Contains("x  ", output, StringComparison.Ordinal);
        Assert.Contains("usage limit", output, StringComparison.Ordinal);
        Assert.Contains("Stopped at run 2 of item 1", output, StringComparison.Ordinal);
        Assert.DoesNotContain("== 2/2", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_found_article_is_shown_with_the_tried_prompt_and_nothing_is_stored()
    {
        using var folder = new TempFolder("try");
        var path = Path.Combine(folder.FullName, "things.article-choose.md");
        File.WriteAllText(path, "---\nversion: 9\nolder: all\nmodel: default\n---\n# System\nMY CHOOSER\n# Request\nDo it.\n# Schema\n"
            + PromptFile.Load("things.article-choose").Schema + "\n");
        var claude = new Claude { Article = true };
        var before = await DatabaseAsync();

        var (exit, output) = await TryAsync(claude, $"things --item reel --prompt {path}");

        Assert.True(exit == 0, output);
        Assert.Contains($"x  article: the gates article confirmed {Article}", output, StringComparison.Ordinal);
        Assert.Contains("MY CHOOSER", claude.Calls[1].Arguments);
        Assert.Equal(3, claude.Calls.Count);
        Assert.Equal(before, await DatabaseAsync());
    }

    [Fact]
    public async Task The_facts_of_learnings_are_shown_and_not_stored()
    {
        await seed.GetRequiredService<IExtractStore>().ReplaceAsync("page", ExtractKinds.Facts, [new ExtractEntry("An old fact", null, null)], 1, Ct);
        var before = await DatabaseAsync();

        var (exit, output) = await TryAsync(new Claude(), "learnings --item page --against stored");

        Assert.True(exit == 0, output);
        Assert.Contains("gone     fact: An old fact", output, StringComparison.Ordinal);
        Assert.Contains("new      fact: 90% of rules hold | in code", output, StringComparison.Ordinal);
        Assert.Equal(before, await DatabaseAsync());
    }

    private static ClaudeCliResult Entries(params string[] texts) =>
        LearningCli.Success(new { entries = texts.Select(text => new { text, detail = "It deletes.", quote = "" }) });

    [Fact]
    public async Task A_kind_with_its_own_file_is_tried_and_nothing_is_stored()
    {
        await seed.GetRequiredService<IExtractStore>().ReplaceAsync("page", "warnings", [new ExtractEntry("An old warning", null, null)], 1, Ct);
        var claude = new Claude { Answer = (_, _) => Entries("Never as root.") };
        var before = await DatabaseAsync();

        var (exit, output) = await TryAsync(claude, $"{Warnings.Step} --item page --against stored", readOnly: true, warnings: true);

        Assert.True(exit == 0, output);
        Assert.Contains($"{Warnings.Step}: 1 item(s) x 1 run(s), at most 1 calls to Claude.", output, StringComparison.Ordinal);
        Assert.Contains("gone     warnings: An old warning", output, StringComparison.Ordinal);
        Assert.Contains("new      warnings: Never as root. | It deletes.", output, StringComparison.Ordinal);
        Assert.Contains("List at most 2 warnings of the page.", Assert.Single(claude.Calls).Arguments);
        Assert.Equal(before, await DatabaseAsync());
    }

    [Fact]
    public async Task A_changed_file_of_a_kind_is_used_for_that_run_only()
    {
        using var folder = new TempFolder("try");
        var path = Path.Combine(folder.FullName, Warnings.Step + ".md");
        File.WriteAllText(path, Warnings.Prompt().Replace("List at most", "MY OWN: at most", StringComparison.Ordinal));
        var (changed, after) = (new Claude { Answer = (_, _) => Entries() }, new Claude { Answer = (_, _) => Entries() });

        var (exit, output) = await TryAsync(changed, $"{Warnings.Step} --item page --prompt {path}", warnings: true);
        await TryAsync(after, $"{Warnings.Step} --item page", warnings: true);

        Assert.True(exit == 0, output);
        Assert.Contains("MY OWN: at most 2 warnings of the page.", changed.Calls[0].Arguments);
        Assert.Contains("List at most 2 warnings of the page.", after.Calls[0].Arguments);
    }

    [Theory]
    [InlineData("extracts.nothing --item page", "Unknown step 'extracts.nothing': there is no kind 'nothing'.")]
    [InlineData("extracts.facts --item page", "The kind 'facts' has no prompt file extracts.facts.md, so it has no call of its own.")]
    [InlineData("extracts --item page", "Unknown step 'extracts'.")]
    [InlineData("repos --item page", "And for a kind: extracts.warnings.")]
    public async Task A_name_that_is_no_kind_with_a_file_gives_a_clear_text(string command, string text)
    {
        var claude = new Claude();

        var (exit, output) = await TryAsync(claude, command, warnings: true);

        Assert.Equal(2, exit);
        Assert.Contains(text, output, StringComparison.Ordinal);
        Assert.Empty(claude.Calls);
    }

    [Fact]
    public async Task A_kind_is_not_tried_on_a_source_type_without_learnings()
    {
        await AddItemAsync("repo", "https://github.com/acme/gates", "2026-11-26T10:00:00.000Z");
        var claude = new Claude();

        var (exit, output) = await TryAsync(claude, $"{Warnings.Step} --item repo", warnings: true);

        Assert.Equal(2, exit);
        Assert.Contains($"the step {Warnings.Step} does not run for source type github", output, StringComparison.Ordinal);
        Assert.Empty(claude.Calls);
    }

    [Fact]
    public async Task Ctrl_C_at_the_question_ends_without_an_answer()
    {
        var claude = new Claude();
        using var answer = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var output = new Watched("Go on?");

        var run = Task.Run(() => TryAsync(claude, "summarise --item page", reader: new Unanswered(answer), writer: output, ct: cancel.Token));
        await output.Seen.WaitAsync(TestWait.Hang);
        await cancel.CancelAsync();
        var (exit, _) = await run.WaitAsync(TestWait.Hang);
        answer.Set();

        Assert.Equal(130, exit);
        Assert.Empty(claude.Calls);
    }

    [Fact]
    public async Task Ctrl_C_during_the_runs_keeps_the_finished_runs_and_the_json_file()
    {
        using var folder = new TempFolder("try");
        var path = Path.Combine(folder.FullName, "out.json");
        using var cancel = new CancellationTokenSource();
        var claude = new Claude
        {
            Answer = (call, _) =>
            {
                if (call == 2)
                {
                    cancel.Cancel();
                    throw new OperationCanceledException(cancel.Token);
                }

                return null;
            },
        };

        var (exit, output) = await TryAsync(claude, $"summarise --item page --runs 3 --json {path}", ct: cancel.Token);
        var runs = JsonNode.Parse(File.ReadAllText(path))!["items"]![0]!["runs"]!.AsArray();

        Assert.Equal(130, exit);
        Assert.Equal(2, claude.Calls.Count);
        Assert.Contains("x  summary: Rules belong in code, not in prompts.", output, StringComparison.Ordinal);
        Assert.Contains("Stopped by Ctrl-C at run 2 of item 1.", output, StringComparison.Ordinal);
        Assert.Single(runs);
    }

    [Theory]
    [InlineData("learnings --items newest:500 --runs 1")]
    [InlineData("summarise --items newest:201")]
    public async Task More_than_200_calls_of_the_newest_items_are_refused(string command)
    {
        for (var i = 0; i < 205; i++)
        {
            await AddItemAsync($"many{i}", $"https://example.com/many{i}", "2026-11-01T10:00:00.000Z");
        }

        var claude = new Claude();

        var (exit, output) = await TryAsync(claude, command);

        Assert.Equal(2, exit);
        Assert.Contains("above the limit of 200 calls", output, StringComparison.Ordinal);
        Assert.Empty(claude.Calls);
    }

    [Fact]
    public async Task A_wrong_argument_shows_the_usage_on_its_own_lines()
    {
        var (exit, output) = await TryAsync(new Claude(), "learnings --what");

        Assert.Equal(2, exit);
        Assert.Contains("'--what' is not known.\nusage: squirrel-try", output.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("\nsteps: summarise", output.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Against_stored_shows_new_gone_and_changed()
    {
        var claude = new Claude
        {
            Answer = (_, schema) => schema.Contains("\"learnings\"", StringComparison.Ordinal) ? Learnings("Turn rules into gates") : null,
        };

        var (_, learnings) = await TryAsync(claude, "learnings --item page --against stored");
        var (_, summary) = await TryAsync(new Claude(), "summarise --item page --against stored");
        var (_, distil) = await TryAsync(new Claude(), "distil --item page --against stored");

        Assert.Contains("gone     learning: Old advice", learnings, StringComparison.Ordinal);
        Assert.Contains("same     1", learnings, StringComparison.Ordinal);
        Assert.Contains("changed  summary", summary, StringComparison.Ordinal);
        Assert.Contains("stored: Rules belong in code.", summary, StringComparison.Ordinal);
        Assert.Contains("now:    Rules belong in code, not in prompts.", summary, StringComparison.Ordinal);
        Assert.Contains("changed  title", summary, StringComparison.Ordinal);
        Assert.Contains("gone     topic: gates", distil, StringComparison.Ordinal);
        Assert.Contains("new      topic: hooks", distil, StringComparison.Ordinal);
        Assert.Contains("gone     claim: Gates beat prompts.", distil, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changed_prompt_file_is_used_for_that_run_only()
    {
        using var folder = new TempFolder("try");
        var path = Path.Combine(folder.FullName, "learnings.extract.md");
        var own = PromptFile.Load("learnings.extract").SystemText(("limit", "3"), ("factLimit", "8"));
        File.WriteAllText(path, "---\nversion: 9\nolder: all\nmodel: tried-model\n---\n# System\nMY OWN PROMPT {limit}\n# Request\nDo it.\n# Schema\n"
            + PromptFile.Load("learnings.extract").Schema + "\n");
        var (changed, after) = (new Claude(), new Claude());

        await TryAsync(changed, $"learnings --item page --prompt {path}");
        await TryAsync(after, "learnings --item page");

        Assert.Contains(changed.Calls[0].Arguments, a => a.StartsWith("MY OWN PROMPT", StringComparison.Ordinal));
        Assert.Contains("tried-model", changed.Calls[0].Arguments);
        Assert.DoesNotContain(after.Calls[0].Arguments, a => a.StartsWith("MY OWN PROMPT", StringComparison.Ordinal));
        Assert.Equal(own, PromptFile.Load("learnings.extract").SystemText(("limit", "3"), ("factLimit", "8")));
    }

    [Theory]
    [InlineData("repos --item page", "Unknown step 'repos'. squirrel-try runs: summarise, distil, things, learnings.")]
    [InlineData("learnings --item nothing", "There is no item 'nothing'.")]
    [InlineData("learnings --item https://example.com/nothing", "No item of github:42 has this address.")]
    [InlineData("learnings --item theirs", "An item of another user needs --owner")]
    [InlineData("learnings --item https://example.com/theirs", "An item of another user needs --owner")]
    [InlineData("learnings --item page --prompt /nowhere/learnings.extract.md", "There is no prompt file /nowhere/learnings.extract.md.")]
    [InlineData("things --item page", "the step things runs only for instagram and youtube")]
    [InlineData("learnings --items topic:nothing", "There is no topic 'nothing' of github:42.")]
    [InlineData("learnings --items oldest:2", "--items is newest:<n> or topic:<name>.")]
    [InlineData("learnings", "Give --item or --items.")]
    [InlineData("learnings --item page --runs 0", "--runs is a whole number from 1 to 200.")]
    [InlineData("learnings --item page --against live", "--against takes only 'stored'.")]
    [InlineData("learnings --item page --owner me", "--owner has the form provider:userId.")]
    [InlineData("learnings --items newest:2 --runs 40", "at most 240 calls to Claude.")]
    public async Task A_mistake_gives_a_clear_text_and_makes_no_call(string command, string text)
    {
        var claude = new Claude();

        var (exit, output) = await TryAsync(claude, command);

        Assert.Equal(2, exit);
        Assert.Contains(text, output, StringComparison.Ordinal);
        Assert.Empty(claude.Calls);
    }

    [Fact]
    public async Task A_prompt_file_of_another_step_is_refused()
    {
        using var folder = new TempFolder("try");
        var path = folder.At("distil.extract.md");
        File.WriteAllText(path, "x");

        var (exit, output) = await TryAsync(new Claude(), $"learnings --item page --prompt {path}");

        Assert.Equal(2, exit);
        Assert.Contains("Its files are: learnings.compare.md, learnings.confirm.md, learnings.extract.md.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_owner_option_gives_the_items_of_another_user()
    {
        var (exit, output) = await TryAsync(new Claude(), "summarise --item theirs --owner github:43");

        Assert.True(exit == 0, output);
        Assert.Contains("https://example.com/theirs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_instance_owner_is_the_user_that_the_login_of_the_setting_points_to()
    {
        var users = seed.GetRequiredService<IUserStore>();
        var now = DateTimeOffset.UtcNow;
        var person = new ItemOwner("aad", "tid:oid");
        await users.AddAsync(new AppUser(person.Provider, person.UserId, null, null, UserRole.User, UserStatus.Active, now), Ct);
        Assert.Equal(LoginChange.Done, await seed.GetRequiredService<IUserLogins>().AddAsync(new UserLogin("github", "42", person, null, now, false), Ct));
        await AddItemAsync("persons", "https://example.com/persons", "2026-11-27T10:00:00.000Z", person);

        var (exit, output) = await TryAsync(new Claude(), "summarise --item persons");

        Assert.True(exit == 0, output);
        Assert.Contains("https://example.com/persons", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Items_are_taken_by_newest_topic_or_address()
    {
        var (_, newest) = await TryAsync(new Claude(), "summarise --items newest:1");
        var (_, topic) = await TryAsync(new Claude(), "summarise --items topic:Gates");
        var (_, address) = await TryAsync(new Claude(), "summarise --item https://example.com/gates");

        Assert.Contains("== 1/1  instagram", newest, StringComparison.Ordinal);
        Assert.Contains("== 1/1  web  https://example.com/gates", topic, StringComparison.Ordinal);
        Assert.Contains("== 1/1  web  https://example.com/gates", address, StringComparison.Ordinal);
    }

    [Fact]
    public async Task It_names_the_calls_and_runs_nothing_without_a_yes()
    {
        var claude = new Claude();

        var (exit, output) = await TryAsync(claude, "learnings --items newest:2 --runs 3", input: "");

        Assert.Equal(1, exit);
        Assert.Contains("learnings: 2 item(s) x 3 run(s), at most 18 calls to Claude.", output, StringComparison.Ordinal);
        Assert.Contains("Nothing was run.", output, StringComparison.Ordinal);
        Assert.Empty(claude.Calls);
    }

    [Fact]
    public async Task It_calls_only_when_the_worker_has_no_job()
    {
        var queue = seed.GetRequiredService<IProcessingQueue>();
        await queue.EnqueueAsync(new ProcessingMessage("page", ProcessingReason.Sweep), Ct);
        var claude = new Claude();
        var output = new Watched("Waiting: 1 job of the worker is running.");

        var run = TryAsync(claude, "summarise --item page", writer: output);
        await output.Seen.WaitAsync(TestWait.Hang);
        var whileBusy = claude.Calls.Count;
        await queue.CompleteAsync((await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, Ct))!, Ct);
        var (exit, _) = await run.WaitAsync(TestWait.Hang);

        Assert.Equal(0, whileBusy);
        Assert.Equal(0, exit);
        Assert.Single(claude.Calls);
    }

    [Fact]
    public async Task A_delayed_job_does_not_stop_a_try()
    {
        var queue = seed.GetRequiredService<IProcessingQueue>();
        await queue.EnqueueAsync(new ProcessingMessage("page", ProcessingReason.Sweep), Ct);
        await queue.AbandonAsync((await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, Ct))!, TimeSpan.FromHours(1), Ct);
        var claude = new Claude();

        var (exit, output) = await TryAsync(claude, "summarise --item page").WaitAsync(TestWait.Hang);

        Assert.Equal(0, exit);
        Assert.Single(claude.Calls);
        Assert.DoesNotContain("Waiting", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_wait_calls_while_the_worker_has_a_job()
    {
        await seed.GetRequiredService<IProcessingQueue>().EnqueueAsync(new ProcessingMessage("page", ProcessingReason.Sweep), Ct);
        var claude = new Claude();

        var (exit, output) = await TryAsync(claude, "summarise --item page --no-wait").WaitAsync(TestWait.Hang);

        Assert.Equal(0, exit);
        Assert.Single(claude.Calls);
        Assert.DoesNotContain("Waiting", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_10_minutes_the_wait_says_how_to_go_on()
    {
        var queue = seed.GetRequiredService<IProcessingQueue>();
        await queue.EnqueueAsync(new ProcessingMessage("page", ProcessingReason.Sweep), Ct);
        await queue.EnqueueAsync(new ProcessingMessage("page", ProcessingReason.Sweep), Ct);
        var clock = new FakeTimeProvider();
        var output = new Watched("Waiting: 2 jobs of the worker are running.");

        var run = TryAsync(new Claude(), "summarise --item page", writer: output, time: clock);
        await output.Seen.WaitAsync(TestWait.Hang);
        var early = output.ToString();
        clock.Advance(TimeSpan.FromMinutes(10));
        await TestWait.UntilAsync(() => output.ToString().Contains("--no-wait", StringComparison.Ordinal));
        for (var i = 0; i < 2; i++)
        {
            await queue.CompleteAsync((await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, Ct))!, Ct);
        }

        var (exit, text) = await run.WaitAsync(TestWait.Hang);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("--no-wait", early, StringComparison.Ordinal);
        Assert.Single(text.Split('\n'), line => line.StartsWith("Still waiting after 10 minutes.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_json_file_holds_each_run()
    {
        using var folder = new TempFolder("try");
        var path = folder.At("out.json");

        await TryAsync(new Claude(), $"summarise --item page --runs 2 --json {path}");

        var runs = JsonNode.Parse(File.ReadAllText(path))!["items"]![0]!["runs"]!.AsArray();
        Assert.Equal(2, runs.Count);
        Assert.Equal(1, (int)runs[0]!["calls"]!);
        Assert.True((int)runs[0]!["charsIn"]! > 0 && (int)runs[0]!["charsOut"]! > 0);
        Assert.NotNull(runs[0]!["seconds"]);
        Assert.Equal("Gates", (string?)runs[0]!["result"]!["title"]);
        Assert.Empty(runs[0]!["errors"]!.AsArray());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    /// <summary>Ends a program that a failed test left, before the folder that it runs in goes.</summary>
    private sealed class Running(Process process) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TestWait.Hang);
        }
    }

    private ProcessStartInfo Program(string folder, string cli, params string[] more)
    {
        var dll = typeof(TryCommand).Assembly.Location;
        var tests = typeof(TryCommandTests).Assembly.Location;
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
        foreach (var argument in (string[])["exec", "--depsfile", Path.ChangeExtension(tests, ".deps.json"), "--runtimeconfig", Path.ChangeExtension(tests, ".runtimeconfig.json"),
            dll, "try", "summarise", "--item", "page", .. more])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["Store__Provider"] = "Postgres";
        start.Environment["Queue__Provider"] = "Postgres";
        start.Environment["Postgres__ConnectionString"] = connectionString;
        start.Environment["Knowledge__Owner"] = Me;
        start.Environment["Claude__Path"] = cli;
        start.Environment.Remove("SQUIRREL_CLAUDE_USER");
        return start;
    }

    private static async Task SignalAsync(Process process, string signal)
    {
        using var kill = Process.Start("kill", [signal, process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        await kill.WaitForExitAsync();
    }

    [Theory]
    [InlineData("-INT")]
    [InlineData("-TERM")]
    [InlineData("-HUP")]
    [InlineData("-QUIT")]
    public async Task A_stop_signal_during_a_call_leaves_no_temporary_folder(string signal)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var folder = new TempFolder("try");
        using var temporary = new TempFolder("tmpdir");
        var cli = folder.At("claude");
        FakeExecutable.Write(cli, "#!/bin/sh\ncat > /dev/null\nsleep 60\n");
        var start = Program(folder.FullName, cli, "--yes");
        start.Environment["TMPDIR"] = temporary.FullName;

        using var process = Process.Start(start)!;
        await using var running = new Running(process);
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await TestWait.UntilAsync(() => Directory.GetDirectories(temporary.FullName, "squirrel-claude-*").Length > 0 || process.HasExited);
        Assert.False(process.HasExited, "the program ended before its call: " + (process.HasExited ? await output + await errors : ""));
        await SignalAsync(process, signal);
        await process.WaitForExitAsync().WaitAsync(TestWait.Hang);

        Assert.Equal(130, process.ExitCode);
        Assert.Empty(Directory.GetFileSystemEntries(temporary.FullName, "squirrel-*"));
    }

    [Fact]
    public async Task Ctrl_C_stops_the_program_at_its_question()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var folder = new TempFolder("try");
        var start = Program(folder.FullName, "/bin/false");
        start.RedirectStandardInput = true;

        using var process = Process.Start(start)!;
        await using var running = new Running(process);
        var seen = new System.Text.StringBuilder();
        var next = new char[1];
        while (!seen.ToString().Contains("Go on? [y/N] ", StringComparison.Ordinal))
        {
            Assert.Equal(1, await process.StandardOutput.ReadAsync(next).AsTask().WaitAsync(TestWait.Hang));
            seen.Append(next[0]);
        }

        await SignalAsync(process, "-INT");

        await process.WaitForExitAsync().WaitAsync(TestWait.Hang);

        Assert.Equal(130, process.ExitCode);
    }

    [Fact]
    public async Task The_worker_program_runs_try_with_the_configuration_of_the_worker()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var folder = new TempFolder("try");
        var cli = Path.Combine(folder.FullName, "claude");
        FakeExecutable.Write(cli, "#!/bin/sh\ncat > /dev/null\necho '{\"is_error\":false,\"structured_output\":{\"summary\":\"From the program.\",\"title\":\"T\",\"tags\":[]}}'\n");

        var start = Program(folder.FullName, cli, "--yes");
        var before = await DatabaseAsync();

        using var process = Process.Start(start)!;
        await using var running = new Running(process);
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TestWait.Hang);

        Assert.True(process.ExitCode == 0, await output + await errors);
        Assert.Contains("summary: From the program.", await output, StringComparison.Ordinal);
        Assert.Empty(await errors);
        Assert.DoesNotContain("info:", await output, StringComparison.Ordinal);
        Assert.Equal(before, await DatabaseAsync());
    }
}
