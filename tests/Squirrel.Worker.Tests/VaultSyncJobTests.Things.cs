using System.Text.Json;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Worker.Tests;

public partial class VaultSyncJobTests
{
    private static readonly string[] Books =
    [
        "Victorious", "Mistborn", "Piranesi", "Circe", "Babel", "Dune", "Emma", "Beloved", "Ubik", "Solaris",
    ];

    private static readonly KnowledgeOwner Mine = new(Me.Provider, Me.UserId);

    private sealed record Thing(string Item, string Kind, string Name, string? Maker = null, string? EntityName = null, string? EntityMaker = null);

    private static Task PostAsync(World w, string id, string title, ItemOwner? owner = null, string source = SourceTypes.Instagram) =>
        w.Captures.CreateIfAbsentAsync(new CaptureItem(id, 2, $"https://www.instagram.com/reel/{id}/", title, null, null, source,
            CaptureStatus.Processed, "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "web", null, [], [], null, "2026-12-01T00:00:00.000Z")
        { Owner = owner ?? Me }, Ct);

    private static async Task FoundAsync(World w, string post, params Thing[] things)
    {
        async Task StepAsync(string step, object result) => await w.Captures.AddAsync(post,
            new CaptureStep(step, step, "1", StepStatus.Done, null, null, JsonSerializer.SerializeToElement(result), null), Ct);

        await StepAsync(PipelineSteps.Things, new
        {
            things = things.Select(t => new
            {
                kind = t.Kind, name = t.Name, maker = t.Maker, status = ToolStatus.Confirmed, url = $"https://example.com/{t.Item}",
                entityName = t.EntityName, entityMaker = t.EntityMaker,
            }),
        });
        await StepAsync(PipelineSteps.Found, new
        {
            found = things.Select(t => new { url = $"https://example.com/{t.Item}", itemId = t.Item, kind = t.Kind, name = t.Name, maker = t.Maker }),
        });
    }

    private static async Task<string> EntityAsync(World w, string type, string name, string[] aliases, string[] linkedFrom, KnowledgeOwner? owner = null)
    {
        var graph = owner ?? Mine;
        var entity = await w.Knowledge.UpsertEntityAsync(graph, type, name, aliases, Ct);
        foreach (var item in linkedFrom)
        {
            await w.Knowledge.AddLinkAsync(graph, new KnowledgeLink("item-entity", item, entity.Id, "model", item), Ct);
        }

        return entity.Id;
    }

    private static void NoBrokenLink(World w)
    {
        var names = w.Names().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var text in World.Files(w.Cloud).Values)
        {
            Assert.All(Wiki().Matches(text), m => Assert.Contains(m.Groups[1].Value, names));
        }
    }

