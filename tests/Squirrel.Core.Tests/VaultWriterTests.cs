using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using static Squirrel.Core.Tests.VaultSample;

namespace Squirrel.Core.Tests;

public sealed partial class VaultWriterTests
{
    private static string Merged(string current, string ownPart) =>
        System.Text.Encoding.UTF8.GetString(VaultNote.Merge(System.Text.Encoding.UTF8.GetBytes(current), ownPart)!);

    [Fact]
    public void The_sample_graph_gives_the_golden_notes_of_the_contract_byte_for_byte()
    {
        var golden = Golden();
        var written = VaultWriter.Write(Contract(), NoNames).ToDictionary(Path, n => VaultNote.New(n.OwnPart));

        Assert.Equal(golden.Keys.Order(StringComparer.Ordinal), written.Keys.Order(StringComparer.Ordinal));
        Assert.All(golden, g => Assert.Equal(Encoding.UTF8.GetBytes(g.Value), Encoding.UTF8.GetBytes(written[g.Key])));
    }

    [Fact]
    public void The_note_of_a_gone_node_is_the_golden_note_of_the_contract()
    {
        var note = Note(VaultWriter.Write(Contract(), NoNames), Article);
        var current = VaultNote.New(note.OwnPart) + "This changed how I set up my repository.\n";

        var part = VaultNote.MarkGone(current[..current.IndexOf(VaultNote.Line, StringComparison.Ordinal)], note.NodeType);

        Assert.Equal(Block("### A `gone` note"), Merged(current, part));
        Assert.Equal(part, VaultNote.MarkGone(part, note.NodeType));
    }

    [Theory]
    [InlineData(VaultNodes.Link, "link")]
    [InlineData(VaultNodes.Learning, "learning")]
    [InlineData(VaultNodes.Topic, "topic")]
    [InlineData(VaultNodes.Entity, "name")]
    public void The_line_of_a_gone_note_names_its_kind(string nodeType, string word) =>
        Assert.Equal(
            $"---\na: 1\n---\n> Squirrel no longer has this {word}. It keeps this note because you wrote in it.\n\ntext\n\n",
            VaultNote.MarkGone("---\r\na: 1\r\n---\r\ntext\r\n\r\n", nodeType));

    [Fact]
    public void The_same_graph_in_another_order_gives_the_same_bytes()
    {
        var graph = Contract();
        var other = new VaultGraph(
            [.. graph.Items.Reverse()], [.. graph.Topics.Reverse()], [.. graph.Entities.Reverse()], [.. graph.Links.Reverse()],
            [.. graph.Learnings.Reverse().Select(l => l with { Sources = [.. l.Sources.Reverse()] })], graph.Extracts);

        Assert.Equal(VaultWriter.Write(graph, NoNames), VaultWriter.Write(other, NoNames));
    }

    [Fact]
    public void Two_links_with_one_title_and_a_learning_with_the_name_of_a_topic_each_get_their_own_name()
    {
        var graph = Graph(
            [Item("b", "Same", "2026-12-02T00:00:00Z"), Item("a", "same", "2026-12-03T00:00:00Z"), Item("c", "Squirrel"), Item("d", "Hooks")],
            [Topic("t", "hooks")],
            links: [Link("item-topic", "d", "t")],
            learnings: [Learning("l", "HOOKS", "why", null, [Source("d")])]);

        var notes = VaultWriter.Write(graph, NoNames);

        Assert.Equal("Same", Note(notes, "b").Name);
        Assert.Equal("same (2)", Note(notes, "a").Name);
        Assert.Equal("Squirrel (2)", Note(notes, "c").Name);
        Assert.Equal("Hooks", Note(notes, "d").Name);
        Assert.Equal("HOOKS (2)", Note(notes, "l").Name);
        Assert.Equal("hooks (3)", Note(notes, "t").Name);
        Assert.Contains("aliases: []", Note(notes, "a").OwnPart);
    }

    [Fact]
    public void A_note_keeps_its_first_name_and_holds_the_present_title_in_aliases()
    {
        var kept = new Dictionary<string, string> { [VaultNames.Key(VaultNodes.Link, "a")] = "Old title", ["foreign/1"] = "Taken" };

        var notes = VaultWriter.Write(Graph([Item("a", "New title"), Item("b", "Old title"), Item("c", "taken")]), kept);

        Assert.Equal("Old title", Note(notes, "a").Name);
        Assert.Contains("aliases: [\"New title\"]", Note(notes, "a").OwnPart);
        Assert.Equal("Old title (2)", Note(notes, "b").Name);
        Assert.Equal("taken (2)", Note(notes, "c").Name);
    }

