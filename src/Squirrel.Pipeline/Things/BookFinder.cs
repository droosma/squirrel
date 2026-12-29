using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Finds a book at Open Library, and at Google Books (only with a key) what Open Library does not know. The address of a book is a
/// Goodreads address. No request goes to Goodreads. Titles and authors are untrusted: only letters, digits and apostrophes enter a query.
/// </summary>
public sealed partial class BookFinder(CatalogueHttp http, BookOptions options) : IThingFinder
{
    public const string FinderName = "books";

    public const int MaxCandidates = 4;

    private const int MaxDescription = 4_000;
    private const int MaxEvidenceDescription = 600;
    private const int MinRatings = 5;
    private const string Fields =
        "key,title,subtitle,author_name,first_publish_year,ratings_average,ratings_count,series_name,series_position,editions,editions.title,editions.subtitle";

    public string Name => FinderName;

    public string? SearchAddress(ThingToFind thing) => SearchUrl(thing.Name, thing.Maker);

    private sealed record Book(string Title, string? Subtitle, IReadOnlyList<string> Authors)
    {
        public string? Work { get; init; }

        public int? Year { get; init; }

        public string? Isbn { get; init; }

        public double? Rating { get; init; }

        public int Ratings { get; init; }

        public string? Series { get; init; }

        public string? Description { get; init; }
    }

    private sealed class Run
    {
        public string? Error;
        public bool OpenLibraryDown;
        public bool GoogleDown;
    }

    public async Task<FinderResult> CandidatesAsync(IReadOnlyList<ThingToFind> things, CancellationToken ct)
    {
        var run = new Run();
        var answers = new List<FinderAnswer>(things.Count);
        foreach (var thing in things)
        {
            answers.Add(await FindAsync(thing, run, ct));
        }

        return new FinderResult(answers, run.Error);
    }

    private async Task<FinderAnswer> FindAsync(ThingToFind thing, Run run, CancellationToken ct)
    {
        if (Words(Strip(thing.Name)).Length == 0)
        {
            return new FinderAnswer(ToolStatus.None, []);
        }

        if (run.OpenLibraryDown)
        {
            return Unreached();
        }

        List<Book> books;
        try
        {
            books = await OpenLibraryAsync(thing, ct);
            for (var i = 0; i < books.Count; i++)
            {
                books[i] = await CompleteAsync(books[i], ct);
            }
        }
        catch (Exception ex) when (Refused(ex, ct))
        {
            (run.Error, run.OpenLibraryDown) = (ex.Message, true);
            return Unreached();
        }

        if (books.Count == 0 && !string.IsNullOrEmpty(options.GoogleBooksApiKey))
        {
            if (run.GoogleDown)
            {
                return Unreached();
            }

            try
            {
                books = await GoogleAsync(thing, ct);
            }
            catch (Exception ex) when (Refused(ex, ct))
            {
                (run.Error, run.GoogleDown) = (ex.Message, true);
                return Unreached();
            }
        }

        if (books.Count == 0)
        {
            return new FinderAnswer(ToolStatus.None, []);
        }

        if (thing.Maker is null)
        {
            var candidates = books.Select(b => new Candidate(Address(b), b.Title, Evidence(b), Details(b), Text(b, thing.Said), b.Authors.FirstOrDefault(), b.Title))
                .DistinctBy(c => c.Url).ToList();
            return new FinderAnswer(null, candidates, Entity: "book");
        }

        var book = books[0];
        return new FinderAnswer(ToolStatus.Confirmed, [], Address(book), book.Title, Details(book), Text(book, thing.Said), "book",
            book.Authors.FirstOrDefault(), EntityName: book.Title);
    }

    private static FinderAnswer Unreached() => new(ToolStatus.None, [], Failed: true);

    private static bool Refused(Exception ex, CancellationToken ct) =>
        ex is CatalogueUnavailableException or HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested;

