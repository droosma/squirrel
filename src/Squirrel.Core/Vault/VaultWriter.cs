using System.Globalization;
using System.Text;

namespace Squirrel.Core;

public static class VaultWriter
{
    public const int FormatVersion = 2;

    public static IReadOnlyList<VaultNote> Write(VaultGraph graph, IReadOnlyDictionary<string, string> keptNames,
        IReadOnlySet<string>? renamable = null)
    {
        var writing = Open(graph, keptNames, renamable);
        return [.. writing.Names.Select(n => writing.Compose(n.Node))];
    }

    public static VaultWriting Open(VaultGraph graph, IReadOnlyDictionary<string, string> keptNames,
        IReadOnlySet<string>? renamable = null, Action<string>? composed = null) =>
        new(graph, keptNames, renamable, composed);

    private static DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private sealed record Node(string Type, string Id, string Folder, int Rank, DateTimeOffset CreatedAt, string Title, IReadOnlyList<string> EarlierIds)
    {
        public string Key => VaultNames.Key(Type, Id);
    }

    private sealed record EntityGroup(VaultEntity Entity, bool Creator, IReadOnlyList<string> Ids, IReadOnlyList<string> ItemIds);

    public sealed class VaultWriting
    {
        private const int HomeEntries = 10;

        private readonly VaultGraph _graph;
        private readonly Dictionary<string, CaptureItem> _items;
        private readonly Dictionary<string, LearningDetail> _learnings;
        private readonly Dictionary<string, KnowledgeTopic> _topics;
        private readonly Dictionary<string, List<string>> _topicItems;
        private readonly Dictionary<string, EntityGroup> _groups;
        private readonly Dictionary<string, string> _groupOfEntity = [];
        private readonly Dictionary<string, HashSet<string>> _namesOfItem = [];
        private readonly Dictionary<string, HashSet<string>> _postsOfItem = [];
        private readonly Dictionary<string, List<VaultEntity>> _titleOfItem = [];
        private readonly List<(string Item, string Target)> _toItem = [];
        private readonly ILookup<string, string> _mentions;
        private readonly ILookup<string, string> _mentionedBy;
        private readonly ILookup<string, string> _makers;
        private readonly ILookup<string, string> _learningsOfItem;
        private readonly ILookup<string, string> _topicsOfItem;
        private readonly ILookup<string, (string Type, string Id)> _namedByItem;
        private readonly Dictionary<(string Type, string Id), string> _names = [];
        private readonly List<Node> _nodes = [];
        private readonly Dictionary<(string Type, string Id), Node> _byKey;
        private readonly Action<string>? _composed;

        internal VaultWriting(VaultGraph graph, IReadOnlyDictionary<string, string> keptNames, IReadOnlySet<string>? renamable,
            Action<string>? composed)
        {
            _composed = composed;
            _graph = graph;
            _items = graph.Items.ToDictionary(i => i.Id);
            _learnings = graph.Learnings.ToDictionary(l => l.Learning.Id);
            _topicItems = graph.Links
                .Where(l => l.Kind == "item-topic" && _items.ContainsKey(l.FromId))
                .GroupBy(l => l.ToId, l => l.FromId)
                .ToDictionary(g => g.Key, g => g.Distinct().ToList());
            _topics = graph.Topics.Where(t => _topicItems.ContainsKey(t.Id)).ToDictionary(t => t.Id);
            _groups = Group();

            var mentions = graph.Links.Where(l => l.Kind == KnowledgeModel.Mentions && _items.ContainsKey(l.FromId) && _items.ContainsKey(l.ToId)).ToList();
            _mentions = mentions.ToLookup(l => l.FromId, l => l.ToId);
            _mentionedBy = mentions.ToLookup(l => l.ToId, l => l.FromId);
            _makers = graph.Links.Where(l => l.Kind == KnowledgeModel.CreatedBy && _groupOfEntity.ContainsKey(l.ToId)).ToLookup(l => l.FromId, l => _groupOfEntity[l.ToId]);
            _learningsOfItem = _learnings.Values.SelectMany(l => l.Sources, (l, s) => (s.ItemId, l.Learning.Id)).ToLookup(p => p.ItemId, p => p.Id);
            _topicsOfItem = _topics.Keys.SelectMany(t => _topicItems[t], (t, item) => (item, t)).ToLookup(p => p.item, p => p.t);
            _namedByItem = _groups.SelectMany(g => g.Value.ItemIds, (g, item) => (item, target: (VaultNodes.Entity, g.Key)))
                .Concat(_toItem.Where(p => !_mentions[p.Item].Contains(p.Target) && !_mentionedBy[p.Item].Contains(p.Target))
                    .Select(p => (item: p.Item, target: (VaultNodes.Link, p.Target))))
                .ToLookup(p => p.item, p => p.target);

            _nodes.AddRange(_items.Values.Select(i => new Node(VaultNodes.Link, i.Id, "Links", 0, Time(i.CapturedAt), Heading(i), [])));
            _nodes.AddRange(_learnings.Values.Select(l => new Node(VaultNodes.Learning, l.Learning.Id, "Learnings", 1, Time(l.Learning.CreatedAt), l.Learning.Text, [])));
            _nodes.AddRange(_topics.Values.Select(t => new Node(VaultNodes.Topic, t.Id, "Topics", 2, Time(t.CreatedAt), t.Name, [])));
            _nodes.AddRange(_groups.Values.Select(g => new Node(VaultNodes.Entity, g.Entity.Entity.Id, g.Creator ? "People" : "Names", g.Creator ? 3 : 4,
                g.Entity.CreatedAt, g.Entity.Entity.Name, g.Ids)));
            Name(keptNames, renamable);
            _byKey = _nodes.ToDictionary(n => (n.Type, n.Id));
            Names = [Head(VaultNodes.Home, VaultNodes.Home, ""), .. _nodes.Select(n => Head(n.Type, n.Id, n.Folder))];
        }

