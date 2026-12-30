using Squirrel.Core;

namespace Squirrel.Adapters;

public sealed class InMemoryLearningStore : ILearningStore
{
    private const string NoSource = "";

    private sealed record Source(string ItemId, string Text, string Why, string? How, string? Quote, int Position, DateTimeOffset AddedAt);

    private sealed class Data
    {
        public required string Id;
        public required KnowledgeOwner Owner;
        public required string CreatedAt;
        public string Text = "";
        public string Why = "";
        public string? How;
        public string TextItemId = NoSource;
        public bool Done;
        public Dictionary<string, Source> Sources = new(StringComparer.Ordinal);
    }

    private readonly record struct Pair(string A, string B)
    {
        public static Pair Of(string x, string y) => string.CompareOrdinal(x, y) < 0 ? new(x, y) : new(y, x);

        public bool Has(string id) => A == id || B == id;

        public string Other(string id) => A == id ? B : A;
    }

    private sealed record PairData(bool Different, string? ReasonItemId, string? Differs = null);

    private readonly InMemoryCaptureStore items;
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly TimeProvider time;
    private readonly Dictionary<string, Data> learnings = new(StringComparer.Ordinal);
    private readonly Dictionary<Pair, PairData> pairs = [];

    public InMemoryLearningStore(InMemoryCaptureStore items, InMemoryKnowledgeStore knowledge, TimeProvider time)
    {
        this.items = items;
        this.knowledge = knowledge;
        this.time = time;
        items.ItemDeleted += RemoveItem;
    }

    public Task<IReadOnlyList<Learning>> CandidatesAsync(KnowledgeOwner owner, string itemId, IReadOnlyList<string> texts, int limit, CancellationToken ct) =>
        Locked<IReadOnlyList<Learning>>(_ =>
        {
            var mentions = Mentions(owner);
            var own = Owned(owner).ToList();
            var had = own.Where(l => l.Sources.ContainsKey(itemId)).OrderBy(l => l.Sources[itemId].Position).ThenBy(l => l.Id, StringComparer.Ordinal);

            var topicLinks = knowledge.LinksOf(owner, "item-topic");
            var topics = topicLinks.Where(l => l.FromId == itemId).Select(l => l.ToId).ToHashSet(StringComparer.Ordinal);
            var neighbours = topicLinks.Where(l => topics.Contains(l.ToId)).Select(l => l.FromId).ToHashSet(StringComparer.Ordinal);
            var sameTopic = MostHeard(own.Where(l => l.Sources.Keys.Any(neighbours.Contains)), mentions);

            var words = texts.SelectMany(SearchWords.Of).ToHashSet(StringComparer.Ordinal);
            var sameWord = MostHeard(own.Where(l => SearchWords.Of($"{l.Text} {l.Why} {l.How}").Any(words.Contains)), mentions);

            return had.Concat(sameTopic).Concat(sameWord).Distinct().Take(limit).Select(l => ToLearning(l, mentions)).ToList();
        });

