using System.Net;
using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>Answers Open Library from tests/fixtures/books: real answers, recorded for the books of one reel and a few more.</summary>
internal static class Catalogue
{
    private static readonly Dictionary<string, JsonElement> Recorded = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "books", "open-library.json")))!;

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Refusal(string kind) => kind switch
    {
        "timeout" => throw new TaskCanceledException("The request timed out."),
        "unreadable" => Json("<html>"),
        _ => Json("{}", HttpStatusCode.ServiceUnavailable),
    };

    public static HttpResponseMessage OpenLibrary(HttpRequestMessage request) =>
        request.RequestUri!.Host == "openlibrary.org" && Recorded.TryGetValue(request.RequestUri.PathAndQuery, out var answer)
            ? Json(answer.GetRawText())
            : throw new InvalidOperationException($"No recorded answer for {request.RequestUri}");

    public static BookFinder Finder(StubHttp http, string? googleKey = null)
    {
        var options = new BookOptions { MinInterval = TimeSpan.Zero, Backoff = TimeSpan.Zero, GoogleBooksApiKey = googleKey };
        return new BookFinder(new CatalogueHttp(new HttpClient(http), options), options);
    }

    /// <summary>Made answers: each search gives all these works; a work of <paramref name="missing"/> has no record.</summary>
    public static StubHttp Made(MadeWork[] works, string? missing = null, string? noEditions = null, string? refused = null) => new(request =>
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
        if (url.StartsWith("/search.json?q=key:", StringComparison.Ordinal))
        {
            var one = works.Single(w => url.Contains($"/works/{w.Id}&", StringComparison.Ordinal));
            return Json(JsonSerializer.Serialize(new { docs = new[] { new { editions = new { docs = new[] { new { language = new[] { one.Language }, isbn = new[] { one.Isbn } } } } } } }));
        }

        if (url.StartsWith("/search.json", StringComparison.Ordinal))
        {
            return Json(JsonSerializer.Serialize(new { docs = works.Select(w => new { key = $"/works/{w.Id}", title = w.Title, author_name = w.Authors }) }));
        }

        if (refused is not null && url.Contains("/editions.json", StringComparison.Ordinal))
        {
            return Refusal(refused);
        }

        return url == $"/works/{missing}.json" || url.StartsWith($"/works/{noEditions}/editions.json", StringComparison.Ordinal) ? Json("{}", HttpStatusCode.NotFound)
            : Json(url.Contains("/editions.json", StringComparison.Ordinal) ? """{"entries":[]}""" : """{"description":"About it."}""");
    });

    public static ThingToFind Book(string name, string? maker, string? said = null) => new("book", name, maker, said, []);
}

internal sealed record MadeWork(string Id, string Title, string[] Authors, string Isbn = "9780000000001", string Language = "eng");

