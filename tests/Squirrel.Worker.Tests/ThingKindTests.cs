using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

public class ThingKindTests
{
    private const string Good = "---\nname: book\nlabel: Books\ntag: Book\nversion: 2\nmax: 20\nfinder: books\nmakesItem: named\n---\nA book.\n";

    private static IReadOnlyList<ThingKind> Read(params (string, string)[] files) => ThingKind.Read(files, ["books"]);

    [Fact]
    public void A_kind_file_gives_its_header_and_text() =>
        Assert.Equal(new ThingKind("book", "Books", "Book", 2, 20, "books", MakesItem.Named, "A book."), Assert.Single(Read(("book.md", Good))));

    [Fact]
    public void The_tool_kind_of_the_program_uses_the_repository_finder()
    {
        var tool = Assert.Single(ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]), k => k.Name == ThingKind.Tool);

        Assert.Equal((null, 8, GitHubFinder.FinderName, MakesItem.Confirmed), (tool.Tag, tool.Max, tool.Finder, tool.MakesItem));
    }

    [Fact]
    public void Only_the_article_kind_of_the_program_has_a_free_name() =>
        Assert.Equal(["article"], ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]).Where(k => k.FreeName).Select(k => k.Name));

    [Theory]
    [InlineData("name: book\n", "", "`name` is missing")]
    [InlineData("name: book", "name: Book", "lower-case")]
    [InlineData("name: book", "name: film", "`name` is not the file name")]
    [InlineData("version: 2", "version: 0", "`version` is not a whole number from 1")]
    [InlineData("max: 20", "max: 21", "`max` is not a whole number from 1 to 20")]
    [InlineData("finder: books", "finder: maps", "there is no finder `maps`")]
    [InlineData("finder: books", "finder: none", "needs a finder")]
    [InlineData("makesItem: named", "makesItem: always", "`makesItem` is not")]
    [InlineData("makesItem: named", "makesItem: named\nnameTag: no", "`nameTag` is not")]
    [InlineData("A book.\n", "", "the text that says how to recognise")]
    [InlineData("---\nname", "name", "the header")]
    public void A_wrong_file_fails_with_its_name(string old, string now, string expected)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read(("book.md", Good.Replace(old, now, StringComparison.Ordinal))));

        Assert.StartsWith("Kind file Things/book.md: ", error.Message);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void Two_files_with_one_name_fail()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read(("book.md", Good), ("novel.md", Good)));

        Assert.StartsWith("Kind file Things/novel.md: another file has the name `book`", error.Message);
    }

    [Fact]
    public void The_worker_registers_the_things_step_with_the_knowledge_steps()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Knowledge:Owner"] = "github:1";
        builder.Configuration["Store:Provider"] = "InMemory";
        builder.Configuration["Queue:Provider"] = "InMemory";
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var services = builder.Services.BuildServiceProvider();

        var things = Assert.Single(services.GetServices<Squirrel.Core.IHandler>(), h => h.Step == Squirrel.Core.PipelineSteps.Things);

        Assert.IsType<ThingsStep>(things);
    }
}
