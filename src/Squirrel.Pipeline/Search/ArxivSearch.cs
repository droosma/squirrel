using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Papers of arXiv. The answer is an Atom feed, read with no DTD and no external entities.</summary>
public sealed class ArxivSearch(HttpClient http, TimeProvider time, ILogger<ArxivSearch> logger)
    : SourceSearch(http, time, logger, TimeSpan.FromSeconds(3))
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    public override string Place => "arxiv";

    protected override Uri Request(string words)
    {
        var terms = string.Join(" AND ", words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(word => "all:" + word));
        return new($"https://export.arxiv.org/api/query?search_query={Uri.EscapeDataString(terms)}&max_results={MaxResults}");
    }

    protected override IEnumerable<FoundSource> Read(byte[] answer)
    {
        using var reader = XmlReader.Create(new MemoryStream(answer), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var feed = XDocument.Load(reader).Root!;
        if (feed.Name != Atom + "feed")
        {
            throw new XmlException("The answer is not an Atom feed.");
        }

        return feed.Elements(Atom + "entry").Select(entry => new FoundSource(
            (string?)entry.Element(Atom + "title") ?? "",
            (string?)entry.Elements(Atom + "link").FirstOrDefault(link => (string?)link.Attribute("rel") == "alternate")?.Attribute("href") ?? "",
            (string?)entry.Element(Atom + "summary") ?? ""));
    }
}
