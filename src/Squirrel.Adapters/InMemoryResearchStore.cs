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
    }

    private sealed class Message
    {
        public required ResearchMessage Value;
        public string? Kind;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = [];

    public Task<Research?> StartAsync(KnowledgeOwner owner, string topicId, string question, CancellationToken ct)
    {
        lock (gate)
        {
            var entry = entries.Values.FirstOrDefault(e => e.Research.TopicId == topicId);
            if (entry is null)
            {
                var research = new Research(NewId(), owner, topicId, question, ResearchStatus.Pending, false, null, [], Now(), null, null);
                entries.Add(research.Id, new Entry { Research = research });
                return Task.FromResult<Research?>(research);
            }

            if (entry.Research.Owner != owner || !entry.Research.Stopped)
            {
                return Task.FromResult<Research?>(null);
            }

            entry.Research = entry.Research with { Question = question, Status = ResearchStatus.Pending, Stopped = false, Error = null };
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

    public Task<Research?> ChangeAsync(KnowledgeOwner owner, string id, string? question, bool? stopped, CancellationToken ct)
    {
        lock (gate)
        {
            if (Owned(owner, id) is not { } entry)
            {
                return Task.FromResult<Research?>(null);
            }

            var research = entry.Research with { Question = question ?? entry.Research.Question, Stopped = stopped ?? entry.Research.Stopped };
            if (stopped == true)
            {
                entry.Run++;
                entry.RunQueued = false;
                entry.RunAgain = false;
                var busy = research.Status is ResearchStatus.Pending or ResearchStatus.Running or ResearchStatus.WaitingQuota;
                research = research with { Status = busy ? ResearchStatus.Ready : research.Status, Error = null };
            }

            entry.Research = research;
            return Task.FromResult<Research?>(research);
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
                .. result.Findings.Select(f => new ResearchFinding(NewId(), f.Text, [.. f.Citations], f.Kind, ResearchOrigin.Model)),
                .. entry.Findings.Where(f => f.Origin != ResearchOrigin.Model),
            ];
            var answered = result.AnsweredQuestions.ToHashSet(StringComparer.Ordinal);
            entry.Questions =
            [
                .. entry.Questions.Where(q => q.Origin == ResearchOrigin.User && !answered.Contains(q.Text)),
                .. result.OpenQuestions.Select(text => new ResearchQuestion(NewId(), text, ResearchOrigin.Model)),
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
                [.. entries.Values.Where(e => e.RunQueued && !e.Research.Stopped).Select(e => e.Research.Id)]);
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

            var question = new ResearchQuestion(NewId(), text, ResearchOrigin.User);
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

    /// <summary>Deletes the research of <paramref name="owner"/>. Returns the research ids and the message ids, for their jobs.</summary>
    internal (HashSet<string> ResearchIds, HashSet<string> MessageIds) DeleteOwner(KnowledgeOwner owner)
    {
        lock (gate)
        {
            var gone = entries.Values.Where(e => e.Research.Owner == owner).ToList();
            foreach (var entry in gone)
            {
                entries.Remove(entry.Research.Id);
            }

            return (gone.Select(e => e.Research.Id).ToHashSet(StringComparer.Ordinal),
                gone.SelectMany(e => e.Messages.Keys).ToHashSet(StringComparer.Ordinal));
        }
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