    private static List<string> LinkList(World w) =>
        [.. w.Cloud.Entries.Where(e => !e.IsFolder).OrderBy(e => e.Name, StringComparer.Ordinal).Select(e =>
        {
            var folder = w.Cloud.Entries.SingleOrDefault(f => f.Id == e.ParentId)?.Name;
            var links = Wiki().Matches(System.Text.Encoding.UTF8.GetString(e.Content)).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal);
            return $"{(folder is null ? "" : folder + "/")}{e.Name} -> {string.Join(' ', links)}";
        })];

    [GeneratedRegex(@"\[\[(.*?)\]\]")]
    private static partial Regex Wiki();

    private static string Title(string book) => $"{book} by Some Author, a long page title";

    /// <summary>A reel with ten books and a tool; eight books and the tool are also named by the item itself.</summary>
    private static async Task<(World World, Thing[] Things)> ReelAsync()
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "A reel with ten books");
        await PostAsync(w, "other", "Another reel");
        var things = Books.Select(b => new Thing($"item-{b}", "book", b, "Some Author"))
            .Append(new Thing("item-tool", "tool", "Lazygit", EntityName: "lazygit")).ToArray();
        foreach (var (thing, at) in things.Select((t, i) => (t, i)))
        {
            await w.ItemAsync(thing.Item, thing.Kind == "tool" ? "jesseduffield/lazygit" : Title(thing.Name), minute: at + 1);
            await w.Knowledge.AddLinkAsync(Mine, new KnowledgeLink("mentions", "reel", thing.Item, "model", "reel"), Ct);
            string[] from = at is 8 or 9 ? ["reel"] : ["reel", thing.Item];
            if (thing.Kind == "tool")
            {
                await EntityAsync(w, "project", "lazygit", [], from);
            }
            else
            {
                await EntityAsync(w, "book", thing.Name, [$"{thing.Name} by Some Author"], from);
            }
        }

        await EntityAsync(w, "concept", "Reading", [], ["reel", "other"]);
        return (w, things);
    }

    [Fact]
    public async Task A_found_book_or_tool_is_one_note_and_the_name_note_goes()
    {
        var (w, things) = await ReelAsync();
        await w.RunAllAsync();
        var before = LinkList(w);
        Assert.NotNull(w.File("Victorious"));

        await FoundAsync(w, "reel", things);
        await w.RunAllAsync();

        output.WriteLine("BEFORE\n" + string.Join('\n', before));
        output.WriteLine("AFTER\n" + string.Join('\n', LinkList(w)));
        Assert.DoesNotContain(w.Names(), n => Books.Contains(n) || n == "lazygit");
        Assert.All(Books, b => Assert.Contains($"aliases: [\"{b}\", \"{b} by Some Author\"]", w.Text(Title(b))));
        Assert.Contains("aliases: [\"jesseduffield/lazygit\", \"lazygit\"]", w.Text("jesseduffield-lazygit"));
        Assert.NotNull(w.File("Reading"));
        Assert.Contains($"[[{Title("Victorious")}]]", w.Text("A reel with ten books"));
        Assert.DoesNotContain("seen_in", w.Text(Title("Victorious")));
        NoBrokenLink(w);
    }

    [Fact]
    public async Task Other_posts_that_name_the_book_are_listed_and_link_to_the_item()
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel");
        await PostAsync(w, "other", "Another reel");
        await w.ItemAsync("book", "Victorious by V. E. Schwab", minute: 1);
        await w.Knowledge.AddLinkAsync(Mine, new KnowledgeLink("mentions", "reel", "book", "model", "reel"), Ct);
        await EntityAsync(w, "book", "Victorious", [], ["reel", "other", "book"]);
        await w.RunAllAsync();

        // The item is made later than the name note.
        await FoundAsync(w, "reel", new Thing("book", "book", "Victorious"));
        await w.RunAllAsync();

        var note = w.Text("Victorious by V. E. Schwab");
        Assert.Contains("seen_in: [\"[[Another reel]]\"]", note);
        Assert.Contains("## You saw this in\n- [[Another reel]]\n", note);
        Assert.Contains("**Names:** [[Victorious by V. E. Schwab]]", w.Text("Another reel"));
        Assert.DoesNotContain("**Names:**", w.Text("Reel"));
        Assert.DoesNotContain("**Names:**", note);
        Assert.Null(w.File("Victorious"));
        NoBrokenLink(w);
    }

    [Theory]
    [InlineData(SourceTypes.Instagram)]
    [InlineData(SourceTypes.YouTube)]
    public async Task A_deleted_item_gives_the_name_its_note_again(string source)
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel", source: source);
        await PostAsync(w, "other", "Another reel");
        await w.ItemAsync("book", "Victorious by V. E. Schwab", minute: 1);
        await EntityAsync(w, "book", "Victorious", [], ["reel", "other"]);
        await FoundAsync(w, "reel", new Thing("book", "book", "Victorious"));
        await w.RunAllAsync();
        Assert.Null(w.File("Victorious"));

        await w.DeleteItemAsync("book");
        await w.RunAllAsync();

        Assert.Contains("squirrel: name", w.Text("Victorious"));
        Assert.Null(w.File("Victorious by V. E. Schwab"));
        NoBrokenLink(w);
    }

    [Fact]
    public async Task Of_two_items_for_one_entity_the_oldest_that_is_not_archived_gives_the_note()
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel");
        await PostAsync(w, "other", "Another reel");
        await w.ItemAsync("first", "Victorious, first edition", minute: 1);
        await w.ItemAsync("second", "Victorious, second edition", minute: 2);
        await w.ItemAsync("third", "Victorious, third edition", minute: 3);
        await w.Captures.UpdateAsync(new OwnerScope(Me, false), "first", i => i with { ArchivedAt = "2026-12-02T00:00:00.000Z" }, Ct);
        await EntityAsync(w, "book", "Victorious", [], ["reel", "other"]);
        await FoundAsync(w, "reel", new Thing("first", "book", "Victorious"), new Thing("second", "book", "Victorious"));
        await FoundAsync(w, "other", new Thing("third", "book", "Victorious"));
        await w.RunAllAsync();

        Assert.Contains("aliases: [\"Victorious\"]", w.Text("Victorious, second edition"));
        foreach (var other in (string[])["Victorious, first edition", "Victorious, third edition"])
        {
            Assert.Contains("**Names:** [[Victorious, second edition]]", w.Text(other));
            Assert.Contains("aliases: []", w.Text(other));
        }

        NoBrokenLink(w);
    }

    [Fact]
    public async Task The_text_that_the_user_wrote_in_the_name_note_stays()
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel");
        await w.ItemAsync("book", "Victorious by V. E. Schwab", minute: 1);
        await EntityAsync(w, "book", "Victorious", [], ["reel", "book"]);
        await w.RunAllAsync();
        w.Write("Victorious");

        await FoundAsync(w, "reel", new Thing("book", "book", "Victorious"));
        await w.RunAllAsync();

        Assert.Contains("> Squirrel no longer has this name. It keeps this note because you wrote in it.", w.Text("Victorious"));
        Assert.Contains(Below, w.Text("Victorious"));
        Assert.DoesNotContain("[[Victorious]]", w.Text("Reel"));
        NoBrokenLink(w);
    }

    [Fact]
    public async Task Links_to_the_name_follow_the_item_note_that_the_user_renamed()
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel");
        await w.ItemAsync("book", "Victorious by V. E. Schwab", minute: 1);
        await EntityAsync(w, "book", "Victorious", [], ["reel"]);
        await FoundAsync(w, "reel", new Thing("book", "book", "Victorious"));
        await w.RunAllAsync();
        var file = w.File("Victorious by V. E. Schwab")!;
        w.Cloud.Entries[w.Cloud.Entries.IndexOf(file)] = file with { Name = "My favourite.md" };
        await w.Captures.UpdateAsync(new OwnerScope(Me, false), "reel", i => i with { Note = "Read it." }, Ct);

        await w.RunAllAsync();

        Assert.Contains("**Names:** [[My favourite]]", w.Text("Reel"));
        Assert.Contains("\"Victorious by V. E. Schwab\", \"Victorious\"]", w.Text("My favourite"));
        NoBrokenLink(w);
    }

    [Fact]
    public async Task After_a_merge_of_two_users_the_book_is_one_note_with_one_link_to_it()
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel");
        await PostAsync(w, "theirs", "Their reel", Other);
        await w.ItemAsync("book", "Victorious by V. E. Schwab", minute: 1);
        await w.ItemAsync("their-book", "Victorious, another edition", Other, minute: 2);
        var their = new KnowledgeOwner(Other.Provider, Other.UserId);
        await EntityAsync(w, "book", "Victorious", [], ["reel"]);
        await EntityAsync(w, "book", "Victorious", [], ["theirs"], their);
        await FoundAsync(w, "reel", new Thing("book", "book", "Victorious"));
        await FoundAsync(w, "theirs", new Thing("their-book", "book", "Victorious"));
        await w.RunAllAsync();

        await w.MergeAsync();
        await w.RunAllAsync();

        Assert.Contains("aliases: [\"Victorious\"]", w.Text("Victorious by V. E. Schwab"));
        Assert.Contains("**Names:** [[Victorious by V. E. Schwab]]", w.Text("Victorious, another edition"));
        NoBrokenLink(w);
    }

    [Theory]
    [InlineData("Victorious by V. E. Schwab", "Victoria Schwab", true)]
    [InlineData("Victorious (V. E. Schwab)", "Ann Other", false)]
    [InlineData("Victorious by V. E. Schwab", null, true)]
    [InlineData("Victorious", "Ann Other", true)]
    [InlineData("Another title", null, false)]
    public async Task A_book_entity_gets_the_item_of_its_author(string entity, string? maker, bool same)
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel");
        await w.ItemAsync("book", "The page of the book", minute: 1);
        await EntityAsync(w, "book", entity, [], ["reel"]);
        await FoundAsync(w, "reel", new Thing("book", "book", "Victorious", maker));

        await w.RunAllAsync();

        Assert.Equal(same, w.Text("The page of the book").Contains($"\"{entity}\""));
    }

    [Fact]
    public async Task Only_a_book_or_a_tool_takes_the_note_of_a_name_and_a_creator_keeps_its_note()
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel");
        await w.ItemAsync("article", "An article about Claude", minute: 1);
        await w.ItemAsync("tool", "A tool page", minute: 2);
        await EntityAsync(w, "concept", "Claude", [], ["reel", "article"]);
        var person = await EntityAsync(w, "person", "Ada", [], ["tool"]);
        await w.Knowledge.AddLinkAsync(Mine, new KnowledgeLink("created-by", "reel", person, "model", "reel"), Ct);
        await FoundAsync(w, "reel", new Thing("article", "article", "Claude"), new Thing("tool", "tool", "Ada"), new Thing("gone", "tool", "Claude"));

        await w.RunAllAsync();

        Assert.NotNull(w.File("Claude"));
        Assert.NotNull(w.File("Ada"));
        Assert.Contains("aliases: []", w.Text("A tool page"));
    }

    [Fact]
    public async Task An_item_gets_both_names_of_a_tool_and_keeps_them_when_the_post_no_longer_lists_the_thing()
    {
        var w = await WorldAsync();
        await PostAsync(w, "reel", "Reel");
        await w.ItemAsync("tool", "A tool page", minute: 1);
        await w.ItemAsync("book", "A book page", minute: 2);
        await EntityAsync(w, "project", "Lazygit", [], ["reel"]);
        await EntityAsync(w, "project", "jesseduffield/lazygit", [], ["tool"]);
        await EntityAsync(w, "book", "Victorious", [], ["reel"]);
        await FoundAsync(w, "reel", new Thing("tool", "tool", "Lazygit", EntityName: "jesseduffield/lazygit"), new Thing("book", "book", "Victorious"));
        // A later run of `things` words the names anew: the `found` result still names the items.
        await w.Captures.AddAsync("reel", new CaptureStep(PipelineSteps.Things, "Things", "1", StepStatus.Done, null, null,
            JsonSerializer.SerializeToElement(new { things = Array.Empty<object>() }), null), Ct);

        await w.RunAllAsync();

        Assert.Contains("aliases: [\"Lazygit\"]", w.Text("A tool page"));
        Assert.Contains("aliases: [\"Victorious\"]", w.Text("A book page"));

        await FoundAsync(w, "reel", new Thing("tool", "tool", "Lazygit", EntityName: "jesseduffield/lazygit"), new Thing("book", "book", "Victorious"));
        await w.RunAllAsync();

        Assert.Contains("aliases: [\"Lazygit\", \"jesseduffield/lazygit\"]", w.Text("A tool page"));
        NoBrokenLink(w);
    }
}