    [Fact]
    public void A_name_that_can_not_be_linked_is_written_as_plain_text()
    {
        var kept = new Dictionary<string, string> { [VaultNames.Key(VaultNodes.Entity, ClaudeMd)] = "CLAUDE.md" };

        var part = Note(VaultWriter.Write(Contract(), kept), Reel).OwnPart;

        Assert.Contains("names: [\"CLAUDE.md\", \"[[Claude Code]]\", \"[[Node-js]]\"]", part);
        Assert.Contains("**Names:** CLAUDE.md, [[Claude Code]], [[Node-js]]", part);
    }

    [Fact]
    public void Entities_with_one_name_are_one_note_of_the_oldest_creator_and_their_links_count_together()
    {
        var graph = Graph(
            [Item("a", "A"), Item("b", "B")],
            entities:
            [
                Entity("old", "concept", "Ada", createdAt: "2026-12-01T00:00:00Z"),
                Entity("maker", "person", "ada", createdAt: "2026-12-02T00:00:00Z"),
                Entity("once", "concept", "Once"),
                Entity("cs", "concept", "C#"),
                Entity("c", "concept", "C", createdAt: "2026-12-20T00:00:00Z"),
            ],
            links:
            [
                Link("item-entity", "a", "old"), Link("created-by", "b", "maker"), Link("item-entity", "a", "once"),
                Link("item-entity", "a", "cs"), Link("item-entity", "b", "cs"), Link("item-entity", "a", "c"), Link("item-entity", "b", "c"),
            ]);

        var notes = VaultWriter.Write(graph, new Dictionary<string, string> { [VaultNames.Key(VaultNodes.Entity, "old")] = "Ada first" });

        var ada = Note(notes, "maker");
        Assert.Equal(("People", "Ada first"), (ada.Folder, ada.Name));
        Assert.Contains("squirrel: creator\nkind: person\nin_links: [\"[[A]]\", \"[[B]]\"]\naliases: [\"ada\"]", ada.OwnPart);
        Assert.DoesNotContain(notes, n => n.NodeId is "old" or "once");
        Assert.Equal("C", Note(notes, "cs").Name);
        Assert.Equal("C (2)", Note(notes, "c").Name);
    }

    [Fact]
    public void Learnings_that_are_heard_most_come_first_and_the_home_page_shows_ten()
    {
        var items = Enumerable.Range(1, 12).Select(i => Item($"i{i:00}", $"Link {i:00}", $"2026-12-{i:00}T00:00:00Z")).ToList();
        var graph = Graph(items, learnings:
        [
            Learning("z", "Zulu", "why", null, [Source("i01"), Source("i02")]),
            Learning("m", "Mike", "why", null, [Source("i01"), Source("i02")], real: 1),
            Learning("a", "Alpha", "why", null, [Source("i01")], done: true),
        ]);

        var notes = VaultWriter.Write(graph, NoNames);

        var home = notes.Single(n => n.NodeType == VaultNodes.Home).OwnPart;
        Assert.Contains("## What you hear most\n- [[Zulu]] (2)\n- [[Mike]] (1)\n- [[Alpha]] (1)\n", home);
        Assert.Contains("## Newest links\n- [[Link 12]]\n", home);
        Assert.DoesNotContain("[[Link 02]]", home);
        Assert.Contains("doing: true", Note(notes, "a").OwnPart);
        Assert.Contains("Not read yet.", Note(notes, "i03").OwnPart);
    }

    [Fact]
    public void Text_from_pages_and_users_breaks_no_link_no_property_and_not_the_line()
    {
        const string hostile = "[[x]] | #tag \"q\" \\ `c` %%\r\n---\r\n" + VaultNote.Line + "\r\n<!-- $ ~";
        var graph = Graph(
            [Item("a", hostile, note: hostile, summary: hostile)],
            learnings: [Learning("l", "L", hostile, hostile, [Source("a", hostile)])],
            extracts: new Dictionary<string, IReadOnlyList<StoredExtract>> { ["a"] = [new("facts", 0, hostile, hostile, hostile, 1)] });

        var notes = VaultWriter.Write(graph, NoNames);

        foreach (var note in notes)
        {
            var lines = note.OwnPart.Split('\n');
            Assert.Equal(2, lines.Count(l => l == "---"));
            Assert.DoesNotContain(lines, l => l.Trim() == VaultNote.Line);
            Assert.DoesNotContain("\r", note.OwnPart);
            var body = note.OwnPart[note.OwnPart.IndexOf("\n---\n", StringComparison.Ordinal)..];
            Assert.All(WikiLink().Matches(body), m => Assert.Contains(notes, n => n.Name == m.Groups[1].Value));
            var merged = VaultNote.New(note.OwnPart);
            Assert.Equal(merged, Merged(merged, note.OwnPart));
        }

        var link = Note(notes, "a").OwnPart;
        Assert.Contains("title: \"[[x]] | #tag \\\"q\\\" \\\\ `c` %% --- " + VaultNote.Line + " <!-- $ ~\"\n", link);
        Assert.Contains("> \\[\\[x\\]\\] | \\#tag \"q\" \\\\ \\`c\\` \\%\\%\n> \\---\n> \\%\\% Squirrel", link);
        Assert.Contains("> \\<!-- \\$ \\~\n", link);
    }

