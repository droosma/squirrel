using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

public sealed class CaseRunnerTests : IDisposable
{
    private const string Reel = "https://www.instagram.com/p/DhKKeycz8wB/";
    private const string Article = "https://claude.dev/blog/rethinking-claude-code-best-practices/";
    private const string Enforce = "Enforce hard rules with mechanisms, not with text";
    private const string Short = "Keep prompts and memory files short";
    private const string Deny = "Set deny rules for actions you cannot undo";
    private const string Caught = "People caught 14% of commands";
    private const string Stopped = "Auto mode caught 89% of commands";

    private readonly TempFolder folderFolder = new("cases");
    private string folder => folderFolder.FullName;
    private readonly Claude claude = new();
    private readonly HashSet<string> gone = [];
    private readonly Dictionary<string, string> captions = [];

    public void Dispose() => folderFolder.Dispose();

    private sealed class Claude : IClaudeCli
    {
        public int Calls { get; private set; }

        public Dictionary<string, string[]> LearningsOf { get; } = new() { ["REEL"] = [Enforce, Short], ["ARTICLE"] = [Enforce, Short] };

        public HashSet<(string, string)> AlsoSame { get; } = [];

        public HashSet<(string, string)> NeverSame { get; } = [];

        public bool Limit { get; set; }

        public int LimitAfter { get; set; } = int.MaxValue;

        public Action? Cancel { get; set; }

        public string? Broken { get; set; }

        public bool Misfit { get; set; }

        public List<string> Prompts { get; } = [];

        public string[] EntriesOfKind { get; set; } = [];

        public string[] FactsOfArticle { get; set; } = [];

        public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            var schema = arguments[arguments.ToList().IndexOf("--json-schema") + 1];
            Prompts.Add(string.Join('\n', arguments));
            Cancel?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Broken is { } broken && schema.Contains(broken, StringComparison.Ordinal))
            {
                return Task.FromResult(new ClaudeCliResult(1, """{"is_error":true,"result":"the model is not there"}""", ""));
            }

            if (Misfit && schema.Contains("\"pairs\"", StringComparison.Ordinal))
            {
                return Task.FromResult(LearningCli.Success(new { wrong = true }));
            }