        public IReadOnlyList<VaultName> Names { get; }

        public VaultNote Compose(VaultNode node)
        {
            var note = node.Type == VaultNodes.Home ? Home() : Compose(_byKey[(node.Type, node.Id)]);
            _composed?.Invoke(note.OwnPart);
            return note;
        }

        private VaultName Head(string type, string id, string folder) => new(new VaultNode(type, id), folder, NameOf(type, id));

        private static string Heading(CaptureItem item)
        {
            var title = item.Title?.Trim();
            if (string.IsNullOrWhiteSpace(item.DisplayTitle))
            {
                return string.IsNullOrEmpty(title) ? item.Url : title;
            }

            var cutFromTitle = title is not null && title != item.DisplayTitle
                && TextCut.AtWord(title, CaptureValidator.MaxDisplayTitleLength) == item.DisplayTitle;
            return cutFromTitle ? title! : item.DisplayTitle;
        }

        private Dictionary<string, EntityGroup> Group()
        {
            var links = _graph.Links
                .Where(l => l.Kind is "item-entity" or KnowledgeModel.CreatedBy && _items.ContainsKey(l.FromId))
                .ToLookup(l => l.ToId);
            var groups = new Dictionary<string, EntityGroup>();
            foreach (var same in _graph.Entities.GroupBy(e => VaultNames.OneLine(e.Entity.Name).Trim(), VaultNames.Comparer))
            {
                var oldest = same.OrderBy(e => e.CreatedAt).ThenBy(e => e.Entity.Id, StringComparer.Ordinal).ToList();
                var all = oldest.SelectMany(e => links[e.Entity.Id]).ToList();
                var itemIds = all.Select(l => l.FromId).Distinct().ToList();
                var maker = oldest.FirstOrDefault(e => links[e.Entity.Id].Any(l => l.Kind == KnowledgeModel.CreatedBy));
                if (maker is null && GiveToItem(oldest, itemIds))
                {
                    continue;
                }

                if (maker is null && itemIds.Count < 2)
                {
                    continue;
                }

                var node = maker ?? oldest[0];
                groups[node.Entity.Id] = new EntityGroup(node, maker is not null, [.. oldest.Select(e => e.Entity.Id)], itemIds);
                foreach (var entity in oldest)
                {
                    _groupOfEntity[entity.Entity.Id] = node.Entity.Id;
                }
            }

            return groups;
        }