    /// <summary>The books with this title, the best first: with an author only the best one of that author.</summary>
    private static List<Book> Best(ThingToFind thing, IEnumerable<(Book Book, IReadOnlyList<(string Title, string? Subtitle)> Titles)> found) =>
        found.Select(f => (f.Book, Rank: f.Titles.Min(t => Rank(thing.Name, t.Title, t.Subtitle))))
            .Where(f => f.Rank < NoMatch && (thing.Maker is null || f.Book.Authors.Any(a => SameAuthor(thing.Maker, a))))
            .OrderBy(f => f.Rank).ThenByDescending(f => f.Book.Ratings)
            .Select(f => f.Book)
            .Take(thing.Maker is null ? MaxCandidates : 1)
            .ToList();

    private async Task<List<Book>> OpenLibraryAsync(ThingToFind thing, CancellationToken ct)
    {
        var title = Strip(thing.Name);
        var books = await SearchOpenLibraryAsync(title, thing, ct);
        // The catalogue gives nothing for a subtitle that it does not have.
        return books.Count == 0 && title.Contains(':') ? await SearchOpenLibraryAsync(title.Split(':')[0], thing, ct) : books;
    }

    private async Task<List<Book>> SearchOpenLibraryAsync(string title, ThingToFind thing, CancellationToken ct)
    {
        // Not `title=`: the free search also knows the titles of the editions, so a title of another country finds the work.
        var docs = await SearchAsync(Words($"{title} {thing.Maker}"), Fields, 10, ct);
        return Best(thing, docs.Select(doc =>
        {
            var book = new Book(String(doc, "title") ?? "", String(doc, "subtitle"), Strings(doc, "author_name"))
            {
                Work = String(doc, "key") is { } key && WorkKey().IsMatch(key) ? key : null,
                Year = Number(doc, "first_publish_year") is { } year ? (int)year : null,
                Rating = Number(doc, "ratings_average"),
                Ratings = (int)(Number(doc, "ratings_count") ?? 0),
                Series = Strings(doc, "series_name").FirstOrDefault() is { } series
                    ? series + (Strings(doc, "series_position").FirstOrDefault() is { } at ? $" #{at}" : "")
                    : null,
            };
            IReadOnlyList<(string, string?)> titles =
                [(book.Title, null), (book.Title, book.Subtitle), .. Editions(doc).Select(e => (String(e, "title") ?? "", String(e, "subtitle")))];
            return (book, titles);
        }).Where(f => f.book.Work is not null));
    }

    private async Task<IReadOnlyList<JsonElement>> SearchAsync(string query, string fields, int limit, CancellationToken ct)
    {
        var url = $"https://openlibrary.org/search.json?q={Uri.EscapeDataString(query)}&lang=en&limit={limit}&fields={fields}";
        return Items(await http.GetJsonAsync(new Uri(url), true, ct), "docs").ToList();
    }

    /// <summary>
    /// The ISBN and the description of the work. Both come from the work, not from the words of the post, so each post that names the
    /// book, also with another title, gets the same address.
    /// </summary>
    private async Task<Book> CompleteAsync(Book book, CancellationToken ct)
    {
        var docs = await SearchAsync($"key:{book.Work}", "key,editions,editions.isbn,editions.language", 1, ct);
        var preferred = docs.SelectMany(Editions).FirstOrDefault();
        var isbn = preferred.ValueKind == JsonValueKind.Object && (Strings(preferred, "language") is var languages && (languages.Count == 0 || languages.Contains("eng")))
            ? Isbn13(Strings(preferred, "isbn"))
            : null;
        isbn ??= await EnglishIsbnAsync(book.Work!, ct);

        var work = await http.GetJsonAsync(new Uri($"https://openlibrary.org{book.Work}.json"), true, ct);
        var description = work.ValueKind == JsonValueKind.Object && work.TryGetProperty("description", out var d)
            ? d.ValueKind == JsonValueKind.String ? d.GetString() : d.ValueKind == JsonValueKind.Object ? String(d, "value") : null
            : null;
        return book with { Isbn = isbn, Description = Clean(description) };
    }