            return Task.FromResult(Limit || Calls > LimitAfter ? new ClaudeCliResult(1, """{"is_error":true,"result":"Claude usage limit reached"}""", "") : Answer(schema, stdin));
        }

        private ClaudeCliResult Answer(string schema, string stdin)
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
                        var text = (string)n!["text"]!;
                        var known = lists[1].FirstOrDefault(k => !NeverSame.Contains((text, (string)k!["text"]!))
                            && ((string)k!["text"]! == text || AlsoSame.Contains((text, (string)k!["text"]!))));
                        return new { @new = (string)n["id"]!, known = (string?)known?["id"], verdict = known is null ? "none" : "same", doubt = false, reason = "" };
                    }),
                });
            }

            if (schema.Contains("\"entries\"", StringComparison.Ordinal))
            {
                return LearningCli.Success(new { entries = EntriesOfKind.Select(text => new { text, detail = "", quote = "" }) });
            }

            if (schema.Contains("\"learnings\"", StringComparison.Ordinal))
            {
                var texts = LearningsOf.First(l => stdin.Contains(l.Key, StringComparison.Ordinal)).Value;
                return LearningCli.Success(new { learnings = texts.Select(text => new { text, why = "rules", how = "", quote = "" }), facts = (stdin.Contains("ARTICLE", StringComparison.Ordinal) ? FactsOfArticle : []).Select(text => new { text, detail = "", quote = "" }) });
            }

            if (schema.Contains("\"things\"", StringComparison.Ordinal))
            {
                string[] tools = stdin.Contains("FOURTOOLS", StringComparison.Ordinal)
                    ? ["Elephant Goldfish Model", "Stitch Skills", "Google Workspace CLI", "Agent Skills"]
                    : stdin.Contains("FIVE new tools", StringComparison.Ordinal) ? ["Antialgorithm", "AI Studio", "Visualize", "Shorts Studio", "Sprite Stacking"]
                    : [];
                return LearningCli.Success(new
                {
                    things = tools.Select(name => (object)new { kind = "tool", name, maker = "", said = "", rating = "", seen = new[] { "caption" }, clues = Array.Empty<object>() })
                        .Concat(stdin.Contains("REEL", StringComparison.Ordinal)
                            ?
                            [
                                new
                                {
                                    kind = "article", name = "the article", maker = "Anthropic", said = "", rating = "", seen = new[] { "caption" },
                                    clues = new[] { new { key = "search", value = "claude" }, new { key = "fact", value = "14% of commands" }, new { key = "fact", value = "89% caught" } },
                                },
                            ]
                            : Array.Empty<object>()),
                });
            }

            if (schema.Contains("\"topics\"", StringComparison.Ordinal))
            {
                return LearningCli.Success(new
                {
                    topics = Array.Empty<object>(),
                    entities = Array.Empty<object>(),
                    claims = Array.Empty<object>(),
                    questions = Array.Empty<string>(),
                });
            }

            return LearningCli.Success(new { summary = "Rules belong in code.", title = "Rules", tags = new[] { "ai" } });
        }
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;

        public string ApplicationName { get; set; } = "Squirrel.Worker";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static HttpResponseMessage Json(object value) => StubHttp.Html(JsonSerializer.Serialize(value), "application/json");

    private HttpMessageHandler Web() => new StubHttp(request =>
    {
        var url = request.RequestUri!;
        if (gone.Contains(url.AbsoluteUri))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (url.Host == "www.instagram.com")
        {
            var caption = captions.GetValueOrDefault(url.AbsoluteUri, "REEL says that a rule in a prompt is only a wish.");
            return StubHttp.Html($"<html><head><meta property=\"og:title\" content=\"sam on Instagram: &quot;{caption}&quot;\"></head><body></body></html>");
        }

        if (url.Host == "claude.dev" && url.AbsolutePath.StartsWith("/blog/rethinking", StringComparison.Ordinal))
        {
            var text = string.Join(' ', Enumerable.Repeat("ARTICLE: people caught 14% of commands and auto mode 89% caught them.", 30));
            return StubHttp.Html($"<html><head><title>Best practices</title></head><body><article><h1>Best practices</h1><p>{text}</p></article></body></html>");
        }

        if (url.Host == "hn.algolia.com")
        {
            return Json(new { hits = new[] { new { objectID = "1", title = "Best practices", url = Article, created_at = "2026-12-20T10:00:00Z" } } });
        }

        if (url.Host == "api.github.com" && url.AbsolutePath.Split('/') is [_, "repos", var owner, var repo])
        {
            return Json(new { full_name = $"{owner}/{repo}", html_url = $"https://github.com/{owner}/{repo}", description = "tool", stargazers_count = 5 });
        }

        return url.Host == "api.github.com" ? Json(new { items = Array.Empty<object>() }) : new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    private void Case(string name, object content) => File.WriteAllText(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(content));

    private async Task<(int Exit, string Output)> RunAsync(string command = "--cases --yes", string? cases = null, IHandler? extract = null,
        CancellationToken ct = default, bool warnings = false, string? token = null)
    {
        var services = new ServiceCollection();
        if (warnings)
        {
            services.AddSingleton(Warnings.Kinds());
        }

        services.AddSquirrelStorage(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory",
            ["Queue:Provider"] = "InMemory",
        }).Build());
        await using var storage = services.BuildServiceProvider();
        var output = new StringWriter();
        var settings = new CaseSettings(new ConfigurationBuilder().Build(), new Environment())
        {
            Cache = Path.Combine(folder, "kept"),
            Scores = Path.Combine(folder, "scores.md"),
            Folder = cases ?? folder,
            Replace = s =>
            {
                s.AddSingleton<IYtDlpRunner>(new FakeYtDlp(_ => new YtDlpResult(1, "", "login required")));
                if (extract is not null)
                {
                    s.Insert(0, ServiceDescriptor.Singleton(extract));
                }
            },
        };
        var environment = new TryEnvironment(new ClaudeOptions(), new FetchOptions { MinInterval = TimeSpan.Zero }, OwnerPolicy.FromConfiguration(null, null),
            new WorkerOptions().Lanes, claude, new StringReader("n"), output)
        {
            Web = Web,
            Cases = settings,
            GitHub = new GitHubOptions { Token = token },
            Prompts = warnings ? Warnings.Prompts() : PromptFile.LoadAll(),
        };
        var exit = await TryCommand.RunAsync(command.Split(' '), storage, environment, ct);
        return (exit, output.ToString());
    }

    private static string Row(string output, string name, string step) =>
        string.Join(' ', output.Split('\n').Single(l => l.StartsWith(name + " ", StringComparison.Ordinal) && l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1] == step)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(2).Take(5));

    [Fact]
    public async Task The_shipped_cases_give_a_score_for_each_step()
    {
        captions["https://www.instagram.com/p/DhQYMHcvjAz/"] = "FOURTOOLS: https://github.com/google/elephant-goldfish-model https://github.com/google-labs-code/stitch-skills https://github.com/googleworkspace/cli https://github.com/addyosmani/agent-skills";
        captions["https://www.instagram.com/p/DhJdxBWBgH4/"] = "The code is at https://github.com/RinDig/icm-architect";
        captions["https://www.instagram.com/reels/Dhcq5cjBxFq/"] = "FIVE new tools: https://github.com/mankidev/antialgorithm https://github.com/scrolltide/ai-studio-skill https://github.com/Aaryan1524/Visualize https://github.com/fahniazz/shorts-studio-skills https://github.com/danielwh2/ply2d";
        claude.LearningsOf["github.com"] = ["Try new tools"];
        claude.FactsOfArticle = [.. ExtractionCase.Load(Path.Combine(AppContext.BaseDirectory, "cases"))
            .Single(c => c.Url == Article && c.Extracts is not null).Extracts![ExtractKinds.Facts]];
        foreach (var name in new[] { "1-reel-four-tools", "2-reel-video-and-repository", "3-reel-heard-site", "4-article-claude-code-best-practices", "5-reel-five-tools" })
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "cases", name + ".json"), Path.Combine(folder, name + ".json"));
        }

        var (exit, output) = await RunAsync();

        Assert.True(exit == 0, output);
        Assert.Equal("4 of 4 0 0", Row(output, "1-reel-four-tools", "tools")[..10]);
        Assert.StartsWith("4 of 4 0 0", Row(output, "1-reel-four-tools", "repositories"), StringComparison.Ordinal);
        Assert.StartsWith("5 of 5 0 0", Row(output, "5-reel-five-tools", "repositories"), StringComparison.Ordinal);
        Assert.StartsWith("1 of 1 0 0", Row(output, "2-reel-video-and-repository", "repositories"), StringComparison.Ordinal);
        foreach (var (step, found) in new[] { ("articles", "1 of 1"), ("tools", "0 of 0"), ("repositories", "0 of 0"), ("learnings", "2 of 2"), ("together", "1 of 1"), ("apart", "1 of 1") })
        {
            Assert.StartsWith($"{found} 0 0", Row(output, "3-reel-heard-site", step), StringComparison.Ordinal);
        }

        Assert.StartsWith("2 of 2 0 0", Row(output, "4-article-claude-code-best-practices", "learnings"), StringComparison.Ordinal);
        Assert.StartsWith("3 of 3 0 0", Row(output, "4-article-claude-code-best-practices", "extracts.facts"), StringComparison.Ordinal);
        Assert.Contains("There is no earlier score", output, StringComparison.Ordinal);
        Assert.Matches($@"row for docs/extraction-scores\.md: \| dev \(\d{{4}}-\d\d-\d\d\) \| 1 \| 30 \| 30 \| 0 \| {claude.Calls} \|", output);
    }

    [Fact]
    public void Each_shipped_case_names_only_kinds_of_thing_that_exist()
    {
        var kinds = ThingKind.LoadAll(ThingKind.FinderNames).Select(k => k.Name).ToList();
        var cases = ExtractionCase.Load(Path.Combine(AppContext.BaseDirectory, "cases"));

        Assert.NotEmpty(cases);
        Assert.All(cases.SelectMany(c => c.Things?.Keys ?? Enumerable.Empty<string>()), kind => Assert.Contains(kind, kinds));
    }

    [Fact]
    public async Task The_things_of_a_case_are_scored_for_each_kind()
    {
        captions["https://www.instagram.com/p/DhQYMHcvjAz/"] = "FOURTOOLS are the four tools that this long made-up caption presents.";
        Case("a", new { url = "https://www.instagram.com/p/DhQYMHcvjAz/", things = new { tool = new[] { "Stitch Skills", "agent-skills", "Nothing" } } });
        claude.LearningsOf["FOURTOOLS"] = [];

        var (exit, output) = await RunAsync();

        Assert.True(exit == 0, output);
        Assert.StartsWith("2 of 3 1 2", Row(output, "a", "things.tool"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_kind_of_thing_of_which_nothing_is_found_is_missing()
    {
        Case("a", new { url = Article, things = new { tool = new[] { "Stitch Skills" } } });

        var (exit, output) = await RunAsync();

        Assert.True(exit == 0, output);
        Assert.StartsWith("0 of 1 1 0", Row(output, "a", "things.tool"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_case_with_an_unknown_kind_of_thing_is_refused_before_any_call()
    {
        Case("a", new { url = Article, things = new { nosuchkind = new[] { "Arrival" } } });

        var (exit, output) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("there is no kind of thing 'nosuchkind'", output, StringComparison.Ordinal);
        Assert.Equal(0, claude.Calls);
    }

    [Fact]
    public async Task A_missing_learning_one_too_many_and_a_joined_pair_are_counted_and_the_last_score_is_compared()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce, Short }, apart = new[] { new[] { Deny, Enforce } } });
        claude.LearningsOf["ARTICLE"] = [Enforce, "Buy more memory"];
        claude.AlsoSame.Add((Deny, Enforce));
        await File.WriteAllTextAsync(Path.Combine(folder, "scores.md"), "| Version | Runs | Found | Expected | Not expected | Calls | Characters |\n|---|---|---|---|---|---|---|\n| 0.1.0 | 1 | 3 | 3 | 0 | 9 | 100 |\n");

        var (exit, output) = await RunAsync("--cases --runs 2 --yes");

        Assert.True(exit == 0, output);
        Assert.StartsWith("2 of 4 2 2", Row(output, "a", "learnings"), StringComparison.Ordinal);
        Assert.StartsWith("0 of 2 0 2", Row(output, "a", "apart"), StringComparison.Ordinal);
        Assert.Contains($"missing: {Short} (2 of 2 run(s))", output, StringComparison.Ordinal);
        Assert.Contains("not expected: Buy more memory (2 of 2 run(s))", output, StringComparison.Ordinal);
        Assert.Contains($"not expected: joined: {Deny} + {Enforce} (2 of 2 run(s))", output, StringComparison.Ordinal);
        Assert.Contains("total: 33% found (2 of 6), 2 not expected per run", output, StringComparison.Ordinal);
        Assert.Contains("last score (0.1.0): 100% found (3 of 3), 0 not expected per run. Now it is worse.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_learning_that_is_only_in_apart_is_not_expected()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce, Short }, apart = new[] { new[] { Deny, Enforce } } });
        claude.LearningsOf["ARTICLE"] = [Enforce, Short, Deny];

        var (exit, output) = await RunAsync();

        Assert.True(exit == 0, output);
        Assert.StartsWith("2 of 2 0 1", Row(output, "a", "learnings"), StringComparison.Ordinal);
        Assert.Contains($"not expected: {Deny} (1 of 1 run(s))", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/srv/cases", "/srv/cases")]
    [InlineData(null, "/var/lib/squirrel/cases")]
    public void The_texts_are_kept_in_the_folder_that_the_script_names(string? named, string folder) =>
        Assert.Equal(folder, new CaseSettings(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SQUIRREL_CASES_DIR"] = named }).Build(), new Environment()).Cache);

    [Fact]
    public void The_percent_is_not_rounded_down_by_floating_point() =>
        Assert.StartsWith("58% found", new ScoreRow("a", 1, 29, 50, 0, 1, 1).Text, StringComparison.Ordinal);

    [Fact]
    public async Task Learnings_of_two_links_that_do_not_join_are_missing()
    {
        Case("a", new { url = Reel, together = new[] { new[] { Article, Enforce } } });
        claude.NeverSame.Add((Enforce, Enforce));
        claude.LearningsOf["REEL"] = ["Rules in code"];
        claude.LearningsOf["ARTICLE"] = ["Rules as gates"];
        claude.AlsoSame.Add(("Rules in code", Enforce));
        claude.AlsoSame.Add(("Rules as gates", Enforce));

        var (_, output) = await RunAsync();

        Assert.StartsWith("0 of 1 1 0", Row(output, "a", "together"), StringComparison.Ordinal);
        Assert.Contains($"missing: {Enforce} (not joined with {Article})", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_that_is_gone_since_the_last_fetch_uses_the_kept_text_and_says_so()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce, Short } });
        await RunAsync();
        gone.Add(Article);

        var (kept, without) = await RunAsync();
        var (exit, output) = await RunAsync("--cases --fetch --yes");

        Assert.True(kept == 0 && exit == 0, output);
        Assert.DoesNotContain("could not be read", without, StringComparison.Ordinal);
        Assert.Contains($"{Article} could not be read", output, StringComparison.Ordinal);
        Assert.Contains("The kept text of ", output, StringComparison.Ordinal);
        Assert.StartsWith("2 of 2 0 0", Row(output, "a", "learnings"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_that_never_could_be_read_fails_the_run_and_gives_no_row_to_keep()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });
        gone.Add(Article);

        var (exit, output) = await RunAsync();

        Assert.Equal(1, exit);
        Assert.Contains($"error: {Article} could not be read", output, StringComparison.Ordinal);
        Assert.StartsWith("0 of 1 1 0", Row(output, "a", "learnings"), StringComparison.Ordinal);
        Assert.Contains("This score is not complete", output, StringComparison.Ordinal);
        Assert.Equal(0, claude.Calls);
    }

    [Fact]
    public async Task Entries_of_a_kind_are_missing_for_a_page_that_could_not_be_read()
    {
        Case("a", new { url = Article, extracts = new { warnings = new[] { Enforce, Short } } });
        gone.Add(Article);

        var (exit, output) = await RunAsync(warnings: true);

        Assert.Equal(1, exit);
        Assert.StartsWith("0 of 2 2 0", Row(output, "a", Warnings.Step), StringComparison.Ordinal);
        Assert.Contains($"missing: {Enforce} (1 of 1 run(s))", output, StringComparison.Ordinal);
        Assert.Contains($"missing: {Short} (1 of 1 run(s))", output, StringComparison.Ordinal);
        Assert.Equal(0, claude.Calls);
    }

    [Fact]
    public async Task A_usage_limit_stops_and_gives_no_row_to_keep()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });
        claude.Limit = true;

        var (exit, output) = await RunAsync();

        Assert.Equal(1, exit);
        Assert.Equal(1, claude.Calls);
        Assert.Contains("Stopped at run 1: blocked-quota", output, StringComparison.Ordinal);
        Assert.DoesNotContain("row for docs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_case_file_with_an_unknown_field_fails_with_its_name()
    {
        Case("wrong", new { url = Article, learning = new[] { Enforce } });

        var (exit, output) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("wrong.json", output, StringComparison.Ordinal);
        Assert.Contains("'learning'", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"why":"x"}""", "has no url")]
    [InlineData("""{"url":"https://example.com/","apart":[["one"]]}""", "two texts")]
    [InlineData("""{"url":"https://example.com/","tools":["a"],"same":{"b":["c"]}}""", "each entry of same")]
    [InlineData("""{"url":"https://example.com/","tools":["a"],"same":{"a":null}}""", "each entry of same")]
    public async Task A_case_file_that_is_not_right_is_refused(string content, string reason)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, "wrong.json"), content);

        var (exit, output) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains(reason, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("learnings --cases")]
    [InlineData("--cases --item a")]
    [InlineData("learnings --item a --fetch")]
    [InlineData("learnings --item a --resume b")]
    public async Task Cases_do_not_mix_with_the_try_of_one_step(string command)
    {
        var (exit, output) = await RunAsync(command);

        Assert.Equal(2, exit);
        Assert.Contains("usage: squirrel-try", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_expected_entries_of_a_kind_are_scored()
    {
        Case("a", new { url = Article, extracts = new { warnings = new[] { Enforce, Short } } });
        claude.EntriesOfKind = [Enforce, Deny];

        var (exit, output) = await RunAsync(warnings: true);

        Assert.True(exit == 0, output);
        Assert.StartsWith("1 of 2 1 1", Row(output, "a", Warnings.Step), StringComparison.Ordinal);
        Assert.Contains($"missing: {Short} (1 of 1 run(s))", output, StringComparison.Ordinal);
        Assert.Contains($"not expected: {Deny} (1 of 1 run(s))", output, StringComparison.Ordinal);
        Assert.DoesNotContain("no expected entries", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_kind_without_expected_entries_is_named_and_makes_no_call()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce, Short } });

        var (exit, output) = await RunAsync(warnings: true);

        Assert.True(exit == 0, output);
        Assert.Contains($"{Warnings.Step}: no expected entries", output, StringComparison.Ordinal);
        Assert.DoesNotContain(claude.Prompts, p => p.Contains("warnings of the page", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_expected_facts_are_scored_with_no_call_for_the_extraction()
    {
        Case("a", new { url = Article, extracts = new { facts = new[] { Caught, Stopped } } });
        claude.LearningsOf["ARTICLE"] = [];
        claude.FactsOfArticle = [Caught, "Claude Code has a sandbox"];

        var (exit, output) = await RunAsync();

        Assert.True(exit == 0, output);
        Assert.StartsWith("1 of 2 1 1", Row(output, "a", "extracts.facts"), StringComparison.Ordinal);
        Assert.Matches(@"extracts\.facts +1 of 2 +1 +1 +1 ", output);
        Assert.Contains($"missing: {Stopped} (1 of 1 run(s))", output, StringComparison.Ordinal);
        Assert.Contains("not expected: Claude Code has a sandbox (1 of 1 run(s))", output, StringComparison.Ordinal);
        Assert.Single(claude.Prompts, p => p.Contains("\"facts\"", StringComparison.Ordinal));
        Assert.Single(claude.Prompts, p => p.Contains("\"pairs\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_case_without_expected_facts_has_no_line_for_facts_and_no_call()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce, Short } });
        claude.FactsOfArticle = [Caught];

        var (exit, output) = await RunAsync();

        Assert.True(exit == 0, output);
        Assert.DoesNotContain("facts", output, StringComparison.Ordinal);
        Assert.Single(claude.Prompts, p => p.Contains("\"pairs\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_changed_file_of_a_kind_is_scored()
    {
        Case("a", new { url = Article, extracts = new { warnings = new[] { Enforce } } });
        claude.EntriesOfKind = [Enforce];
        var prompt = Path.Combine(folder, Warnings.Step + ".md");
        await File.WriteAllTextAsync(prompt, Warnings.Prompt().Replace("List at most", "MY OWN: at most", StringComparison.Ordinal));

        var (exit, output) = await RunAsync($"--cases --yes --prompt {prompt}", warnings: true);

        Assert.True(exit == 0, output);
        Assert.Contains(claude.Prompts, p => p.Contains("MY OWN: at most 2", StringComparison.Ordinal));
        Assert.StartsWith("1 of 1 0 0", Row(output, "a", Warnings.Step), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"url":"https://example.com/","extracts":{"nosuchkind":["one"]}}""", "there is no kind 'nosuchkind' with a prompt file")]
    [InlineData("""{"url":"https://example.com/","extracts":{"warnings":null}}""", "each kind of extracts has a list")]
    public async Task Entries_of_a_case_that_are_not_right_are_refused(string content, string reason)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, "wrong.json"), content);

        var (exit, output) = await RunAsync(warnings: true);

        Assert.Equal(2, exit);
        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.Equal(0, claude.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_call_of_a_kind_gives_no_row_to_keep(bool limit)
    {
        Case("a", new { url = Article, extracts = new { warnings = new[] { Enforce } } });
        claude.Broken = "\"entries\"";
        claude.Limit = limit;

        var (exit, output) = await RunAsync(warnings: true);

        Assert.Equal(1, exit);
        Assert.Contains(limit ? "Stopped at run 1: blocked-quota" : $"{Article}: {Warnings.Step}: ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("row for docs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_call_is_made_without_a_yes()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });

        var (exit, output) = await RunAsync("--cases");

        Assert.Equal(1, exit);
        Assert.Contains("Nothing was run.", output, StringComparison.Ordinal);
        Assert.Equal(0, claude.Calls);
    }

    private sealed class Deaf : IHandler
    {
        public string Step => PipelineSteps.Extract;

        public string Name => "Deaf";

        public string Version => "1";

        public string Configuration => "";

        public IReadOnlyList<string> Inputs => [];

        public bool CanHandle(CaptureItem item) => true;

        public Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
        {
            context.Text = "REEL caption only";
            return Task.FromResult(StepOutcome.Done(new JsonObject { ["audioError"] = "instagram-extractor-failed: login required" }));
        }
    }

    [Fact]
    public async Task A_reel_without_its_transcript_is_not_kept()
    {
        Case("a", new { url = Reel, learnings = new[] { Enforce } });

        var (exit, output) = await RunAsync(extract: new Deaf());

        Assert.Equal(1, exit);
        Assert.Contains($"error: {Reel} could not be read: instagram-extractor-failed: login required", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(folder, "kept")));
    }

    [Theory]
    [InlineData("\"learnings\"", "learnings")]
    [InlineData("\"topics\"", "distil")]
    public async Task A_step_that_fails_is_named_and_gives_no_row_to_keep(string schema, string step)
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });
        claude.Broken = schema;

        var (exit, output) = await RunAsync();

        Assert.Equal(1, exit);
        Assert.Contains($"error at run 1, {Article}: {step}: ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("row for docs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_compare_answer_that_does_not_fit_stops_and_the_table_is_still_shown()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });
        claude.Misfit = true;

        var (exit, output) = await RunAsync();

        Assert.Equal(1, exit);
        Assert.Contains("total: ", output, StringComparison.Ordinal);
        Assert.Contains("Stopped at run 1: ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("row for docs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ctrl_C_ends_with_130_and_no_row_to_keep()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });
        using var cancel = new CancellationTokenSource();
        claude.Cancel = cancel.Cancel;

        var (exit, output) = await RunAsync(ct: cancel.Token);

        Assert.Equal(130, exit);
        Assert.Contains("Stopped by Ctrl-C at run 1.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("row for docs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changed_prompt_of_any_step_is_scored_and_the_scores_go_into_the_json_file()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });
        var prompt = Path.Combine(folder, "learnings.extract.md");
        var source = File.ReadAllText(Path.Combine(Root(), "src", "Squirrel.Pipeline", "Prompts", "learnings.extract.md"));
        await File.WriteAllTextAsync(prompt, source.Replace("# Request", "MY OWN RULE\n# Request", StringComparison.Ordinal));
        var json = Path.Combine(folder, "result.out");

        var (exit, output) = await RunAsync($"--cases --yes --prompt {prompt} --json {json}");

        Assert.True(exit == 0, output);
        Assert.Contains(claude.Prompts, p => p.Contains("MY OWN RULE", StringComparison.Ordinal));
        Assert.Contains("A prompt is replaced: there is no row to keep.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("row for docs", output, StringComparison.Ordinal);
        using var written = JsonDocument.Parse(await File.ReadAllTextAsync(json));
        Assert.Equal("learnings", written.RootElement.GetProperty("scores")[0].GetProperty("step").GetString());
    }

    [Fact]
    public async Task A_run_above_200_calls_asks_once_and_goes_in_batches()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce, Short } });

        var (exit, output) = await RunAsync("--cases --runs 20");

        Assert.Equal(1, exit);
        Assert.Contains("20 run(s), at most 260 calls to Claude, in 2 batches.", output, StringComparison.Ordinal);
        Assert.Single(output.Split("Go on?").Skip(1));
        Assert.Equal(0, claude.Calls);

        (exit, output) = await RunAsync("--cases --runs 20 --yes");

        Assert.True(exit == 0, output);
        Assert.Contains("batch 1 of 2: at most 195 calls.", output, StringComparison.Ordinal);
        Assert.Contains("batch 2 of 2: at most 65 calls.", output, StringComparison.Ordinal);
        Assert.StartsWith("40 of 40", Row(output, "a", "learnings"), StringComparison.Ordinal);
    }

    private void TwoCasesOfTwoLinks()
    {
        Case("a", new { url = Reel, learnings = new[] { Enforce, Short }, together = new[] { new[] { Article, Enforce } } });
        Case("b", new { url = Article, learnings = new[] { Enforce, Short } });
    }

    private int Extractions() => claude.Prompts.Count(p => p.Contains("\"learnings\"", StringComparison.Ordinal));

    private static string Table(string output) => output[output.IndexOf("case  ", StringComparison.Ordinal)..output.IndexOf("total: ", StringComparison.Ordinal)];

    private string[] Unfinished() => Directory.Exists(Path.Combine(folder, "kept")) ? Directory.GetFiles(Path.Combine(folder, "kept"), "unfinished-*") : [];

    [Theory]
    [InlineData(9)]
    [InlineData(14)]
    [InlineData(20)]
    public async Task A_run_that_a_limit_stops_goes_on_without_doing_a_link_twice(int after)
    {
        TwoCasesOfTwoLinks();
        var (_, whole) = await RunAsync("--cases --runs 2 --yes");
        var extractions = Extractions();
        claude.Prompts.Clear();
        var file = Path.Combine(folder, "progress.out");
        var start = claude.Calls;
        claude.LimitAfter = start + after;

        var (stopped, first) = await RunAsync($"--cases --runs 2 --yes --resume {file}");
        claude.LimitAfter = int.MaxValue;
        var cut = claude.Prompts.Count(p => p.Contains("\"learnings\"", StringComparison.Ordinal));
        var (exit, second) = await RunAsync($"--cases --runs 2 --yes --resume {file}");

        Assert.Equal(1, stopped);
        Assert.Contains("run the same command again", first, StringComparison.Ordinal);
        Assert.DoesNotContain("row for docs", first, StringComparison.Ordinal);
        Assert.True(exit == 0, second);
        Assert.Equal(Table(whole).Split('\n').Select(Scored), Table(second).Split('\n').Select(Scored));
        Assert.InRange(Extractions(), extractions, extractions + (cut > 0 ? 1 : 0));
        Assert.Contains($") | 2 | 10 | 10 | 0 | {claude.Calls - start} |", second, StringComparison.Ordinal);
        Assert.False(File.Exists(file));

        static string Scored(string line) => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(7));
    }

    [Fact]
    public async Task A_stop_without_resume_names_the_file_to_go_on_with()
    {
        TwoCasesOfTwoLinks();
        Case("b", new { url = Article, apart = new[] { new[] { Deny, Enforce } } });
        await RunAsync();
        claude.LimitAfter = 2 * claude.Calls - 1;

        var (_, first) = await RunAsync();
        var file = Assert.Single(Unfinished());
        claude.LimitAfter = int.MaxValue;
        var (exit, second) = await RunAsync($"--cases --yes --resume {file}");

        Assert.Contains($"add --resume {file} to the same command", first, StringComparison.Ordinal);
        Assert.True(exit == 0, second);
        Assert.Contains("Going on: 1 of 2 case run(s) are done.", second, StringComparison.Ordinal);
        Assert.Empty(Unfinished());
    }

    [Fact]
    public async Task A_stop_before_anything_was_kept_leaves_no_file()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });
        claude.Limit = true;

        var (_, output) = await RunAsync();

        Assert.DoesNotContain("progress is kept", output, StringComparison.Ordinal);
        Assert.Empty(Unfinished());
    }

    [Fact]
    public async Task A_case_that_could_not_be_read_runs_again()
    {
        Case("a", new { url = Article, learnings = new[] { Enforce, Short } });
        Case("b", new { url = Reel, learnings = new[] { Enforce, Short } });
        var file = Path.Combine(folder, "progress.out");
        gone.Add(Reel);
        await RunAsync($"--cases --yes --resume {file}");
        var extractions = Extractions();
        gone.Clear();

        var (exit, output) = await RunAsync($"--cases --yes --resume {file}");

        Assert.True(exit == 0, output);
        Assert.Equal(extractions + 1, Extractions());
        Assert.StartsWith("2 of 2 0 0", Row(output, "b", "learnings"), StringComparison.Ordinal);
        Assert.Contains(") | 1 | 4 | 4 | 0 |", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--runs 3", "is of another version, number of runs")]
    [InlineData("--runs 2 --fetch", "--fetch does not go with")]
    public async Task Progress_of_another_command_is_refused(string other, string reason)
    {
        TwoCasesOfTwoLinks();
        var file = Path.Combine(folder, "progress.out");
        claude.LimitAfter = 14;
        await RunAsync($"--cases --runs 2 --yes --resume {file}");
        var calls = claude.Calls;

        var (exit, output) = await RunAsync($"--cases {other} --yes --resume {file}");

        Assert.Equal(2, exit);
        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.Equal(calls, claude.Calls);
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"mark":"x"}""")]
    [InlineData("""{"mark":"x","done":[]}""")]
    public async Task A_file_that_is_not_progress_is_refused_and_not_touched(string content)
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });
        var file = Path.Combine(folder, "progress.out");
        await File.WriteAllTextAsync(file, content);

        var (exit, output) = await RunAsync($"--cases --yes --resume {file}");

        Assert.Equal(2, exit);
        Assert.Contains("is not a progress file of the cases.", output, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("token", false)]
    public async Task A_missing_GitHub_token_is_said(string? token, bool said)
    {
        Case("a", new { url = Article, learnings = new[] { Enforce } });

        var (_, output) = await RunAsync("--cases", token: token);

        Assert.Equal(said, output.Contains("There is no GitHub token (GitHub__Token)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Other_names_of_a_case_count_as_the_same()
    {
        captions["https://www.instagram.com/p/DhQYMHcvjAz/"] = "FOURTOOLS are the four tools that this long made-up caption presents.";
        claude.LearningsOf["FOURTOOLS"] = [];
        Case("a", new
        {
            url = "https://www.instagram.com/p/DhQYMHcvjAz/",
            tools = new[] { "EGM (Elephant-Goldfish Model)", "Workspace CLI", "Stitch Skills", "Agent Skills" },
            things = new { tool = new[] { "Workspace CLI" } },
            same = new Dictionary<string, string[]> { ["EGM (Elephant-Goldfish Model)"] = ["Elephant Goldfish Model"], ["Workspace CLI"] = ["gws", "Google Workspace CLI"] },
        });

        var (exit, output) = await RunAsync();

        Assert.True(exit == 0, output);
        Assert.StartsWith("4 of 4 0 0", Row(output, "a", "tools"), StringComparison.Ordinal);
        Assert.StartsWith("1 of 1 0 3", Row(output, "a", "things.tool"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(8, 0, "the same")]
    [InlineData(9, 0, "better")]
    [InlineData(7, 0, "worse")]
    [InlineData(9, 1, "mixed")]
    public void A_score_is_compared_with_the_last_one(int found, int unexpected, string verdict) =>
        Assert.Equal(verdict, new ScoreRow("b", 1, found, 10, unexpected, 1, 1).Against(new ScoreRow("a", 1, 8, 10, 0, 1, 1)));

    private static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Squirrel.slnx")))
        {
            folder = folder.Parent!;
        }

        return folder.FullName;
    }
}
