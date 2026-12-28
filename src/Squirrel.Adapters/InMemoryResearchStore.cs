using System.Text;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>ResearchStore adapter in process memory, for development and tests (D809).</summary>
public sealed class InMemoryResearchStore(TimeProvider time) : IResearchStore
{
    private sealed class Entry
    {
        public required Research Research;
        public bool RunQueued;
        public bool RunAgain;
        public int Run;
        public List<ResearchFinding> Findings = [];
        public List<ResearchQuestion> Questions = [];
        public readonly Dictionary<string, Message> Messages = [];
        public DateTimeOffset? NextLookAt;
        public readonly List<Suggestion> Suggestions = [];
    }

    private sealed class Suggestion
    {
        public required ResearchSuggestion Value;
        public required DateTimeOffset FoundAt;
    }

    private sealed class Message
    {
        public required ResearchMessage Value;
        public string? Kind;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = [];
    private readonly List<(KnowledgeOwner Owner, DateTimeOffset At)> looks = [];

    public Task<Research?> StartAsync(KnowledgeOwner owner, string topicId, string question, bool web, CancellationToken ct)
    {
        lock (gate)
        {
            var entry = entries.Values.FirstOrDefault(e => e.Research.TopicId == topicId);
            if (entry is null)
            {
                var research = new Research(NewId(), owner, topicId, question, ResearchStatus.Pending, false, null, [], Now(), null, null, web, null, 0);
                var added = new Entry { Research = research };
                entries.Add(research.Id, added);
                Schedule(added, web ? time.GetUtcNow() : null);
                return Task.FromResult<Research?>(added.Research);
            }

            if (entry.Research.Owner != owner || !entry.Research.Stopped)
            {
                return Task.FromResult<Research?>(null);
            }

            entry.Research = entry.Research with { Question = question, Status = ResearchStatus.Pending, Stopped = false, Error = null, Web = web };
            Schedule(entry, web ? time.GetUtcNow() : null);
            return Task.FromResult<Research?>(entry.Research);
        }
    }

    public Task<Research?> GetAsync(KnowledgeOwner owner, string id, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult(Owned(owner, id)?.Research);
        }
    }