    private async Task<string?> EnglishIsbnAsync(string work, CancellationToken ct)
    {
        var root = await http.GetJsonAsync(new Uri($"https://openlibrary.org{work}/editions.json?limit=50"), true, ct);
        return Items(root, "entries")
            .Where(e => Items(e, "languages").Any(l => String(l, "key") == "/languages/eng"))
            .OrderBy(e => String(e, "key"), StringComparer.Ordinal)
            .Select(e => Isbn13([.. Strings(e, "isbn_13"), .. Strings(e, "isbn_10")]))
            .FirstOrDefault(isbn => isbn is not null);
    }

    private async Task<List<Book>> GoogleAsync(ThingToFind thing, CancellationToken ct)
    {
        var title = Words(Strip(thing.Name));
        var q = $"intitle:{title}" + (Words(thing.Maker) is { Length: > 0 } author ? $" inauthor:{author}" : "");
        var query = $"https://www.googleapis.com/books/v1/volumes?q={Uri.EscapeDataString(q)}&maxResults=10&key={Uri.EscapeDataString(options.GoogleBooksApiKey!)}";
        var root = await http.GetJsonAsync(new Uri(query), false, ct);
        var infos = Items(root, "items")
            .Select(v => v.TryGetProperty("volumeInfo", out var info) ? info : default)
            .Where(i => i.ValueKind == JsonValueKind.Object)
            .Select(info =>
            {
                var identifiers = Items(info, "industryIdentifiers")
                    .Where(i => String(i, "type") is "ISBN_13" or "ISBN_10").Select(i => String(i, "identifier") ?? "").ToList();
                var date = String(info, "publishedDate");
                var book = new Book(String(info, "title") ?? "", String(info, "subtitle"), Strings(info, "authors"))
                {
                    Year = date?.Length >= 4 && int.TryParse(date[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : null,
                    Isbn = Isbn13(identifiers),
                    Rating = Number(info, "averageRating"),
                    Ratings = (int)(Number(info, "ratingsCount") ?? 0),
                    Description = Clean(String(info, "description")),
                };
                return (Book: book, English: String(info, "language") == "en");
            })
            // Best keeps the order of equal books.
            .OrderByDescending(f => f.English).ThenByDescending(f => f.Book.Isbn is not null);
        return Best(thing, infos.Select(f => (f.Book, (IReadOnlyList<(string, string?)>)[(f.Book.Title, null), (f.Book.Title, f.Book.Subtitle)])));
    }

    private static string Address(Book book) => book.Isbn is { } isbn
        ? $"https://www.goodreads.com/book/isbn/{isbn}"
        : SearchUrl(book.Title, book.Authors.FirstOrDefault())!;

    private static string? SearchUrl(string title, string? author)
    {
        var words = Space().Replace($"{title} {author}", " ").Trim();
        return words.Length == 0 ? null : $"https://www.goodreads.com/search?q={Uri.EscapeDataString(words)}";
    }

    private static Dictionary<string, object> Details(Book book)
    {
        var details = new Dictionary<string, object>();
        void Add(string key, object? value)
        {
            if (value is not null)
            {
                details[key] = value;
            }
        }

        Add("author", book.Authors.Count > 0 ? string.Join(", ", book.Authors) : null);
        Add("year", book.Year);
        Add("isbn", book.Isbn);
        Add("openLibrary", book.Work?.Split('/')[^1]);
        Add("rating", book is { Rating: { } rating, Ratings: >= MinRatings }
            ? $"{rating.ToString("0.0", CultureInfo.InvariantCulture)} of {book.Ratings.ToString(CultureInfo.InvariantCulture)} readers"
            : null);
        Add("series", book.Series);
        return details;
    }

    private static string Text(Book book, string? said)
    {
        var parts = new List<string> { Heading(book) };
        if (said is not null)
        {
            parts.Add($"Said in the post: {said}");
        }

        if (book.Description is not null)
        {
            parts.Add(book.Description);
        }

        parts.Add(string.Join('\n', Details(book).Where(d => d.Key is "year" or "isbn" or "rating" or "series")
            .Select(d => $"{d.Key}: {Convert.ToString(d.Value, CultureInfo.InvariantCulture)}")));
        return string.Join("\n\n", parts.Where(p => p.Length > 0));
    }

    private static string Heading(Book book) =>
        book.Title + (book.Subtitle is null ? "" : $": {book.Subtitle}") + (book.Authors.Count > 0 ? $" by {string.Join(", ", book.Authors)}" : "");

    private static string Evidence(Book book)
    {
        var lines = new List<string> { Heading(book) };
        lines.AddRange(Details(book).Where(d => d.Key is "year" or "rating" or "series")
            .Select(d => $"{d.Key}: {Convert.ToString(d.Value, CultureInfo.InvariantCulture)}"));
        if (book.Description is { } description)
        {
            lines.Add($"description: {TextCut.AtWord(description, MaxEvidenceDescription)}");
        }

        return string.Join('\n', lines);
    }

    private static string? Clean(string? description)
    {
        if (description is null)
        {
            return null;
        }

        // Open Library puts a list of the series and the sources under the text.
        var text = Link().Replace(description.ReplaceLineEndings("\n").Split("\n----------")[0], "$1").Trim();
        return text.Length == 0 ? null : TextCut.AtWord(text, MaxDescription);
    }

    private const int NoMatch = 2;

    /// <summary>0: the same title. 1: the same, where only one of the two has a subtitle. So "Hyperion" is not "The Fall of Hyperion".</summary>
    private static int Rank(string wanted, string title, string? subtitle)
    {
        var (a, b) = (Strip(wanted), Strip(subtitle is null ? title : $"{title}: {subtitle}"));
        if (Squash(a) == Squash(b))
        {
            return 0;
        }

        return a.Contains(':') != b.Contains(':') && Squash(a.Split(':')[0]) == Squash(b.Split(':')[0]) ? 1 : NoMatch;
    }

    /// <summary>One name holds the other, or the last name and the first initial are the same ("M.R. Carey" and "Mike Carey").</summary>
    private static bool SameAuthor(string maker, string author)
    {
        var (a, b) = (Squash(maker), Squash(author));
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        var (x, y) = (Words(maker).Split(' '), Words(author).Split(' '));
        return a == b || b.Length >= 3 && a.Contains(b, StringComparison.Ordinal) || a.Length >= 3 && b.Contains(a, StringComparison.Ordinal)
            || x.Length > 1 && y.Length > 1 && x[^1] == y[^1] && x[0][0] == y[0][0];
    }

    private static string Strip(string title) => Aside().Replace(title, "").Trim();

    private static string Squash(string text) => new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Lower case, so a word cannot be the search operator AND, OR or NOT.</summary>
    private static string Words(string? text) => string.Join(' ',
        string.Concat((text ?? "").ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '\'' ? c : ' '))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string? Isbn13(IReadOnlyList<string> isbns)
    {
        var digits = isbns.Select(i => i.Replace("-", "", StringComparison.Ordinal)).ToList();
        if (digits.FirstOrDefault(i => i.Length == 13 && i.All(char.IsAsciiDigit)) is { } long13)
        {
            return long13;
        }

        if (digits.FirstOrDefault(i => i.Length == 10 && i[..9].All(char.IsAsciiDigit)) is not { } short10)
        {
            return null;
        }

        var body = "978" + short10[..9];
        var sum = body.Select((c, i) => (c - '0') * (i % 2 == 0 ? 1 : 3)).Sum();
        return body + (char)('0' + (10 - sum % 10) % 10);
    }

    private static IEnumerable<JsonElement> Editions(JsonElement doc) =>
        doc.TryGetProperty("editions", out var editions) ? Items(editions, "docs") : [];

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IReadOnlyList<string> Strings(JsonElement element, string name) =>
        element.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : [];

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : [];

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex Aside();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    [GeneratedRegex(@"\[([^\]]*)\](?:\([^)]*\)|\[[^\]]*\])")]
    private static partial Regex Link();

    [GeneratedRegex(@"^/works/OL\d+W$")]
    private static partial Regex WorkKey();
}