    [Theory]
    [InlineData("see https://a.test/x#y~z [1]", "see https://a.test/x#y~z \\[1\\]")]
    [InlineData("HTTP://a.test/[a]`$\\", "HTTP://a.test/%5Ba%5D%60%24%5C")]
    [InlineData("http://a.test/%[", "http://a.test/%25%5B")]
    [InlineData("http://a.test/%%20", "http://a.test/%25%2520")]
    [InlineData("http://a.test/%20<b>", "http://a.test/%20\\<b>")]
    [InlineData("50% and 100%%", "50% and 100\\%\\%")]
    [InlineData("===", "\\===")]
    [InlineData("* * *", "\\* * *")]
    [InlineData("a\u0001\tb   \n\n\n\nc\n\n", "a b\n\nc")]
    public void A_summary_is_escaped_as_the_contract_says(string summary, string expected)
    {
        var part = Note(VaultWriter.Write(Graph([Item("a", "A", summary: summary)]), NoNames), "a").OwnPart;

        Assert.EndsWith($"---\n{expected}\n\n", part);
    }

    [Theory]
    [InlineData("Claude Code", "Claude-Code")]
    [InlineData("C++ & C#", "C-C")]
    [InlineData("a/b_c", "a/b_c")]
    [InlineData("2026", "_2026")]
    [InlineData("3d", "\"3d\"")]
    [InlineData("True", "\"True\"")]
    [InlineData("null", "\"null\"")]
    [InlineData("e\u0301te\u0301", "été")]
    [InlineData("!!", "")]
    [InlineData("travel \u2708\uFE0F", "travel")]
    [InlineData("\u2764\uFE0F recipes", "recipes")]
    [InlineData("\u2764\uFE0F", "")]
    public void Tags_are_as_Obsidian_accepts_them(string tag, string expected)
    {
        var part = Note(VaultWriter.Write(Graph([Item("a", "A", tags: [tag, tag])]), NoNames), "a").OwnPart;

        Assert.Contains($"\ntags: [{expected}]\n", part);
    }

    [Fact]
    public void A_lone_surrogate_in_a_tag_is_removed()
    {
        var part = Note(VaultWriter.Write(Graph([Item("a", "A", tags: ["tra\uD800vel", "\uDC00"])]), NoNames), "a").OwnPart;

        Assert.Contains("\ntags: [travel]\n", part);
    }

    [Fact]
    public void The_start_page_does_not_take_a_reserved_name()
    {
        var kept = new Dictionary<string, string> { ["foreign/1"] = "squirrel" };

        var notes = VaultWriter.Write(Graph([Item("a", "Squirrel")]), kept);

        Assert.Equal("Squirrel (2)", notes.Single(n => n.NodeType == VaultNodes.Home).Name);
        Assert.Equal("Squirrel (3)", Note(notes, "a").Name);
    }

    [Fact]
    public void White_space_around_a_title_gives_no_alias()
    {
        var part = Note(VaultWriter.Write(Graph([Item("a", "\n Foo \n")]), NoNames), "a").OwnPart;

        Assert.Contains("title: \"Foo\"\n", part);
        Assert.Contains("aliases: []", part);
    }

    [Fact]
    public void A_link_without_a_title_is_named_by_its_url()
    {
        var item = Item("a", " ", url: "https://a.test/x");

        var note = Note(VaultWriter.Write(Graph([item]), NoNames), "a");

        Assert.Equal("https---a.test-x", note.Name);
        Assert.Contains("title: \"https://a.test/x\"\n", note.OwnPart);
        Assert.Contains("aliases: [\"https://a.test/x\"]", note.OwnPart);
    }