    public Task<Research?> GetForWorkerAsync(string id, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult(entries.GetValueOrDefault(id)?.Research);
        }
    }

    public Task<IReadOnlyList<Research>> ListAsync(KnowledgeOwner owner, CancellationToken ct)
    {
        lock (gate)
        {
            // createdAt is fixed-width UTC, so ordinal order is time order.
            return Task.FromResult<IReadOnlyList<Research>>([.. entries.Values.Select(e => e.Research)
                .Where(r => r.Owner == owner)
                .OrderByDescending(r => r.CreatedAt, StringComparer.Ordinal)
                .ThenBy(r => r.Id, StringComparer.Ordinal)]);
        }
    }

    public Task<Research?> ChangeAsync(KnowledgeOwner owner, string id, string? question, bool? stopped, bool? web, CancellationToken ct)
    {
        lock (gate)
        {
            if (Owned(owner, id) is not { } entry)
            {
                return Task.FromResult<Research?>(null);
            }

            var before = entry.Research;
            var research = before with { Question = question ?? before.Question, Stopped = stopped ?? before.Stopped, Web = web ?? before.Web };
            entry.Research = research;
            if (stopped == true)
            {
                Stop(entry);
                research = entry.Research;
            }

            if (research.Stopped || !research.Web)
            {
                Schedule(entry, null);
                EndLooks(entry, _ => true);
            }
            else if (!before.Web || before.Stopped)
            {
                Schedule(entry, time.GetUtcNow());
            }

            return Task.FromResult<Research?>(entry.Research);
        }
    }

    public Task<bool> RequestRunAsync(string id, CancellationToken ct)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var entry) || entry.Research.Stopped)
            {
                return Task.FromResult(false);
            }

            if (entry.Research.Status == ResearchStatus.Running)
            {
                entry.RunAgain = true;
                return Task.FromResult(false);
            }

            if (entry.RunQueued || entry.Research.Status == ResearchStatus.WaitingQuota)
            {
                return Task.FromResult(false);
            }

            entry.RunQueued = true;
            entry.Research = entry.Research with { Status = ResearchStatus.Pending, Error = null };
            return Task.FromResult(true);
        }
    }

    public Task<int?> BeginRunAsync(string id, CancellationToken ct)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var entry) || entry.Research.Stopped
                || !(entry.RunQueued || entry.Research.Status is ResearchStatus.Running or ResearchStatus.WaitingQuota))
            {
                return Task.FromResult<int?>(null);
            }

            if (entry.RunQueued)
            {
                entry.RunQueued = false;
                entry.RunAgain = false;
            }

            entry.Research = entry.Research with { Status = ResearchStatus.Running };
            return Task.FromResult<int?>(++entry.Run);
        }
    }

    public Task<bool> WaitRunAsync(string id, int run, CancellationToken ct)
    {
        lock (gate)
        {
            if (Writable(id, run) is not { } entry)
            {
                return Task.FromResult(false);
            }

            entry.Research = entry.Research with { Status = ResearchStatus.WaitingQuota };
            return Task.FromResult(true);
        }
    }

    public Task<bool> FailRunAsync(string id, string error, int? run, CancellationToken ct)
    {
        lock (gate)
        {
            if (Writable(id, run) is not { } entry)
            {
                return Task.FromResult(false);
            }

            if (run is not null && entry.RunAgain)
            {
                Requeue(entry);
                return Task.FromResult(true);
            }

            entry.RunQueued = false;
            entry.RunAgain = false;
            entry.Research = entry.Research with { Status = ResearchStatus.Failed, Error = error };
            return Task.FromResult(false);
        }
    }

    public Task<bool> FinishRunAsync(string id, int run, ResearchResult result, CancellationToken ct)
    {
        lock (gate)
        {
            if (Writable(id, run) is not { } entry)
            {
                return Task.FromResult(false);
            }

            entry.Research = entry.Research with
            {
                Answer = result.Answer,
                Citations = [.. result.Citations],
                UpdatedAt = Now(),
                Status = ResearchStatus.Ready,
                Error = null,
            };
            entry.Findings =
            [
                .. result.Findings.Select(f => new ResearchFinding(NewId(), f.Text, [.. f.Citations], f.Kind, ResearchOrigin.Model, f.Why)),
                .. entry.Findings.Where(f => f.Origin != ResearchOrigin.Model),
            ];
            var answered = result.AnsweredQuestions.ToHashSet(StringComparer.Ordinal);
            var looking = entry.Questions.Where(q => q.Origin == ResearchOrigin.Model && q.State == QuestionState.Looking).ToList();
            var asked = looking.Select(q => q.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
            entry.Questions =
            [
                .. entry.Questions.Where(q => looking.Contains(q) || (q.Origin == ResearchOrigin.User && !answered.Contains(q.Text))),
                .. result.OpenQuestions.Where(text => !asked.Contains(text))
                    .Take(Math.Max(0, ResearchLimits.MaxModelQuestions - looking.Count))
                    .Select(text => new ResearchQuestion(NewId(), text, ResearchOrigin.Model, QuestionState.Open)),
            ];

            var again = entry.RunAgain;
            if (again)
            {
                Requeue(entry);
            }

            return Task.FromResult(again);
        }
    }

    public Task<IReadOnlyList<string>> ListQueuedRunsAsync(CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<string>>(
                [.. entries.Values.Where(e => !e.Research.Stopped && (e.RunQueued || e.Research.Status == ResearchStatus.Pending)).Select(e => e.Research.Id)]);
        }
    }

    public Task<IReadOnlyList<string>> ListBusyRunsAsync(CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<string>>([.. entries.Values
                .Where(e => e.Research is { Stopped: false, Status: ResearchStatus.Running or ResearchStatus.WaitingQuota })
                .Select(e => e.Research.Id)]);
        }
    }

    public Task<IReadOnlyList<ResearchFinding>?> ListFindingsAsync(KnowledgeOwner owner, string id, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<ResearchFinding>?>(Owned(owner, id)?.Findings.ToList());
        }
    }

    public Task<IReadOnlyList<ResearchQuestion>?> ListQuestionsAsync(KnowledgeOwner owner, string id, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<ResearchQuestion>?>(Owned(owner, id)?.Questions.ToList());
        }
    }

    public Task<ResearchQuestion?> AddQuestionAsync(KnowledgeOwner owner, string id, string text, CancellationToken ct)
    {
        lock (gate)
        {
            if (Owned(owner, id) is not { } entry
                || entry.Questions.Count(q => q.Origin == ResearchOrigin.User) >= ResearchLimits.MaxUserQuestions)
            {
                return Task.FromResult<ResearchQuestion?>(null);
            }

            var question = new ResearchQuestion(NewId(), text, ResearchOrigin.User, QuestionState.Open);
            entry.Questions.Add(question);
            return Task.FromResult<ResearchQuestion?>(question);
        }
    }

    public Task<ResearchMessage?> AddMessageAsync(KnowledgeOwner owner, string id, string question, CancellationToken ct)
    {
        lock (gate)
        {
            if (Owned(owner, id) is not { } entry)
            {
                return Task.FromResult<ResearchMessage?>(null);
            }

            var message = new ResearchMessage(NewId(), id, question, AskStatus.Pending, null, [], null, null, Now(), null);
            entry.Messages.Add(message.Id, new Message { Value = message });
            return Task.FromResult<ResearchMessage?>(message);
        }
    }

    public Task<IReadOnlyList<ResearchMessage>?> ListMessagesAsync(KnowledgeOwner owner, string id, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<ResearchMessage>?>(Owned(owner, id) is not { } entry ? null : entry.Messages.Values
                .Select(m => m.Value)
                .OrderBy(m => m.CreatedAt, StringComparer.Ordinal)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .TakeLast(ResearchLimits.MaxListedMessages)
                .ToList());
        }
    }

    public Task<IReadOnlyList<ResearchMessage>> ListRecentMessagesAsync(KnowledgeOwner owner, int count, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<ResearchMessage>>([.. entries.Values
                .Where(e => e.Research.Owner == owner)
                .SelectMany(e => e.Messages.Values)
                .Select(m => m.Value)
                .OrderByDescending(m => m.CreatedAt, StringComparer.Ordinal)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .Take(count)]);
        }
    }

    public Task<ResearchMessage?> GetMessageForWorkerAsync(string messageId, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult(Find(messageId)?.Value);
        }
    }

    public Task<IReadOnlyList<string>> ListOpenMessagesAsync(DateTimeOffset createdBefore, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<string>>([.. entries.Values
                .SelectMany(e => e.Messages.Values)
                .Select(m => m.Value)
                .Where(m => m.Status is not (AskStatus.Answered or AskStatus.Failed)
                    && CaptureValidator.ParseTimestamp(m.CreatedAt) < createdBefore)
                .Select(m => m.Id)]);
        }
    }

    public Task<bool> SetMessageStatusAsync(string messageId, string status, string? error, CancellationToken ct)
    {
        lock (gate)
        {
            if (Open(messageId) is not { } message)
            {
                return Task.FromResult(false);
            }

            message.Value = message.Value with { Status = status, Error = error };
            return Task.FromResult(true);
        }
    }

    public Task<bool> CompleteMessageAsync(string messageId, string answer, IReadOnlyList<string> citations, bool answered, string kind,
        CancellationToken ct)
    {
        lock (gate)
        {
            if (Open(messageId) is not { } message)
            {
                return Task.FromResult(false);
            }

            message.Value = message.Value with
            {
                Status = AskStatus.Answered,
                Answer = answer,
                Citations = [.. citations],
                Answered = answered,
                Error = null,
            };
            message.Kind = kind;
            return Task.FromResult(true);
        }
    }

    public Task<ResearchFinding?> KeepAsync(KnowledgeOwner owner, string id, string messageId, CancellationToken ct)
    {
        lock (gate)
        {
            if (Owned(owner, id) is not { } entry || !entry.Messages.TryGetValue(messageId, out var message)
                || message.Value is not { Status: AskStatus.Answered, Answered: true })
            {
                return Task.FromResult<ResearchFinding?>(null);
            }

            if (message.Value.KeptFindingId is { } kept)
            {
                return Task.FromResult(entry.Findings.Find(f => f.Id == kept));
            }

            var finding = new ResearchFinding(NewId(), message.Value.Answer!, message.Value.Citations, message.Kind!, ResearchOrigin.Chat);
            entry.Findings.Add(finding);
            message.Value = message.Value with { KeptFindingId = finding.Id };
            return Task.FromResult<ResearchFinding?>(finding);
        }
    }

    public Task<int> AddSuggestionsAsync(string researchId, IReadOnlyList<ResearchSuggestion> found, int maxPerWeek, CancellationToken ct)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(researchId, out var entry) || entry.Research.Stopped || !entry.Research.Web)
            {
                return Task.FromResult(0);
            }

            var now = time.GetUtcNow();
            var recent = entry.Suggestions.Count(s => s.FoundAt > now - ResearchLimits.SuggestionWindow);
            var addresses = entry.Suggestions.Select(s => s.Value.Url).ToHashSet(StringComparer.Ordinal);
            var stored = 0;
            foreach (var one in found)
            {
                if (recent + stored >= maxPerWeek)
                {
                    break;
                }

                if (UrlResolver.Normalize(one.Url?.Trim()) is not { } url
                    || Encoding.UTF8.GetByteCount(url) > ResearchLimits.MaxSuggestionUrlBytes || !addresses.Add(url))
                {
                    continue;
                }

                var value = one with { Id = NewId(), Url = url, State = SuggestionState.Waiting, FoundAt = Now(), ItemId = null };
                entry.Suggestions.Add(new Suggestion { Value = value, FoundAt = now });
                stored++;
            }

            if (stored > 0)
            {
                Changed(entry);
            }

            return Task.FromResult(stored);
        }
    }

    public Task<IReadOnlyList<ResearchSuggestion>?> ListSuggestionsAsync(KnowledgeOwner owner, string researchId, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<ResearchSuggestion>?>(Owned(owner, researchId)?.Suggestions
                .Select(s => s.Value)
                .OrderBy(s => s.FoundAt, StringComparer.Ordinal)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToList());
        }
    }

    public Task<ResearchSuggestion?> DecideAsync(KnowledgeOwner owner, string researchId, string suggestionId, string state, string? itemId,
        CancellationToken ct)
    {
        lock (gate)
        {
            if (Owned(owner, researchId) is not { } entry || entry.Suggestions.Find(s => s.Value.Id == suggestionId) is not { } suggestion)
            {
                return Task.FromResult<ResearchSuggestion?>(null);
            }

            if (suggestion.Value.State == SuggestionState.Waiting)
            {
                suggestion.Value = suggestion.Value with { State = state, ItemId = state == SuggestionState.Kept ? itemId : null };
                Changed(entry);
            }

            return Task.FromResult<ResearchSuggestion?>(suggestion.Value);
        }
    }

    public Task<LookStart> BeginLookAsync(KnowledgeOwner owner, string researchId, string questionId, int maxPerDay, CancellationToken ct)
    {
        lock (gate)
        {
            if (Owned(owner, researchId) is not { } entry || entry.Questions.Find(q => q.Id == questionId) is not { } question)
            {
                return Task.FromResult(LookStart.Unknown);
            }

            if (question.State == QuestionState.Looking)
            {
                return Task.FromResult(LookStart.AlreadyLooking);
            }

            var now = time.GetUtcNow();
            if (looks.Count(l => l.Owner == owner && l.At.UtcDateTime.Date == now.UtcDateTime.Date) >= maxPerDay)
            {
                return Task.FromResult(LookStart.LimitReached);
            }

            looks.Add((owner, now));
            entry.Questions[entry.Questions.IndexOf(question)] = question with { State = QuestionState.Looking };
            Changed(entry);
            return Task.FromResult(LookStart.Started);
        }
    }

    public Task<ResearchLookQuestion?> GetQuestionForWorkerAsync(string questionId, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult(entries.Values
                .SelectMany(e => e.Questions.Select(q => new ResearchLookQuestion(e.Research.Id, q)))
                .FirstOrDefault(q => q.Question.Id == questionId));
        }
    }

    public Task EndLookAsync(string questionId, CancellationToken ct)
    {
        lock (gate)
        {
            foreach (var entry in entries.Values)
            {
                EndLooks(entry, q => q.Id == questionId);
            }

            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<string>> ListLookingQuestionsAsync(CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<string>>([.. entries.Values
                .SelectMany(e => e.Questions)
                .Where(q => q.State == QuestionState.Looking)
                .Select(q => q.Id)]);
        }
    }

    public Task<IReadOnlyList<string>> DueForLookAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<string>>([.. entries.Values
                .Where(e => !e.Research.Stopped && e.Research.Web && e.NextLookAt <= now)
                .OrderBy(e => e.NextLookAt)
                .ThenBy(e => e.Research.Id, StringComparer.Ordinal)
                .Take(limit)
                .Select(e => e.Research.Id)]);
        }
    }

    public Task ScheduleLookAsync(string researchId, DateTimeOffset at, CancellationToken ct)
    {
        lock (gate)
        {
            if (entries.TryGetValue(researchId, out var entry) && !entry.Research.Stopped && entry.Research.Web)
            {
                Schedule(entry, at);
            }

            return Task.CompletedTask;
        }
    }

    private static void Schedule(Entry entry, DateTimeOffset? at)
    {
        entry.NextLookAt = at;
        entry.Research = entry.Research with { NextLookAt = at is { } next ? CaptureValidator.FormatTimestamp(next) : null };
    }

    private static void Changed(Entry entry) => entry.Research = entry.Research with { Changes = entry.Research.Changes + 1 };

    private static void EndLooks(Entry entry, Func<ResearchQuestion, bool> which)
    {
        var ended = false;
        for (var i = 0; i < entry.Questions.Count; i++)
        {
            if (entry.Questions[i].State == QuestionState.Looking && which(entry.Questions[i]))
            {
                entry.Questions[i] = entry.Questions[i] with { State = QuestionState.Open };
                ended = true;
            }
        }

        if (ended)
        {
            Changed(entry);
        }
    }

    /// <summary>Deletes the research of <paramref name="owner"/>. Returns the research ids and the message ids, for their jobs.</summary>
    internal (HashSet<string> ResearchIds, HashSet<string> MessageIds, HashSet<string> QuestionIds) DeleteOwner(KnowledgeOwner owner)
    {
        lock (gate)
        {
            var gone = entries.Values.Where(e => e.Research.Owner == owner).ToList();
            foreach (var entry in gone)
            {
                entries.Remove(entry.Research.Id);
            }

            looks.RemoveAll(l => l.Owner == owner);

            return (gone.Select(e => e.Research.Id).ToHashSet(StringComparer.Ordinal),
                gone.SelectMany(e => e.Messages.Keys).ToHashSet(StringComparer.Ordinal),
                gone.SelectMany(e => e.Questions.Select(q => q.Id)).ToHashSet(StringComparer.Ordinal));
        }
    }

    /// <summary>Moves the research of <paramref name="from"/>, to the topics that stay, and stops all but the newest of one topic.</summary>
    internal void MoveOwner(KnowledgeOwner from, KnowledgeOwner into, IReadOnlyDictionary<string, string> topics)
    {
        lock (gate)
        {
            foreach (var entry in entries.Values.Where(e => e.Research.Owner == from))
            {
                var topicId = topics.GetValueOrDefault(entry.Research.TopicId) ?? entry.Research.TopicId;
                entry.Research = entry.Research with { Owner = into, TopicId = topicId };
            }

            var running = entries.Values.Select(e => e.Research).Where(r => r.Owner == into && !r.Stopped)
                .Select(r => new MergeResearch(r.Id, r.TopicId, r.CreatedAt));
            foreach (var id in MergeRules.Stopped(running).ToList())
            {
                var entry = entries[id];
                entry.Research = entry.Research with { Stopped = true };
                Stop(entry);
                Schedule(entry, null);
                EndLooks(entry, _ => true);
            }

            for (var i = 0; i < looks.Count; i++)
            {
                if (looks[i].Owner == from)
                {
                    looks[i] = (into, looks[i].At);
                }
            }
        }
    }

    private static void Stop(Entry entry)
    {
        entry.Run++;
        entry.RunQueued = false;
        entry.RunAgain = false;
        var busy = entry.Research.Status is ResearchStatus.Pending or ResearchStatus.Running or ResearchStatus.WaitingQuota;
        entry.Research = entry.Research with { Status = busy ? ResearchStatus.Ready : entry.Research.Status, Error = null };
    }

    private static string NewId() => Guid.NewGuid().ToString();

    private string Now() => CaptureValidator.FormatTimestamp(time.GetUtcNow());

    private static void Requeue(Entry entry)
    {
        entry.RunQueued = true;
        entry.RunAgain = false;
        entry.Research = entry.Research with { Status = ResearchStatus.Pending, Error = null };
    }

    private Entry? Owned(KnowledgeOwner owner, string id) =>
        entries.TryGetValue(id, out var entry) && entry.Research.Owner == owner ? entry : null;

    private Entry? Writable(string id, int? run) =>
        entries.TryGetValue(id, out var entry) && !entry.Research.Stopped && (run is null || run == entry.Run) ? entry : null;

    private Message? Find(string messageId) =>
        entries.Values.Select(e => e.Messages.GetValueOrDefault(messageId)).FirstOrDefault(m => m is not null);

    private Message? Open(string messageId) =>
        Find(messageId) is { Value.Status: not (AskStatus.Answered or AskStatus.Failed) } message ? message : null;
}
