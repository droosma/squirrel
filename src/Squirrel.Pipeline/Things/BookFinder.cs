using System.Globalization;
using System.Net;
using System.Text;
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
    private const int MaxAuthors = 3;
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

        public bool PrefixOnly { get; init; }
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
            return NotFound(thing);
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
                books[i] = await CompleteAsync(books[i], run, ct);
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
            return NotFound(thing);
        }

        if (thing.Maker is null || books[0].PrefixOnly)
        {
            var candidates = books.Select(b => new Candidate(Address(b), b.Title, Evidence(b), Details(b), Text(b, thing.Said), b.Authors.FirstOrDefault(), b.Title))
                .DistinctBy(c => c.Url).ToList();
            return new FinderAnswer(null, candidates, Details: NotFound(thing).Details, Entity: "book");
        }

        var book = books[0];
        return new FinderAnswer(ToolStatus.Confirmed, [], Address(book), book.Title, Details(book), Text(book, thing.Said), "book",
            book.Authors.FirstOrDefault(), EntityName: book.Title);
    }

    private static FinderAnswer NotFound(ThingToFind thing) => new(ToolStatus.None, [],
        Details: thing.Maker is { } maker ? new Dictionary<string, object> { ["author"] = maker } : null);

    private static FinderAnswer Unreached() => new(ToolStatus.None, [], Failed: true);

    private static bool Refused(Exception ex, CancellationToken ct) =>
        ex is CatalogueUnavailableException or HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested;

    /// <summary>The books with this title, the best first: with an author only the best one of that author.</summary>
    private static List<Book> Best(ThingToFind thing, IEnumerable<(Book Book, IReadOnlyList<(string Title, string? Subtitle)> Titles)> found) =>
        found.Select(f => (f.Book, Rank: f.Titles.Min(t => Rank(thing.Name, t.Title, t.Subtitle))))
            .Where(f => f.Rank < NoMatch && (thing.Maker is null || f.Book.Authors.Any(a => SameAuthor(thing.Maker, a))))
            .OrderBy(f => f.Rank).ThenByDescending(f => f.Book.Ratings)
            .Select(f => f.Book with { PrefixOnly = f.Rank == Prefix })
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
    /// The readable title, the ISBN and the description of the work. All come from the work, not from the words of the post, so each post
    /// that names the book, also with another title, gets the same title and address.
    /// </summary>
    private async Task<Book> CompleteAsync(Book book, Run run, CancellationToken ct)
    {
        var docs = await SearchAsync($"key:{book.Work}", "key,editions,editions.title,editions.subtitle,editions.isbn,editions.language", 1, ct);
        var preferred = docs.SelectMany(Editions).FirstOrDefault();
        string? isbn = null, other = null;
        if (preferred.ValueKind == JsonValueKind.Object)
        {
            var languages = Strings(preferred, "language");
            if (languages.Contains("eng") && Strip(String(preferred, "title") ?? "") is { Length: > 0 } english)
            {
                book = book with { Title = english, Subtitle = String(preferred, "subtitle") };
            }

            var own = Isbn13(Strings(preferred, "isbn"));
            (isbn, other) = languages.Count == 0 || languages.Contains("eng") ? (own, null) : ((string?)null, own);
        }

        isbn ??= await EnglishIsbnAsync(book.Work!, run, ct) ?? other;
        return book with { Isbn = isbn, Description = await DescriptionAsync(book.Work!, run, ct) };
    }

    private async Task<string?> DescriptionAsync(string work, Run run, CancellationToken ct)
    {
        try
        {
            var root = await http.GetJsonAsync(new Uri($"https://openlibrary.org{work}.json"), true, ct);
            return Clean(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("description", out var d)
                ? d.ValueKind == JsonValueKind.String ? d.GetString() : d.ValueKind == JsonValueKind.Object ? String(d, "value") : null
                : null);
        }
        catch (Exception ex) when (Refused(ex, ct))
        {
            run.Error = ex.Message;
            return null;
        }
    }

    private async Task<string?> EnglishIsbnAsync(string work, Run run, CancellationToken ct)
    {
        try
        {
            var root = await http.GetJsonAsync(new Uri($"https://openlibrary.org{work}/editions.json?limit=50"), true, ct);
            return Items(root, "entries")
                .Where(e => Items(e, "languages").Any(l => String(l, "key") == "/languages/eng"))
                .OrderBy(e => String(e, "key"), StringComparer.Ordinal)
                .Select(e => Isbn13([.. Strings(e, "isbn_13"), .. Strings(e, "isbn_10")]))
                .FirstOrDefault(isbn => isbn is not null);
        }
        catch (CatalogueUnavailableException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            run.Error = ex.Message;
            return null;
        }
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

    internal static bool IsReplaceable(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address)
        && (address.Host is "openlibrary.org" or "play.google.com" || address.Host.StartsWith("books.google.", StringComparison.Ordinal)
            || address.Host == "www.goodreads.com" && address.AbsolutePath == "/search");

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

        Add("author", book.Authors.Count > 0 ? Authors(book) : null);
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

    private static string Authors(Book book) => string.Join(", ", book.Authors.Take(MaxAuthors));

    private static string Heading(Book book) =>
        book.Title + (book.Subtitle is null ? "" : $": {book.Subtitle}") + (book.Authors.Count > 0 ? $" by {Authors(book)}" : "");

    private static string Evidence(Book book)
    {
        var lines = new List<string> { Heading(book) };
        lines.AddRange(Details(book).Where(d => d.Key is "year" or "rating" or "series")
            .Select(d => $"{d.Key}: {Convert.ToString(d.Value, CultureInfo.InvariantCulture)}"));
        if (book.Description is { } description)
        {
            lines.Add($"description: {TextCut.AtWord(description, MaxEvidenceDescription)}");
        }

        return TextCut.AtWord(string.Join('\n', lines), ThingsStep.MaxEvidence);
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

    private const int Prefix = 2;
    private const int NoMatch = 3;

    /// <summary>
    /// 0: the same title. 1: the same without the subtitle that only the catalogue has, or without the series that only the post writes
    /// before a colon. 2: only the words before the colon of the post are the title. So "Hyperion" is not "The Fall of Hyperion".
    /// </summary>
    private static int Rank(string wanted, string title, string? subtitle)
    {
        var (a, b) = (Strip(wanted), Strip(subtitle is null ? title : $"{title}: {subtitle}"));
        if (Squash(a) == Squash(b))
        {
            return 0;
        }

        if (a.Contains(':') == b.Contains(':'))
        {
            return NoMatch;
        }

        var parts = (a.Contains(':') ? a : b).Split(':', 2);
        var whole = Squash(a.Contains(':') ? b : a);
        if (!a.Contains(':'))
        {
            return Squash(parts[0]) == whole ? 1 : NoMatch;
        }

        return Squash(parts[1]) == whole ? 1 : Squash(parts[0]) == whole ? Prefix : NoMatch;
    }

    /// <summary>One name holds the other, or the last name and the first initial are the same ("M.R. Carey" and "Mike Carey").</summary>
    internal static bool SameAuthor(string maker, string author)
    {
        var (a, b) = (Squash(maker), Squash(author));
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        var (x, y) = (Words(Fold(maker)).Split(' '), Words(Fold(author)).Split(' '));
        return a == b || b.Length >= 3 && a.Contains(b, StringComparison.Ordinal) || a.Length >= 3 && b.Contains(a, StringComparison.Ordinal)
            || x.Length > 1 && y.Length > 1 && x[^1] == y[^1] && x[0][0] == y[0][0];
    }

    private static string Strip(string title) => Aside().Replace(title, "").Trim();

    private static string Squash(string text) => new(Fold(text).Where(char.IsLetterOrDigit).ToArray());

    /// <summary>One spelling of <c>&amp;</c> and of the apostrophe, which phones write curly.</summary>
    private static string Plain(string text) => text.Replace("&", " and ", StringComparison.Ordinal).Replace('\u2018', '\'').Replace('\u2019', '\'');

    /// <summary>The form of an entity name in which two spellings of one title are equal.</summary>
    internal static string TitleKey(string title) => Space().Replace(Plain(KnowledgeModel.Key(title)), " ").Trim();

    /// <summary>The spellings of a title to ask the store for: it finds names only as they are written.</summary>
    internal static IEnumerable<string> Spellings(string title)
    {
        var and = TitleKey(title);
        var sign = and.Replace(" and ", " & ", StringComparison.Ordinal);
        string[] forms = [and, sign, and.Replace('\'', '\u2019'), sign.Replace('\'', '\u2019')];
        return forms.Prepend(KnowledgeModel.Key(title)).Distinct(StringComparer.Ordinal);
    }

    /// <summary>Lower case without accents, so "Garcia" is "García" and "Nesbo" is "Nesbø".</summary>
    private static string Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        foreach (var c in Plain(text).ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (c is >= '\u0300' and <= '\u036f')
            {
                continue;
            }

            folded.Append(c switch
            {
                'ø' => "o",
                'ł' => "l",
                'đ' or 'ð' => "d",
                'ħ' => "h",
                'ı' => "i",
                'æ' => "ae",
                'œ' => "oe",
                'ß' => "ss",
                'þ' => "th",
                _ => c.ToString(),
            });
        }

        return folded.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Lower case, so a word cannot be the search operator AND, OR or NOT.</summary>
    private static string Words(string? text) => string.Join(' ',
        string.Concat(Plain(text ?? "").ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '\'' ? c : ' '))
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