    [Fact]
    public void Of_two_creators_the_first_by_name_is_the_creator_and_the_other_is_a_name()
    {
        var graph = Graph(
            [Item("a", "A")],
            entities: [Entity("z", "person", "Zed", createdAt: "2026-12-01T00:00:00Z"), Entity("b", "person", "Bea", createdAt: "2026-12-02T00:00:00Z")],
            links: [Link("created-by", "a", "z"), Link("created-by", "a", "b")]);

        var part = Note(VaultWriter.Write(graph, NoNames), "a").OwnPart;

        Assert.Contains("creator: \"[[Bea]]\"\n", part);
        Assert.Contains("names: [\"[[Zed]]\"]", part);
        Assert.Contains("**Creator:** [[Bea]]", part);
        Assert.Contains("**Names:** [[Zed]]", part);
    }

    [Fact]
    public void Each_example_name_of_the_contract_is_the_name_of_the_title()
    {
        var text = ContractText();
        var section = text[text.IndexOf("### Examples of names", StringComparison.Ordinal)..text.IndexOf("## Properties", StringComparison.Ordinal)];
        var rows = section.Split('\n').Where(l => l.StartsWith("| `", StringComparison.Ordinal)).Select(l => l.Split('|')).ToList();

        Assert.Equal(12, rows.Count);
        Assert.All(rows, row => Assert.Equal(Expand(row[2]), VaultNames.Clean(Expand(row[1]))));
    }

    [Fact]
    public void Two_long_titles_that_are_equal_after_the_cut_get_a_number_after_it()
    {
        var title = string.Join(' ', Enumerable.Repeat("word", 30));

        var notes = VaultWriter.Write(Graph([Item("a", title + " one"), Item("b", title + " two")]), NoNames);

        var cut = string.Join(' ', Enumerable.Repeat("word", 20));
        Assert.Equal((cut, cut + " (2)"), (Note(notes, "a").Name, Note(notes, "b").Name));
        Assert.Contains($"aliases: [\"{title} two\"]", Note(notes, "b").OwnPart);
    }

    [Theory]
    [InlineData(null, "whole")]
    [InlineData("A title of its own", "own")]
    public void A_heading_that_was_cut_from_the_title_gives_the_name_of_the_whole_title(string? display, string expected)
    {
        var title = "Rethinking Claude Code best practices and setting up the environment for long autonomous runs";
        var cut = "Rethinking Claude Code best practices and setting up the environment for long";
        var item = Item("a", title) with { DisplayTitle = display ?? cut };

        var note = Note(VaultWriter.Write(Graph([item]), NoNames), "a");

        Assert.Equal(expected == "whole" ? title : display, note.Name);
    }

    private static string Expand(string cell) => string.Concat(CodeSpan().Matches(cell)
        .Select(m => m.Groups[1].Value)
        .Select(part => part.Split('×') is [var one, var count] ? one[..^1] + new string(one[^1], int.Parse(count, CultureInfo.InvariantCulture)) : part));

    [GeneratedRegex("`([^`]*)`")]
    private static partial Regex CodeSpan();

    private static VaultNote Note(IEnumerable<VaultNote> notes, string id) => notes.Single(n => n.NodeId == id);

    private static string Path(VaultNote note) => note.Folder.Length == 0 ? $"{note.Name}.md" : $"{note.Folder}/{note.Name}.md";

    private static string ContractText()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(System.IO.Path.Combine(folder.FullName, "Squirrel.slnx")))
        {
            folder = folder.Parent ?? throw new InvalidOperationException("Squirrel.slnx was not found above the test folder.");
        }

        return File.ReadAllText(System.IO.Path.Combine(folder.FullName, "docs", "vault-contract.md")).Replace("\r\n", "\n");
    }

    private static Dictionary<string, string> Golden() =>
        GoldenBlock().Matches(ContractText()).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);

    private static string Block(string heading)
    {
        var contract = ContractText();
        var start = contract.IndexOf("```markdown\n", contract.IndexOf(heading, StringComparison.Ordinal), StringComparison.Ordinal) + "```markdown\n".Length;
        return contract[start..(contract.IndexOf("\n```", start, StringComparison.Ordinal) + 1)];
    }

    [GeneratedRegex(@"^### `([^`\n]+\.md)`\n\n```markdown\n(.*?\n)```$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex GoldenBlock();

    [GeneratedRegex(@"(?<!\\)\[\[(.*?)\]\]")]
    private static partial Regex WikiLink();
}