public class BookFinderTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly (string Title, string Author, string? Isbn)[] Reel =
    [
        ("Affairs of State", "Calvin James", null), ("After the Fall", "Edward Ashton", "9781250375650"),
        ("All These Worlds", "Dennis E. Taylor", "9781668221617"), ("Hyperion", "Dan Simmons", "9780553283686"),
        ("Infinity Gate", "M.R. Carey", "9780316504386"), ("Moon Over Brendle", "Jeff Noon", null),
        ("Operation Bounce House", "Matt Dinniman", "9798217017270"), ("The Demon Star", "Jesse Aragon", "9781836980254"),
        ("The Infinite State", "Richard Swan", "9781399627764"), ("Victorious", "V.E. Schwab", "9781250192233"),
    ];

    private static async Task<IReadOnlyList<FinderAnswer>> FindAsync(StubHttp http, params ThingToFind[] books) =>
        (await Catalogue.Finder(http).CandidatesAsync(books, Ct)).Answers;

    private static PostThing Posted(string name, string? maker, string status, string? entityName = null) =>
        new("book", name, maker, null, null, []) { Status = status, Entity = "book", EntityName = entityName };

    private static KnowledgeEntity Known(string id, string type, string name) => new(id, type, name, []);

    [Fact]
    public void A_guess_takes_the_book_and_merges_nothing()
    {
        IEntityRule rule = Catalogue.Finder(new StubHttp(Catalogue.OpenLibrary));

        var choice = rule.Choose(Posted("Hyperion", null, ToolStatus.Guess),
            [Known("1", "book", "Hyperion"), Known("2", "book", "Hyperion (Dan Simmons"), Known("3", "project", "Hyperion")])!;

        Assert.Equal(("Hyperion", "1"), (choice.Name, choice.Into));
        Assert.Empty(choice.Merged);
        Assert.Empty(choice.Aliases);
    }

    [Fact]
    public void A_confirmed_book_without_an_author_gets_its_titles_as_aliases()
    {
        IEntityRule rule = Catalogue.Finder(new StubHttp(Catalogue.OpenLibrary));

        var choice = rule.Choose(Posted("The Golden Compass", null, ToolStatus.Confirmed, "Northern Lights"),
            [Known("1", "book", "Northern Lights"), Known("2", "book", "The Golden Compass")])!;

        Assert.Equal(("Northern Lights", "1", "2"), (choice.Name, choice.Into, Assert.Single(choice.Merged)));
        Assert.Equal(["Northern Lights", "The Golden Compass"], choice.Aliases);
    }

    [Fact]
    public async Task The_ten_books_of_the_reel_get_an_address_and_details_without_a_request_to_goodreads()
    {
        var http = new StubHttp(Catalogue.OpenLibrary);
        var finder = Catalogue.Finder(http);
        var books = Reel.Select(b => Catalogue.Book(b.Title, b.Author)).ToList();

        var result = await finder.CandidatesAsync(books, Ct);

        Assert.Null(result.Error);
        foreach (var (book, thing, answer) in Reel.Zip(books, result.Answers))
        {
            if (book.Isbn is null)
            {
                Assert.Equal((ToolStatus.None, false), (answer.Status, answer.Failed));
                Assert.Equal(book.Author, Assert.Single(answer.Details!, d => d.Key == "author").Value);
                Assert.StartsWith("https://www.goodreads.com/search?q=", finder.SearchAddress(thing));
                Assert.Contains(Uri.EscapeDataString(book.Author), finder.SearchAddress(thing));
                continue;
            }

            Assert.Equal((ToolStatus.Confirmed, $"https://www.goodreads.com/book/isbn/{book.Isbn}", "book"), (answer.Status, answer.Url, answer.Entity));
            Assert.Equal(book.Isbn, answer.Details!["isbn"]);
            Assert.NotEmpty((string)answer.Details["author"]);
            Assert.StartsWith("OL", (string)answer.Details["openLibrary"]);
        }

        Assert.All(http.Requests, r => Assert.Equal("openlibrary.org", r.RequestUri!.Host));
        Assert.All(http.Requests, r => Assert.Contains("Squirrel", r.Headers.UserAgent.ToString()));
    }

    [Fact]
    public async Task A_book_has_the_details_and_the_text_of_the_catalogue_and_the_words_of_the_post()
    {
        var answer = (await FindAsync(new StubHttp(Catalogue.OpenLibrary), Catalogue.Book("All These Worlds", "Dennis E. Taylor", "The best of the three")))[0];

        Assert.Equal(("Dennis E. Taylor", 2017, "4.5 of 6 readers", "Bobiverse #3", "OL19742647W"),
            (answer.Details!["author"], answer.Details["year"], answer.Details["rating"], answer.Details["series"], answer.Details["openLibrary"]));
        Assert.Equal(("All These Worlds", "Dennis E. Taylor"), (answer.EntityName, answer.Maker));
        Assert.StartsWith("All These Worlds by Dennis E. Taylor\n\nSaid in the post: The best of the three\n\n", answer.Text);
        Assert.Contains("sentient spaceship", answer.Text);
        Assert.Contains("isbn: 9781668221617", answer.Text);
    }

    [Fact]
    public async Task A_rating_of_fewer_than_5_readers_is_left_out()
    {
        var answer = (await FindAsync(new StubHttp(Catalogue.OpenLibrary), Catalogue.Book("Infinity Gate", "M.R. Carey")))[0];

        Assert.False(answer.Details!.ContainsKey("rating"));
    }

    [Theory]
    [InlineData("The Golden Compass", "Northern Lights", "Philip Pullman")]
    [InlineData("Sapiens", "Sapiens: A Brief History of Humankind", "Yuval Noah Harari")]
    public async Task Another_title_of_the_same_work_has_the_same_address(string one, string other, string author)
    {
        var answers = await FindAsync(new StubHttp(Catalogue.OpenLibrary), Catalogue.Book(one, author), Catalogue.Book(other, author));

        Assert.Equal(ToolStatus.Confirmed, answers[0].Status);
        Assert.Equal((answers[0].Url, answers[0].EntityName, answers[0].Details!["openLibrary"]),
            (answers[1].Url, answers[1].EntityName, answers[1].Details!["openLibrary"]));
    }

    [Fact]
    public async Task A_work_whose_first_edition_has_no_ISBN_takes_that_of_an_English_edition()
    {
        var http = new StubHttp(Catalogue.OpenLibrary);
        var answer = (await FindAsync(http, Catalogue.Book("The Left Hand of Darkness", "Ursula K. Le Guin")))[0];

        Assert.Equal("https://www.goodreads.com/book/isbn/9780441478026", answer.Url);
        Assert.Contains(http.Requests, r => r.RequestUri!.AbsolutePath == "/works/OL59800W/editions.json");
    }

    [Fact]
    public async Task A_title_without_an_author_gives_each_book_of_that_title_for_the_choice()
    {
        var answer = (await FindAsync(new StubHttp(Catalogue.OpenLibrary), Catalogue.Book("Hyperion", null)))[0];

        Assert.Null(answer.Status);
        Assert.Equal(["Dan Simmons", "Friedrich Hölderlin", "Henry Wadsworth Longfellow"], answer.Candidates.Select(c => c.Maker));
        Assert.Equal(3, answer.Candidates.Select(c => c.Url).Distinct().Count());
        Assert.DoesNotContain(answer.Candidates, c => c.Title.Contains("Fall", StringComparison.Ordinal));
        Assert.Contains("by Dan Simmons", answer.Candidates[0].Evidence);
    }

    [Fact]
    public async Task Google_books_is_asked_with_the_key_only_for_what_open_library_does_not_know()
    {
        var http = new StubHttp(r => r.RequestUri!.Host == "openlibrary.org" ? Catalogue.OpenLibrary(r) : Catalogue.Json("""
            {"items":[
              {"volumeInfo":{"title":"Moon Over Brendle","authors":["Somebody Else"],"industryIdentifiers":[{"type":"ISBN_13","identifier":"9780000000001"}]}},
              {"volumeInfo":{"title":"Moon Over Brendle","authors":["Jeff Noon"],"publishedDate":"2026-03-01","language":"en","description":"A town by the sea.",
                "averageRating":4,"ratingsCount":9,"industryIdentifiers":[{"type":"ISBN_10","identifier":"0857668420"}]}}]}
            """));
        var finder = Catalogue.Finder(http, "k&1");

        var answers = (await finder.CandidatesAsync([Catalogue.Book("Hyperion", "Dan Simmons"), Catalogue.Book("Moon Over Brendle", "Jeff Noon")], Ct)).Answers;

        var google = Assert.Single(http.Requests, r => r.RequestUri!.Host == "www.googleapis.com");
        Assert.Contains("key=k%261", google.RequestUri!.Query);
        Assert.Equal((ToolStatus.Confirmed, "https://www.goodreads.com/book/isbn/9780857668424"), (answers[1].Status, answers[1].Url));
        Assert.Equal(("Jeff Noon", 2026, "4.0 of 9 readers"), (answers[1].Details!["author"], answers[1].Details!["year"], answers[1].Details!["rating"]));
        Assert.False(answers[1].Details!.ContainsKey("openLibrary"));
        Assert.Contains("A town by the sea.", answers[1].Text);
    }

    [Fact]
    public async Task A_book_of_google_without_an_ISBN_has_the_search_address()
    {
        var http = new StubHttp(r => r.RequestUri!.Host == "openlibrary.org" ? Catalogue.OpenLibrary(r)
            : Catalogue.Json("""{"items":[{"volumeInfo":{"title":"Affairs of State","authors":["Calvin James"]}}]}"""));

        var answer = (await Catalogue.Finder(http, "k").CandidatesAsync([Catalogue.Book("Affairs of State", "Calvin James")], Ct)).Answers[0];

        Assert.Equal((ToolStatus.Confirmed, "https://www.goodreads.com/search?q=Affairs%20of%20State%20Calvin%20James"), (answer.Status, answer.Url));
        Assert.Equal("Calvin James", answer.Details!["author"]);
    }

    [Theory]
    [InlineData(429, 3)]
    [InlineData(500, 3)]
    [InlineData(404, 1)]
    public async Task Without_open_library_each_book_is_not_reached_and_keeps_its_search_address(int status, int requests)
    {
        var http = new StubHttp(_ => Catalogue.Json("{}", (HttpStatusCode)status));
        var finder = Catalogue.Finder(http, "k");
        ThingToFind[] books = [Catalogue.Book("Hyperion", "Dan Simmons"), Catalogue.Book("Victorious", "V.E. Schwab")];

        var result = await finder.CandidatesAsync(books, Ct);

        Assert.Equal($"openlibrary.org answered {status}.", result.Error);
        Assert.All(result.Answers, a => Assert.Equal((ToolStatus.None, true), (a.Status, a.Failed)));
        Assert.Equal(requests, http.Requests.Count);
        Assert.All(books, b => Assert.NotNull(finder.SearchAddress(b)));
    }

    [Fact]
    public async Task A_google_that_refuses_is_asked_once_and_the_other_books_are_still_found()
    {
        var http = new StubHttp(r => r.RequestUri!.Host == "openlibrary.org" ? Catalogue.OpenLibrary(r) : Catalogue.Json("{}", HttpStatusCode.Forbidden));

        var result = await Catalogue.Finder(http, "secret").CandidatesAsync(
            [Catalogue.Book("Affairs of State", "Calvin James"), Catalogue.Book("Moon Over Brendle", "Jeff Noon"), Catalogue.Book("Hyperion", "Dan Simmons")], Ct);

        Assert.Equal([true, true, false], result.Answers.Select(a => a.Failed));
        Assert.Single(http.Requests, r => r.RequestUri!.Host == "www.googleapis.com");
        Assert.Equal("www.googleapis.com answered 403.", result.Error);
    }

    [Fact]
    public async Task A_429_is_tried_again()
    {
        var calls = 0;
        var http = new StubHttp(r => ++calls == 1 ? Catalogue.Json("{}", HttpStatusCode.TooManyRequests) : Catalogue.OpenLibrary(r));

        var answer = (await FindAsync(http, Catalogue.Book("Hyperion", "Dan Simmons")))[0];

        Assert.Equal(ToolStatus.Confirmed, answer.Status);
    }

    [Fact]
    public async Task A_series_before_a_colon_does_not_confirm_the_first_book_of_the_series()
    {
        MadeWork first = new("OL1W", "Red Rising", ["Pierce Brown"], "9780000000001");
        MadeWork second = new("OL2W", "Golden Son", ["Pierce Brown"], "9780000000002");
        var wanted = Catalogue.Book("Red Rising: Golden Son", "Pierce Brown");

        var both = (await FindAsync(Catalogue.Made([first, second]), wanted))[0];
        var only = (await FindAsync(Catalogue.Made([first]), wanted))[0];

        Assert.Equal((ToolStatus.Confirmed, "Golden Son"), (both.Status, both.EntityName));
        Assert.Null(only.Status);
        Assert.Equal("Red Rising", Assert.Single(only.Candidates).Title);
    }

    [Theory]
    [InlineData("Cien anos de soledad", "Gabriel Garcia Marquez", "Cien años de soledad", "Gabriel García Márquez")]
    [InlineData("Snomannen", "Jo Nesbo", "Snømannen", "Jo Nesbø")]
    [InlineData("War with the Newts", "K. Capek", "War with the Newts", "Karel Čapek")]
    public async Task A_name_without_accents_finds_the_book(string title, string maker, string catalogueTitle, string author)
    {
        var answer = (await FindAsync(Catalogue.Made([new("OL1W", catalogueTitle, [author])]), Catalogue.Book(title, maker)))[0];

        Assert.Equal(ToolStatus.Confirmed, answer.Status);
    }

    [Fact]
    public async Task A_work_with_a_title_in_another_language_has_the_title_of_its_English_edition()
    {
        var answer = (await FindAsync(new StubHttp(Catalogue.OpenLibrary), Catalogue.Book("Homo Deus: A Brief History of Tomorrow", "Yuval Noah Harari")))[0];

        Assert.Equal(("Homo Deus: A Brief History of Tomorrow", "Homo Deus: A Brief History of Tomorrow"), (answer.Title, answer.EntityName));
        Assert.StartsWith("Homo Deus: A Brief History of Tomorrow by Yuval Noah Harari", answer.Text);
    }

    [Fact]
    public async Task A_work_without_a_record_keeps_the_match_and_the_next_book_is_found()
    {
        MadeWork[] works = [new("OL1W", "Stale", ["Ann Writer"]), new("OL2W", "Fresh", ["Ann Writer"])];

        var result = await Catalogue.Finder(Catalogue.Made(works, missing: "OL1W"))
            .CandidatesAsync([Catalogue.Book("Stale", "Ann Writer"), Catalogue.Book("Fresh", "Ann Writer")], Ct);

        Assert.All(result.Answers, a => Assert.Equal((ToolStatus.Confirmed, false), (a.Status, a.Failed)));
        Assert.Equal("9780000000001", result.Answers[0].Details!["isbn"]);
        Assert.DoesNotContain("About it.", result.Answers[0].Text);
        Assert.Contains("About it.", result.Answers[1].Text);
        Assert.Equal("openlibrary.org answered 404.", result.Error);
    }

    [Fact]
    public async Task A_work_without_a_list_of_editions_keeps_the_match_and_the_next_book_is_found()
    {
        MadeWork[] works = [new("OL1W", "Stale", ["Ann Writer"], "9789023400000", "dut"), new("OL2W", "Fresh", ["Ann Writer"])];

        var result = await Catalogue.Finder(Catalogue.Made(works, noEditions: "OL1W"))
            .CandidatesAsync([Catalogue.Book("Stale", "Ann Writer"), Catalogue.Book("Fresh", "Ann Writer")], Ct);

        Assert.All(result.Answers, a => Assert.Equal((ToolStatus.Confirmed, false), (a.Status, a.Failed)));
        Assert.Equal("9789023400000", result.Answers[0].Details!["isbn"]);
        Assert.Equal("openlibrary.org answered 404.", result.Error);
    }

    [Theory]
    [InlineData("503")]
    [InlineData("timeout")]
    [InlineData("unreadable")]
    public async Task A_temporary_refusal_of_the_editions_leaves_that_book_and_the_next_ones_unreached(string refusal)
    {
        MadeWork[] works = [new("OL1W", "Before", ["Ann Writer"]), new("OL2W", "Stale", ["Ann Writer"], "", "dut"), new("OL3W", "After", ["Ann Writer"])];
        var http = Catalogue.Made(works, refused: refusal);

        var result = await Catalogue.Finder(http).CandidatesAsync(
            [Catalogue.Book("Before", "Ann Writer"), Catalogue.Book("Stale", "Ann Writer"), Catalogue.Book("After", "Ann Writer")], Ct);

        Assert.Equal([false, true, true], result.Answers.Select(a => a.Failed));
        Assert.Equal(ToolStatus.Confirmed, result.Answers[0].Status);
        Assert.NotNull(result.Error);
        Assert.EndsWith("/editions.json", http.Requests[^1].RequestUri!.AbsolutePath);
    }

    [Theory]
    [InlineData("Pride & Prejudice", "Pride and Prejudice")]
    [InlineData("Pride and Prejudice", "Pride & Prejudice")]
    [InlineData("War&Peace", "War and Peace")]
    public async Task The_sign_and_the_word_and_are_the_same(string title, string catalogueTitle)
    {
        var answer = (await FindAsync(Catalogue.Made([new("OL1W", catalogueTitle, ["Ann Writer"])]), Catalogue.Book(title, "Ann Writer")))[0];

        Assert.Equal(ToolStatus.Confirmed, answer.Status);
    }

    [Theory]
    [InlineData("The Handmaid\u2019s Tale")]
    [InlineData("The Handmaid\u2018s Tale")]
    public async Task A_curly_apostrophe_is_searched_as_an_apostrophe(string title)
    {
        var http = new StubHttp(_ => Catalogue.Json("""{"docs":[]}"""));

        await FindAsync(http, Catalogue.Book(title, null));

        Assert.StartsWith("?q=the handmaid's tale&", Uri.UnescapeDataString(Assert.Single(http.Requests).RequestUri!.Query));
    }

    [Fact]
    public async Task A_book_without_an_English_edition_keeps_the_ISBN_of_its_preferred_edition()
    {
        var answer = (await FindAsync(Catalogue.Made([new("OL1W", "De avonden", ["Gerard Reve"], "9789023400000", "dut")]),
            Catalogue.Book("De avonden", "Gerard Reve")))[0];

        Assert.Equal("https://www.goodreads.com/book/isbn/9789023400000", answer.Url);
    }

    [Fact]
    public async Task A_work_of_many_authors_names_the_first_three_and_its_evidence_fits()
    {
        var authors = Enumerable.Range(1, 120).Select(i => $"Author Number {i}").ToArray();
        MadeWork[] works = [new("OL1W", "Pinocchio " + new string('x', 1_200), authors)];

        var confirmed = (await FindAsync(Catalogue.Made(works), Catalogue.Book(works[0].Title, "Author Number 1")))[0];
        var offered = (await FindAsync(Catalogue.Made(works), Catalogue.Book(works[0].Title, null)))[0];

        Assert.Equal("Author Number 1, Author Number 2, Author Number 3", confirmed.Details!["author"]);
        Assert.DoesNotContain("Author Number 4", confirmed.Text);
        Assert.True(Assert.Single(offered.Candidates).Evidence.Length <= ThingsStep.MaxEvidence);
    }

    [Fact]
    public async Task A_name_cannot_add_a_search_operator_and_a_name_without_a_word_makes_no_request()
    {
        var http = new StubHttp(_ => Catalogue.Json("""{"docs":[]}"""));

        var answers = await FindAsync(http, Catalogue.Book("Dune OR title:(x) -y", "A&B"), Catalogue.Book("?!", "Nobody"));

        Assert.Equal(["?q=dune%20or%20title%20y%20a%20and%20b", "?q=dune%20or%20title%20a%20and%20b"], http.Requests.Select(r => r.RequestUri!.Query.Split('&')[0]));
        Assert.All(answers, a => Assert.Equal((ToolStatus.None, false), (a.Status, a.Failed)));
    }
}