        /// <summary>The item that was made for one of these entities gives their note. False when there is no such item.</summary>
        private bool GiveToItem(IReadOnlyList<VaultEntity> entities, IReadOnlyList<string> namedBy)
        {
            var made = entities.SelectMany(e => _graph.ItemsOfEntity.GetValueOrDefault(e.Entity.Id) ?? [])
                .Where(_items.ContainsKey)
                .Distinct()
                .OrderBy(id => _items[id].ArchivedAt is not null)
                .ThenBy(id => Time(_items[id].CapturedAt))
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToList();
            if (made.Count == 0)
            {
                return false;
            }

            var item = made[0];
            if (!_namesOfItem.TryGetValue(item, out var names))
            {
                _namesOfItem[item] = names = new HashSet<string>(StringComparer.Ordinal);
                _postsOfItem[item] = new HashSet<string>(StringComparer.Ordinal);
                _titleOfItem[item] = [];
            }

            _titleOfItem[item].Add(entities[0]);

            names.UnionWith(entities.SelectMany(e => e.Entity.Aliases.Prepend(e.Entity.Name))
                .Select(n => VaultNames.OneLine(n).Trim()).Where(n => n.Length > 0));
            _postsOfItem[item].UnionWith(namedBy.Except(made));
            _toItem.AddRange(namedBy.Union(made).Where(id => id != item).Select(id => (id, item)));
            return true;
        }

        private void Name(IReadOnlyDictionary<string, string> keptNames, IReadOnlySet<string>? renamable)
        {
            var taken = new HashSet<string>(keptNames.Values, VaultNames.Comparer);
            var home = (VaultNodes.Home, VaultNodes.Home);
            _names[home] = keptNames.GetValueOrDefault(VaultNames.Key(VaultNodes.Home, VaultNodes.Home)) ?? VaultNames.Take(VaultNames.Home, taken);
            taken.Add(VaultNames.Home);
            var oldestFirst = _nodes.OrderBy(n => n.Rank).ThenBy(n => n.CreatedAt).ThenBy(n => n.Id, StringComparer.Ordinal).ToList();
            _nodes.Clear();
            _nodes.AddRange(oldestFirst);
            foreach (var node in _nodes)
            {
                var kept = keptNames.GetValueOrDefault(node.Key)
                    ?? node.EarlierIds.Select(id => keptNames.GetValueOrDefault(VaultNames.Key(node.Type, id))).FirstOrDefault(n => n is not null);
                var title = TitleName(node);
                if (title is not null && (kept is null || (renamable?.Contains(node.Key) == true && IsOwnName(kept, node.Title)))
                    && taken.Add(title))
                {
                    _names[(node.Type, node.Id)] = title;
                    continue;
                }

                _names[(node.Type, node.Id)] = kept ?? VaultNames.Take(VaultNames.Clean(node.Title), taken);
            }
        }

        private string? TitleName(Node node) => node.Type switch
        {
            VaultNodes.Link => _titleOfItem.TryGetValue(node.Id, out var entities)
                ? VaultNames.Clean(entities.OrderBy(e => e.CreatedAt).ThenBy(e => e.Entity.Id, StringComparer.Ordinal).First().Entity.Name)
                : null,
            VaultNodes.Entity when node.Folder == "Names" => VaultNames.Clean(node.Title),
            _ => null,
        };

        /// <summary>A name that Squirrel gave from this title, with or without a number; not one that the user chose.</summary>
        private static bool IsOwnName(string name, string title)
        {
            var clean = VaultNames.Clean(title);
            return VaultNames.Comparer.Equals(name, clean) || VaultNames.Comparer.Equals(VaultNames.WithoutNumber(name), clean);
        }

        private string NameOf(string type, string id) => _names[(type, id)];

        private string Link(string type, string id)
        {
            var name = NameOf(type, id);
            return VaultNames.IsLinkable(name) ? $"[[{name}]]" : VaultText.Escape(name);
        }

        private List<string> ByName(string type, IEnumerable<string> ids) => [.. ids.Distinct().OrderBy(id => NameOf(type, id), StringComparer.Ordinal)];

        private List<string> Links(string type, IEnumerable<string> ids) => [.. ByName(type, ids).Select(id => Link(type, id))];

        private static NoteProperty LinkList(string name, IReadOnlyList<string> links) => new(name, VaultText.List(links.Select(VaultText.Quoted)));

        private static NoteProperty Plain(string name, IFormattable value) => new(name, value.ToString(null, CultureInfo.InvariantCulture));

        private static NoteProperty Text(string name, string value) => new(name, VaultText.Quoted(value));

        private VaultNote Compose(Node node) => node.Type switch
        {
            VaultNodes.Link => LinkNote(node, _items[node.Id]),
            VaultNodes.Learning => LearningNote(node, _learnings[node.Id]),
            VaultNodes.Topic => TopicNote(node, _topics[node.Id]),
            _ => EntityNote(node, _groups[node.Id]),
        };

