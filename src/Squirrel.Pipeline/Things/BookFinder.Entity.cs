using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed partial class BookFinder : IEntityRule
{
    IEntityRule IThingFinder.Entities => this;

    public IReadOnlyList<string> Names(PostThing thing) =>
        Titles(thing).SelectMany(Spellings).Distinct().SelectMany(t => new[] { t, $"{t} by ", $"{t} (" }).ToList();

    /// <summary>
    /// The entity of one book (docs/pipeline-contract.md "The entity of a book"): of type <c>book</c>, by title and author, never by the
    /// address alone. A confirmed thing merges the entities of its book. Null when another book has the title and no author tells them apart.
    /// </summary>
    public EntityChoice? Choose(PostThing thing, IReadOnlyList<KnowledgeEntity> entities)
    {
        var titles = Titles(thing);
        var title = titles[0];
        var confirmed = thing.Status == ToolStatus.Confirmed;
        var makers = new[] { thing.EntityMaker, thing.Maker }.OfType<string>().ToList();

        var same = new List<KnowledgeEntity>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entities)
        {
            if (e.Type != thing.Entity)
            {
                continue;
            }

            var keys = e.Aliases.Prepend(e.Name).Select(TitleKey).ToList();
            var has = titles.Where(t => keys.Contains(TitleKey(t))).ToList();
            var authors = titles.SelectMany(t => keys.Select(k => AuthorAfter(k, TitleKey(t)))).OfType<string>().ToList();
            if (has.Count == 0 && authors.Count == 0)
            {
                continue;
            }

            if (IsSameBook(e, authors, makers, thing.Url))
            {
                same.Add(e);
            }
            else
            {
                taken.UnionWith(has);
            }
        }

        var existing = same.OrderByDescending(e => TitleKey(e.Name) == TitleKey(title))
            .ThenBy(e => e.Name, StringComparer.Ordinal).FirstOrDefault();
        var maker = makers.FirstOrDefault();
        var name = existing?.Name ?? title;
        if (existing is null && taken.Contains(title))
        {
            if (maker is null)
            {
                return null;
            }

            name = $"{title} ({maker})";
        }

        var aliases = new List<string>();
        var merged = new List<string>();
        if (confirmed)
        {
            merged.AddRange(same.Where(e => e.Id != existing!.Id).Select(e => e.Id));
            aliases.AddRange(titles.Where(t => !taken.Contains(t)));
            if (maker is not null)
            {
                aliases.Add($"{title} by {maker}");
            }
        }

        return new EntityChoice(name, existing?.Id, merged, aliases);
    }

    private static string[] Titles(PostThing thing)
    {
        var title = thing.EntityName ?? thing.Name;
        return thing.Status == ToolStatus.Confirmed && KnowledgeModel.Key(thing.Name) != KnowledgeModel.Key(title) ? [title, thing.Name] : [title];
    }

    internal static string? AuthorAfter(string key, string title) =>
        key.StartsWith($"{title} by ", StringComparison.Ordinal) ? key[(title.Length + 4)..]
        : key.StartsWith($"{title} (", StringComparison.Ordinal) && key.EndsWith(')') ? key[(title.Length + 2)..^1]
        : null;

    private static bool IsSameBook(KnowledgeEntity entity, IReadOnlyList<string> authors, IReadOnlyList<string> makers, string? url)
    {
        if (entity.Url is not null && entity.Url == url)
        {
            return true;
        }

        if (authors.Count > 0 && makers.Count > 0)
        {
            return authors.Any(a => makers.Any(m => SameAuthor(m, a)));
        }

        return entity.Status != EntityStatus.Confirmed || entity.Url is null || IsReplaceable(entity.Url);
    }
}
