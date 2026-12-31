using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The prompt files (docs/pipeline-contract.md "Prompt files"): their texts, versions, load errors and header.</summary>
public class PromptFileTests
{
    private sealed record Recorded(int Version, string Hash);

    private const string Good = "---\nversion: 1\nolder: none\nmodel: default\n---\n# System\nSay {what}.\n# Request\nGo {now}.\n# Schema\n{\"type\":\"object\"}\n";

    private static readonly Dictionary<string, string> Values = new() { ["what"] = "hello" };

    private static PromptFile Parse(string content) => PromptFile.Parse("a.b", content, Values, ["now"]);

    /// <summary>The version of each file when its text moved out of the code. The golden files hold the texts of the code of before.</summary>
    [Theory]
    [InlineData("summarise.page", "summarise.page", 6)]
    [InlineData("distil.extract", "distil.extract", 5)]
    [InlineData("distil.resolve", "distil.resolve", 1)]
    [InlineData("things.article-choose", "articles.choose", 4)]
    [InlineData("things.article-check", "articles.check", 1)]
    [InlineData("learnings.extract", "learnings.extract", 2)]
    [InlineData("learnings.extract", "learnings.extract.reel", 2)]
    [InlineData("learnings.compare", "learnings.compare", 1)]
    [InlineData("learnings.confirm", "learnings.confirm", 1)]
    [InlineData("research.run", "research.run", 1)]
    [InlineData("research.findings", "research.findings", 1)]
    [InlineData("research.chat", "research.chat", 1)]
    [InlineData("research.search", "research.search", 1)]
    [InlineData("research.choice", "research.choice", 1)]
    [InlineData("ask.answer", "ask.answer", 1)]
    public void The_text_of_a_call_is_byte_for_byte_the_text_of_before(string name, string golden, int first)
    {
        var file = PromptFile.Load(name);
        if (file.Version != first)
        {
            return; // Changed on purpose since: versions.json holds the text from here.
        }

        (string, string)[] call = golden switch
        {
            "summarise.page" => [("tags", """["ai-skills","café"]""")],
            "distil.extract" => [("topics", "{topics}")],
            "learnings.extract" => [LearningPrompt.ExtractLimit(SourceTypes.Web), LearningPrompt.FactLimit(SourceTypes.Web, 8)],
            "learnings.extract.reel" => [LearningPrompt.ExtractLimit(SourceTypes.Instagram), LearningPrompt.FactLimit(SourceTypes.Instagram, 8)],
            _ => [],
        };
        var arguments = file.Arguments("", call).ToList();
        string After(string flag) => arguments[arguments.IndexOf(flag) + 1];

        Assert.Equal(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "prompts", golden + ".txt")),
            Encoding.UTF8.GetBytes($"# System\n{After("--system-prompt")}\n# Request\n{After("-p")}\n# Schema\n{After("--json-schema")}\n"));
    }

    [Fact]
    public void A_changed_prompt_has_a_new_version()
    {
        var recorded = JsonSerializer.Deserialize<Dictionary<string, Recorded>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "prompts", "versions.json")), JsonSerializerOptions.Web)!;
        var files = PromptFile.LoadAll().Values.Select(f => (f.Name, f.Version, Hash: Hash(f)))
            .ToList();

        var problems = files.Select(f => Problem(f.Name, f.Version, f.Hash, recorded.GetValueOrDefault(f.Name))).OfType<string>()
            .Concat(recorded.Keys.Except(files.Select(f => f.Name)).Select(n => $"Remove {n} from Prompts/versions.json."))
            .Concat(ThingKind.LoadAll(ThingKind.FinderNames).Select(KindProblem).OfType<string>())
            .Order()
            .ToList();

        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    [Theory]
    [InlineData(2, "new", "changed without a new version: raise `version`")]
    [InlineData(1, "new", "changed without a new version: raise `version`")]
    [InlineData(1, "old", "the version went down")]
    [InlineData(3, "new", "Set in Prompts/versions.json")]
    [InlineData(3, "old", "Set in Prompts/versions.json")]
    public void The_version_check_says_what_to_do(int version, string hash, string expected) =>
        Assert.Contains(expected, Problem("a.b", version, hash, new Recorded(2, "old")));

    [Fact]
    public void The_version_check_passes_an_unchanged_file_and_asks_for_a_new_one()
    {
        Assert.Null(Problem("a.b", 2, "old", new Recorded(2, "old")));
        Assert.Contains("\"a.b\": { \"version\": 1, \"hash\": \"x\" }", Problem("a.b", 1, "x", null));
    }

    private static string? Problem(string name, int version, string hash, Recorded? recorded) =>
        Problem($"Prompts/{name}.md", version, hash, recorded,
            $"Set in Prompts/versions.json: \"{name}\": {{ \"version\": {version}, \"hash\": \"{hash}\" }}");

    private static string? KindProblem(ThingKind kind)
    {
        using var reader = new StreamReader(typeof(ThingKind).Assembly.GetManifestResourceStream($"Things.{kind.Name}.md")!);
        var line = Regex.Match(reader.ReadToEnd().Split("\n---", 2)[0], @"^recorded: (\d+) ([0-9a-f]+)\r?$", RegexOptions.Multiline);
        var recorded = line.Success ? new Recorded(int.Parse(line.Groups[1].Value, CultureInfo.InvariantCulture), line.Groups[2].Value) : null;
        var hash = Hash(kind);
        return Problem($"Things/{kind.Name}.md", kind.Version, hash, recorded, $"Set in the header of Things/{kind.Name}.md: recorded: {kind.Version} {hash}");
    }

    private static string? Problem(string path, int version, string hash, Recorded? recorded, string entry) =>
        recorded switch
        {
            null => entry,
            _ when recorded.Hash != hash && version <= recorded.Version => $"{path} changed without a new version: raise `version` in the file, then run this test again.",
            _ when version < recorded.Version => $"{path}: the version went down from {recorded.Version} to {version}.",
            _ when recorded.Hash != hash || version != recorded.Version => entry,
            _ => null,
        };

    /// <summary>Everything of a file that reaches the model, with the values that are known at start.</summary>
    private static string Hash(PromptFile file)
    {
        (string, string)[] marks = [("tags", "{tags}"), ("topics", "{topics}"), ("limit", "{limit}"), ("factLimit", "{factLimit}"), ("kinds", "{kinds}")];
        var text = $"{file.Model}\n{file.SystemText(marks)}\n{file.RequestText(marks)}\n{file.Schema}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private static string Hash(ThingKind kind) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{kind.Name}\n{kind.Label}\n{kind.Tag}\n{kind.Max}\n{kind.Finder}\n{kind.MakesItem}\n{kind.Recognise}")))[..16];

    [Fact]
    public void A_call_fills_the_marks_of_system_and_request()
    {
        var file = Parse(Good);

        Assert.Equal(("Say hello.", "Go {x}.", "{\"type\":\"object\"}"), (file.SystemText(), file.RequestText(("now", "{x}")), file.Schema));
        Assert.Contains("Prompt file a.b.md: {now} has no value.", Assert.Throws<InvalidOperationException>(() => file.RequestText()).Message);
    }

    [Theory]
    [InlineData("---\nversion: 1", "version: 1", "the header")]
    [InlineData("version: 1\n", "", "`version` is missing")]
    [InlineData("version: 1", "version: 0", "`version` is not")]
    [InlineData("older: none\n", "", "`older` is missing")]
    [InlineData("older: none", "older: newest", "`older` is not")]
    [InlineData("older: none", "older: newest 0", "`older` is not")]
    [InlineData("model: default\n", "", "`model` is missing")]
    [InlineData("# System\n", "", "the part `# System` is missing")]
    [InlineData("# Request\n", "", "the part `# Request` is missing")]
    [InlineData("# Schema\n", "", "the part `# Schema` is missing")]
    [InlineData("Go {now}.\n", "", "the part `# Request` is empty")]
    [InlineData("Say {what}.\n# Request\nGo {now}.", "Say.\n# Schema\n{}\n# Request\nGo.", "not in the order")]
    [InlineData("{what}", "{who}", "{who} has no value")]
    [InlineData("{\"type\":\"object\"}", "{\"type\":", "the schema is not JSON")]
    [InlineData("{\"type\":\"object\"}", "[1]", "the schema is not a JSON object")]
    public void A_file_that_is_not_right_fails_with_its_name(string part, string with, string problem)
    {
        var content = part.StartsWith("---", StringComparison.Ordinal) ? Good.Replace(part, with) : Good.Replace(part, with, StringComparison.Ordinal);

        var error = Assert.Throws<InvalidOperationException>(() => Parse(content));

        Assert.StartsWith("Prompt file a.b.md: ", error.Message);
        Assert.Contains(problem, error.Message);
    }

    internal static Dictionary<string, string> Contents() => PromptFile.LoadAll().Keys.ToDictionary(n => n, n =>
    {
        using var reader = new StreamReader(typeof(PromptFile).Assembly.GetManifestResourceStream($"Prompts.{n}.md")!);
        return reader.ReadToEnd();
    });

    [Fact]
    public void A_missing_file_an_unused_file_and_a_step_with_two_older_values_fail()
    {
        var missing = Contents();
        missing.Remove("research.chat");
        var unused = Contents();
        unused["ask.other"] = Good;
        var mixed = Contents();
        mixed["distil.resolve"] = mixed["distil.resolve"].Replace("older: all", "older: none", StringComparison.Ordinal);

        string Fails(Dictionary<string, string> contents) => Assert.Throws<InvalidOperationException>(() => PromptFile.Read(contents)).Message;

        Assert.Equal("Prompt file research.chat.md: the file is missing.", Fails(missing));
        Assert.Equal("Prompt file ask.other.md: no call uses this file.", Fails(unused));
        Assert.Equal("Prompt file distil.resolve.md: `older` differs from distil.extract.md.", Fails(mixed));
    }

    private const string KindFile = "---\nversion: 1\nolder: none\nmodel: default\nkind: tools\n---\n# System\nList at most {limit} of {maxText}, {maxDetail}, {maxQuote}.\n# Request\nGo.\n# Schema\n{}\n";

    [Fact]
    public void A_file_of_an_extract_kind_needs_no_call_in_the_code()
    {
        var contents = Contents();
        contents["extracts.tools"] = KindFile;

        var file = PromptFile.Read(contents)["extracts.tools"];

        Assert.Equal(("tools", "List at most 4 of 300, 500, 200."), (file.Kind, file.SystemText(("limit", "4"))));
        Assert.All(PromptFile.LoadAll().Values.Where(f => f.Kind is not null), f => Assert.NotNull(ExtractKinds.Default.Find(f.Kind!)));
    }

    [Theory]
    [InlineData("extracts.tools", "kind: tools\n", "", "`kind` is not `tools`")]
    [InlineData("extracts.tools", "kind: tools", "kind: other", "`kind` is not `tools`")]
    [InlineData("ask.answer", "kind: tools", "kind: tools", "only a file extracts.<kind>.md has a `kind`")]
    public void A_kind_file_that_is_not_right_fails_with_its_name(string name, string part, string with, string problem)
    {
        var contents = Contents();
        contents[name] = KindFile.Replace(part, with, StringComparison.Ordinal);

        var error = Assert.Throws<InvalidOperationException>(() => PromptFile.Read(contents));

        Assert.Equal($"Prompt file {name}.md: {problem}.", error.Message);
    }

    [Fact]
    public void The_handler_version_goes_up_with_each_version_of_a_file()
    {
        PromptFile Version(int n) => Parse(Good.Replace("version: 1", $"version: {n}", StringComparison.Ordinal));

        Assert.Equal("5", PromptFile.HandlerVersion(Version(5), Version(1)));
        Assert.Equal("6", PromptFile.HandlerVersion(Version(5), Version(2)));
        Assert.Equal(("7", "5"), (KnowledgeDistil.CurrentVersion, ItemLearnings.CurrentVersion));
    }

    [Fact]
    public void A_file_with_its_own_model_uses_it_and_adds_it_to_the_configuration()
    {
        var own = Parse(Good.Replace("model: default", "model: haiku", StringComparison.Ordinal));
        var arguments = own.Arguments("sonnet", ("now", "x")).ToList();

        Assert.Equal("haiku", arguments[arguments.IndexOf("--model") + 1]);
        Assert.Equal("\nmodel.a.b=haiku", PromptFile.ModelOverrides(own, Parse(Good)));
        Assert.Contains("sonnet", Parse(Good).Arguments("sonnet", ("now", "x")));
    }

    [Theory]
    [InlineData("none", 0)]
    [InlineData("all", null)]
    [InlineData("newest 200", 200)]
    public void The_header_says_which_older_items_get_the_version(string older, int? newest) =>
        Assert.Equal(new OlderItems(newest), Parse(Good.Replace("older: none", $"older: {older}  # a remark", StringComparison.Ordinal)).Older);

    [Fact]
    public void The_findings_call_has_the_system_prompt_of_a_run() =>
        Assert.Equal(ResearchPrompt.Run.SystemText(), ResearchPrompt.Findings.SystemText());

    [Fact]
    public void The_worker_loads_the_prompt_files_at_start()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);

        Assert.Contains(builder.Services, d => ReferenceEquals(d.ImplementationInstance, PromptFile.LoadAll()));
    }
}