        private VaultNote LinkNote(Node node, CaptureItem item)
        {
            var talksAbout = Links(VaultNodes.Link, _mentions[item.Id]);
            var foundThrough = Links(VaultNodes.Link, _mentionedBy[item.Id]);
            var learnings = ByName(VaultNodes.Learning, _learningsOfItem[item.Id]);
            var topics = Links(VaultNodes.Topic, _topicsOfItem[item.Id]);
            var creator = ByName(VaultNodes.Entity, _makers[item.Id]).FirstOrDefault();
            var creatorLink = creator is null ? null : Link(VaultNodes.Entity, creator);
            var names = _namedByItem[item.Id].Distinct()
                .Where(n => n != (VaultNodes.Entity, creator))
                .OrderBy(n => NameOf(n.Type, n.Id), StringComparer.Ordinal)
                .Select(n => Link(n.Type, n.Id))
                .ToList();
            var seenIn = Links(VaultNodes.Link, (_postsOfItem.GetValueOrDefault(item.Id) ?? [])
                .Where(id => id != item.Id && !_mentionedBy[item.Id].Contains(id) && !_mentions[item.Id].Contains(id)));
            var extracts = _graph.Extracts.GetValueOrDefault(item.Id) ?? [];

            List<INoteSection> sections =
            [
                new PropertySection(
                    Text("title", VaultNames.OneLine(Heading(item)).Trim()),
                    Text("url", item.Url),
                    new NoteProperty("kind", item.SourceType),
                    new NoteProperty("saved", Time(item.CapturedAt).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    new NoteProperty("tags", VaultText.List(VaultText.Tags(item.Tags)))),
                new QuoteSection(VaultText.Block(item.Note)),
                new ProseSection(null, VaultText.Block(item.Summary), "Not read yet."),
                new ListSection("It talks about", talksAbout, LinkList("talks_about", talksAbout)),
                new ListSection("Found through", foundThrough, LinkList("found_through", foundThrough)),
                new ListSection("You saw this in", seenIn, seenIn.Count == 0 ? [] : [LinkList("seen_in", seenIn)]),
                new ListSection("What you can learn", [.. learnings.Select(Lesson)], LinkList("learnings", [.. learnings.Select(id => Link(VaultNodes.Learning, id))])),
                .. _graph.Kinds.All.Select(k => new ExtractSection(k, extracts)),
                new LabelSection("Creator", creatorLink is null ? [] : [creatorLink], creatorLink is null ? [] : [Text("creator", creatorLink)]),
                new LabelSection("Topics", topics, LinkList("topics", topics)),
                new LabelSection("Names", names, LinkList("names", names)),
            ];
            return Note(node, "link", Heading(item), sections,
                ["title", "url", "kind", "creator", "talks_about", "found_through", "seen_in", "topics", "learnings", "names", "*", "saved", "tags"],
                _namesOfItem.GetValueOrDefault(item.Id));
        }

        private string Lesson(string learningId)
        {
            var why = VaultText.Line(_learnings[learningId].Learning.Why);
            return Link(VaultNodes.Learning, learningId) + (why.Length == 0 ? "" : ": " + why);
        }

        private VaultNote LearningNote(Node node, LearningDetail detail)
        {
            var learning = detail.Learning;
            var sources = detail.Sources
                .Where(s => _items.ContainsKey(s.ItemId))
                .OrderByDescending(s => s.Original)
                .ThenBy(s => NameOf(VaultNodes.Link, s.ItemId), StringComparer.Ordinal)
                .ToList();
            var original = sources.FirstOrDefault(s => s.Original);
            var saidBy = Links(VaultNodes.Link, sources.Select(s => s.ItemId));
            List<NoteProperty> properties = [LinkList("said_by", saidBy)];
            if (original is not null)
            {
                properties.Insert(0, Text("original", Link(VaultNodes.Link, original.ItemId)));
            }

            var who = sources.Select(s =>
            {
                var quote = VaultText.Line(s.Quote);
                return Link(VaultNodes.Link, s.ItemId) + (quote.Length == 0 ? "" : "\n  > " + quote);
            });
            return Note(node, "learning", learning.Text,
            [
                new ProseSection(null, VaultText.Line(learning.Why)),
                new ProseSection("How", VaultText.Line(learning.How)),
                new ListSection("Who says it", [.. who], [.. properties]),
                new PropertySection(Plain("links", learning.Links), new NoteProperty("doing", learning.Done ? "true" : "false")),
            ]);
        }

        private string Heard(string learningId) =>
            string.Create(CultureInfo.InvariantCulture, $"{Link(VaultNodes.Learning, learningId)} ({_learnings[learningId].Learning.Sources})");

        private List<string> MostHeard(IEnumerable<LearningDetail> learnings) => [.. learnings
            .OrderByDescending(l => l.Learning.Sources)
            .ThenByDescending(l => l.Learning.Links)
            .ThenBy(l => NameOf(VaultNodes.Learning, l.Learning.Id), StringComparer.Ordinal)
            .Select(l => l.Learning.Id)];

        private VaultNote TopicNote(Node node, KnowledgeTopic topic)
        {
            var items = _topicItems[topic.Id];
            var taught = MostHeard(items.SelectMany(i => _learningsOfItem[i]).Distinct().Select(id => _learnings[id]));
            return Note(node, "topic", topic.Name,
            [
                new PropertySection(Plain("links", items.Count)),
                new ProseSection(null, VaultText.Line(topic.Digest)),
                new ListSection("Links", Links(VaultNodes.Link, items)),
                new ListSection("What they teach", [.. taught.Select(Heard)]),
            ]);
        }

        private VaultNote EntityNote(Node node, EntityGroup group)
        {
            var entity = group.Entity.Entity;
            var items = Links(VaultNodes.Link, group.ItemIds);
            List<NoteProperty> properties = [LinkList("in_links", items)];
            if (!string.IsNullOrWhiteSpace(entity.Url))
            {
                properties.Add(Text("url", entity.Url));
            }

            return Note(node, group.Creator ? "creator" : "name", entity.Name,
            [
                new PropertySection(new NoteProperty("kind", entity.Type)),
                new ListSection("In your links", items, [.. properties]),
            ]);
        }

        private VaultNote Home()
        {
            var newest = _items.Values
                .OrderByDescending(i => Time(i.CapturedAt))
                .ThenBy(i => NameOf(VaultNodes.Link, i.Id), StringComparer.Ordinal)
                .Take(HomeEntries)
                .Select(i => Link(VaultNodes.Link, i.Id));
            List<INoteSection> sections =
            [
                new PropertySection(Plain("links", _items.Count), Plain("learnings", _learnings.Count)),
                new ListSection("What you hear most", [.. MostHeard(_learnings.Values).Take(HomeEntries).Select(Heard)]),
                new ListSection("Newest links", [.. newest]),
                new ListSection("Topics", Links(VaultNodes.Topic, _topics.Keys)),
            ];
            return new VaultNote(VaultNodes.Home, VaultNodes.Home, "", NameOf(VaultNodes.Home, VaultNodes.Home), Render("home", sections, []));
        }

        private VaultNote Note(Node node, string squirrel, string title, IReadOnlyList<INoteSection> sections, string[]? order = null,
            IReadOnlyCollection<string>? others = null)
        {
            var name = NameOf(node.Type, node.Id);
            var present = VaultNames.OneLine(title).Trim();
            var differs = present.Length > 0 && present != name && present != VaultNames.WithoutNumber(name);
            List<string> aliases = differs ? [present] : [];
            foreach (var other in (others ?? []).Order(StringComparer.Ordinal))
            {
                if (!VaultNames.Comparer.Equals(other, name) && !aliases.Contains(other, VaultNames.Comparer))
                {
                    aliases.Add(other);
                }
            }

            var identity = new PropertySection(
                new NoteProperty("aliases", VaultText.List(aliases.Select(VaultText.Quoted))),
                Text("squirrel_id", node.Id));
            return new VaultNote(node.Type, node.Id, node.Folder, name, Render(squirrel, [.. sections, identity], order ?? []));
        }

        private static string Render(string squirrel, IReadOnlyList<INoteSection> sections, string[] order)
        {
            int Position(NoteProperty property)
            {
                var at = Array.IndexOf(order, property.Name);
                return at >= 0 ? at : property.Name is "aliases" or "squirrel_id" ? order.Length : Array.IndexOf(order, "*");
            }

            var properties = sections.SelectMany(s => s.Properties);
            var part = new StringBuilder("---\nsquirrel: ").Append(squirrel).Append('\n');
            foreach (var property in order.Length == 0 ? properties : properties.OrderBy(Position))
            {
                part.Append(property.Name).Append(": ").Append(property.Value).Append('\n');
            }

            part.Append("---\n");
            var text = string.Join("\n\n", sections.Select(s => s.Text).Where(t => t is not null));
            if (text.Length > 0)
            {
                part.Append(text).Append('\n');
            }

            return part.Append('\n').ToString();
        }
    }
}