    public Task<ReplaceResult> ReplaceForItemAsync(KnowledgeOwner owner, string itemId, IReadOnlyList<LearningEntry> entries, CancellationToken ct) =>
        Locked(find =>
        {
            if (find(itemId) is not { } item || (item.Owner is not null && owner.For(item) != owner))
            {
                return new ReplaceResult([]);
            }

            var had = Owned(owner).Where(l => l.Sources.ContainsKey(itemId)).OrderBy(l => l.Id, StringComparer.Ordinal).ToList();
            var old = had.ToDictionary(l => l.Id, l => l.Sources[itemId], StringComparer.Ordinal);
            foreach (var learning in had)
            {
                learning.Sources.Remove(itemId);
            }

            var targets = Assign(owner, entries, had, old);
            var now = time.GetUtcNow();
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var target = targets[i];
                learnings[target.Id] = target;
                target.Sources[itemId] = new Source(itemId, entry.Text, entry.Why, entry.How, entry.Quote, entry.Position,
                    old.TryGetValue(target.Id, out var before) ? before.AddedAt : now);
            }

            var mentions = Mentions(owner);
            foreach (var learning in had.Concat(targets).Distinct())
            {
                SetWords(learning, mentions, find);
            }

            RemoveQuestionsOf(itemId);
            for (var i = 0; i < entries.Count; i++)
            {
                Ask(owner, targets[i].Id, entries[i], itemId);
            }

            foreach (var learning in had.Where(l => l.Done && l.Sources.Count == 0))
            {
                learning.TextItemId = NoSource;
            }

            DeleteWithoutSource(had);
            return new ReplaceResult(targets.Select(t => t.Id).ToList());
        });

    public Task<IReadOnlyList<Learning>> ListForItemAsync(KnowledgeOwner owner, string itemId, CancellationToken ct) =>
        Locked<IReadOnlyList<Learning>>(_ =>
        {
            var mentions = Mentions(owner);
            return Owned(owner).Where(l => l.Sources.ContainsKey(itemId))
                .OrderBy(l => l.Sources[itemId].Position).ThenBy(l => l.Id, StringComparer.Ordinal)
                .Select(l =>
                {
                    var source = l.Sources[itemId];
                    var known = l.Sources.Values.Any(other => other.ItemId != itemId && other.AddedAt < source.AddedAt
                        && !mentions.Contains((itemId, other.ItemId)) && !mentions.Contains((other.ItemId, itemId)));
                    return ToLearning(l, mentions) with { Item = new ItemLearning(source.Text, source.Why, source.How, source.Quote, source.Position, !known) };
                })
                .ToList();
        });

    public async Task<IReadOnlyDictionary<string, ItemLearningCounts>> CountForItemsAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        var counts = new Dictionary<string, ItemLearningCounts>(StringComparer.Ordinal);
        foreach (var itemId in itemIds.Distinct(StringComparer.Ordinal))
        {
            var found = await ListForItemAsync(owner, itemId, ct);
            if (found.Count > 0)
            {
                counts[itemId] = new ItemLearningCounts(found.Count, found.Count(l => !l.Item!.IsNew), found.Count(l => l.Item!.IsNew && !l.Done));
            }
        }

        return counts;
    }

    public Task<LearningPage> ListAsync(KnowledgeOwner owner, LearningQuery query, CancellationToken ct) =>
        Locked(_ =>
        {
            var mentions = Mentions(owner);
            var inTopic = query.TopicId is null ? null : knowledge.LinksOf(owner, "item-topic")
                .Where(l => l.ToId == query.TopicId).Select(l => l.FromId).ToHashSet(StringComparer.Ordinal);
            var counted = Owned(owner).Where(l => inTopic is null || l.Sources.Keys.Any(inTopic.Contains)).ToList();
            var links = counted.SelectMany(l => l.Sources.Keys).Distinct(StringComparer.Ordinal).Count();
            var all = counted.Select(l => ToLearning(l, mentions)).ToList();

            var newest = query.Sort == LearningSorts.Newest;
            var order = Comparer<(int Sources, int Links, string CreatedAt, string Id)>.Create((x, y) =>
            {
                var result = newest ? 0 : y.Sources.CompareTo(x.Sources);
                result = result != 0 || newest ? result : y.Links.CompareTo(x.Links);
                result = result != 0 ? result : string.CompareOrdinal(y.CreatedAt, x.CreatedAt);
                return result != 0 ? result : string.CompareOrdinal(x.Id, y.Id);
            });

            static (int, int, string, string) Key(Learning l) => (l.Sources, l.Links, l.CreatedAt, l.Id);
            var rows = all.Where(l => !query.Todo || !l.Done).OrderBy(Key, order).AsEnumerable();
            if (query.ContinuationToken is { } token)
            {
                var after = KeysetToken.Decode(query, token);
                rows = rows.Where(l => order.Compare(Key(l), after) > 0);
            }

            var found = rows.Take(LearningPage.Size + 1).ToList();
            var page = found.Take(LearningPage.Size).ToList();
            var next = found.Count > page.Count ? KeysetToken.Encode(query, page[^1].Sources, page[^1].Links, page[^1].CreatedAt, page[^1].Id) : null;
            return new LearningPage(page, all.Count, all.Count(l => l.Done), links, next);
        });

    public Task<LearningDetail?> GetAsync(KnowledgeOwner owner, string id, CancellationToken ct) =>
        Locked<LearningDetail?>(_ => Find(owner, id) is { } learning ? ToDetail(learning, Mentions(owner)) : null);

    public Task<IReadOnlyList<LearningDetail>> ListDetailsAsync(KnowledgeOwner owner, CancellationToken ct) =>
        Locked<IReadOnlyList<LearningDetail>>(_ =>
        {
            var mentions = Mentions(owner);
            return Owned(owner).OrderByDescending(l => l.CreatedAt, StringComparer.Ordinal).ThenBy(l => l.Id, StringComparer.Ordinal)
                .Select(l => ToDetail(l, mentions)).ToList();
        });

    public Task<Learning?> SetDoneAsync(KnowledgeOwner owner, string id, bool done, CancellationToken ct) =>
        Locked<Learning?>(_ =>
        {
            if (Find(owner, id) is not { } learning)
            {
                return null;
            }

            learning.Done = done;
            return ToLearning(learning, Mentions(owner));
        });

    public Task<SplitResult> SplitAsync(KnowledgeOwner owner, string id, string itemId, CancellationToken ct) =>
        Locked(find =>
        {
            if (Find(owner, id) is not { } learning || !learning.Sources.TryGetValue(itemId, out var source))
            {
                return new SplitResult(SplitStatus.NotFound, null);
            }

            if (learning.Sources.Count == 1)
            {
                return new SplitResult(SplitStatus.LastSource, null);
            }

            var split = New(owner);
            learnings[split.Id] = split;
            split.Sources[itemId] = source;
            learning.Sources.Remove(itemId);
            pairs[Pair.Of(id, split.Id)] = new PairData(true, null);
            var mentions = Mentions(owner);
            SetWords(split, mentions, find);
            SetWords(learning, mentions, find);
            return new SplitResult(SplitStatus.Split, split.Id);
        });

    public Task<string?> AnswerAsync(KnowledgeOwner owner, string id, string otherId, bool same, CancellationToken ct) =>
        Locked<string?>(find =>
        {
            if (id == otherId || Find(owner, id) is not { } learning || Find(owner, otherId) is not { } other)
            {
                return null;
            }

            if (same)
            {
                Join(learning, other);
                SetWords(learning, Mentions(owner), find);
            }
            else
            {
                pairs[Pair.Of(id, otherId)] = new PairData(true, null);
            }

            return id;
        });

    internal void DeleteOwner(KnowledgeOwner owner) =>
        items.Locked(_ =>
        {
            foreach (var learning in Owned(owner).ToList())
            {
                Delete(learning.Id);
            }

            return true;
        });

    internal int CountOwner(KnowledgeOwner owner) => items.Locked(_ => Owned(owner).Count());

    internal void MoveOwner(KnowledgeOwner from, KnowledgeOwner into) =>
        items.Locked(_ =>
        {
            foreach (var learning in Owned(from).ToList())
            {
                learning.Owner = into;
            }

            return true;
        });

    private Task<T> Locked<T>(Func<Func<string, CaptureItem?>, T> action) => Task.FromResult(items.Locked(action));

    private void RemoveItem(string itemId)
    {
        items.Locked(find =>
        {
            var touched = learnings.Values.Where(l => l.Sources.Remove(itemId)).ToList();
            RemoveQuestionsOf(itemId);
            foreach (var learning in touched)
            {
                SetWords(learning, Mentions(learning.Owner), find);
            }

            DeleteWithoutSource(touched);
            return true;
        });
    }

    private Data[] Assign(KnowledgeOwner owner, IReadOnlyList<LearningEntry> entries, List<Data> had, Dictionary<string, Source> old)
    {
        var targets = new Data?[entries.Count];
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var refused = new List<(int Index, List<Data> Partners)>();

        bool Take(int index, Data? learning)
        {
            if (learning is null || !taken.Add(learning.Id))
            {
                return false;
            }

            targets[index] = learning;
            return true;
        }

        Data? SameText(int index) => had.FirstOrDefault(l => !taken.Contains(l.Id) && LearningWords.Same(old[l.Id].Text, entries[index].Text));

        for (var i = 0; i < entries.Count; i++)
        {
            var join = entries[i].JoinId is { } id ? Find(owner, id) : null;
            if (join is null)
            {
                Take(i, SameText(i));
                continue;
            }

            var partners = old.ContainsKey(join.Id) ? [] : had.Where(l => IsDifferent(l.Id, join.Id)).ToList();
            if (partners.Count > 0)
            {
                refused.Add((i, partners));
            }
            else
            {
                Take(i, join);
            }
        }

        foreach (var (index, partners) in refused)
        {
            if (!Take(index, partners.FirstOrDefault(p => !taken.Contains(p.Id))))
            {
                Take(index, SameText(index));
            }
        }

        return targets.Select(t => t ?? New(owner)).ToArray();
    }

    private Data New(KnowledgeOwner owner) =>
        new() { Id = Guid.NewGuid().ToString("N"), Owner = owner, CreatedAt = CaptureValidator.FormatTimestamp(time.GetUtcNow()) };

    private void Ask(KnowledgeOwner owner, string id, LearningEntry entry, string itemId)
    {
        var askId = entry.AskId;
        if (askId is null || askId == id || Find(owner, askId) is null)
        {
            return;
        }

        var pair = Pair.Of(id, askId);
        if (!pairs.ContainsKey(pair) && Questions(id) < ILearningStore.MaxQuestions && Questions(askId) < ILearningStore.MaxQuestions)
        {
            pairs[pair] = new PairData(false, itemId, entry.AskReason);
        }
    }

    private void Join(Data learning, Data other)
    {
        foreach (var source in other.Sources.Values)
        {
            learning.Sources[source.ItemId] = learning.Sources.TryGetValue(source.ItemId, out var mine)
                ? mine with { AddedAt = mine.AddedAt < source.AddedAt ? mine.AddedAt : source.AddedAt }
                : source;
        }

        learning.Done = learning.Done && other.Done;
        pairs.Remove(Pair.Of(learning.Id, other.Id));
        var moved = new List<Pair>();
        foreach (var (pair, data) in pairs.Where(p => p.Key.Has(other.Id)).ToList())
        {
            pairs.Remove(pair);
            var target = Pair.Of(learning.Id, pair.Other(other.Id));
            if (!pairs.TryGetValue(target, out var existing))
            {
                pairs[target] = data;
                moved.Add(target);
            }
            else if (data.Different && !existing.Different)
            {
                pairs[target] = data;
            }
        }

        var surplus = Questions(learning.Id) - ILearningStore.MaxQuestions;
        foreach (var pair in moved.Where(p => !pairs[p].Different).OrderByDescending(p => p.Other(learning.Id), StringComparer.Ordinal).Take(Math.Max(surplus, 0)))
        {
            pairs.Remove(pair);
        }

        learnings.Remove(other.Id);
    }

    private void SetWords(Data learning, HashSet<(string From, string To)> mentions, Func<string, CaptureItem?> find)
    {
        var leading = learning.Sources.Values
            .OrderBy(s => find(s.ItemId)?.SourceType == "instagram")
            .ThenBy(s => !learning.Sources.Keys.Any(other => mentions.Contains((other, s.ItemId))))
            .ThenBy(s => s.AddedAt)
            .ThenBy(s => s.ItemId, StringComparer.Ordinal)
            .FirstOrDefault();
        if (leading is not null)
        {
            (learning.Text, learning.Why, learning.How, learning.TextItemId) = (leading.Text, leading.Why, leading.How, leading.ItemId);
        }
    }

    private void DeleteWithoutSource(IEnumerable<Data> touched)
    {
        foreach (var learning in touched.Where(l => l.Sources.Count == 0 && l.TextItemId != NoSource).ToList())
        {
            Delete(learning.Id);
        }
    }

    private void Delete(string id)
    {
        learnings.Remove(id);
        foreach (var pair in pairs.Keys.Where(p => p.Has(id)).ToList())
        {
            pairs.Remove(pair);
        }
    }

    private void RemoveQuestionsOf(string itemId)
    {
        foreach (var pair in pairs.Where(p => !p.Value.Different && p.Value.ReasonItemId == itemId).Select(p => p.Key).ToList())
        {
            pairs.Remove(pair);
        }
    }

    private int Questions(string id) => pairs.Count(p => !p.Value.Different && p.Key.Has(id));

    private bool IsDifferent(string a, string b) => pairs.TryGetValue(Pair.Of(a, b), out var pair) && pair.Different;

    private IEnumerable<Data> Owned(KnowledgeOwner owner) => learnings.Values.Where(l => l.Owner == owner);

    private LearningDetail ToDetail(Data learning, HashSet<(string From, string To)> mentions)
    {
        var sources = learning.Sources.Values
            .OrderBy(s => s.ItemId != learning.TextItemId).ThenByDescending(s => s.AddedAt).ThenBy(s => s.ItemId, StringComparer.Ordinal)
            .Select(s => new LearningSource(s.ItemId, s.Text, s.Quote, s.ItemId == learning.TextItemId,
                learning.Sources.Keys.Where(other => mentions.Contains((s.ItemId, other))).Order(StringComparer.Ordinal).FirstOrDefault()))
            .ToList();
        var asks = pairs.Where(p => !p.Value.Different && p.Key.Has(learning.Id))
            .Select(p => (Other: p.Key.Other(learning.Id), p.Value.Differs)).OrderBy(p => p.Other, StringComparer.Ordinal)
            .Select(p => new LearningAsk(p.Other, learnings[p.Other].Text, learnings[p.Other].Why, p.Differs))
            .ToList();
        return new LearningDetail(ToLearning(learning, mentions), sources, asks);
    }

    private Data? Find(KnowledgeOwner owner, string id) => learnings.TryGetValue(id, out var data) && data.Owner == owner ? data : null;

    private HashSet<(string From, string To)> Mentions(KnowledgeOwner owner) =>
        knowledge.LinksOf(owner, KnowledgeModel.Mentions).Select(l => (l.FromId, l.ToId)).ToHashSet();

    private static IEnumerable<Data> MostHeard(IEnumerable<Data> found, HashSet<(string From, string To)> mentions) =>
        found.OrderByDescending(l => RealSources(l, mentions)).ThenByDescending(l => l.CreatedAt, StringComparer.Ordinal).ThenBy(l => l.Id, StringComparer.Ordinal);

    private static int RealSources(Data learning, HashSet<(string From, string To)> mentions) =>
        learning.Sources.Count == 0 ? 0 : Math.Max(1, learning.Sources.Keys.Count(item => !learning.Sources.Keys.Any(other => mentions.Contains((item, other)))));

    private static Learning ToLearning(Data l, HashSet<(string From, string To)> mentions) =>
        new(l.Id, l.Text, l.Why, l.How, l.Sources.Count, RealSources(l, mentions), l.Done, l.CreatedAt);
}
