using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>
/// ResearchStore adapter: researches, research_findings, research_questions, research_messages (D809), research_suggestions and
/// research_looks (D824).
/// Each change of a research locks its row first, so the run state and the positions of its rows have one writer at a time.
/// </summary>
public sealed class PostgresResearchStore(IDbContextFactory<SquirrelDbContext> contexts, TimeProvider time) : IResearchStore
{
    public async Task<Research?> StartAsync(KnowledgeOwner owner, string topicId, string question, bool web, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = (await db.Researches.FromSql($"SELECT * FROM researches WHERE topic_id = {topicId} ORDER BY stopped LIMIT 1 FOR UPDATE").ToListAsync(ct))
            .SingleOrDefault();
        if (row is null)
        {
            row = new ResearchRow
            {
                Id = NewId(),
                OwnerProvider = owner.Provider,
                OwnerUserId = owner.UserId,
                TopicId = topicId,
                Question = question,
                Status = ResearchStatus.Pending,
                Citations = "[]",
                CreatedAt = Now(),
                Web = web,
                NextLookAt = web ? Now() : null,
            };
            db.Researches.Add(row);
        }
        else if (row.OwnerProvider != owner.Provider || row.OwnerUserId != owner.UserId || !row.Stopped)
        {
            return null;
        }
        else
        {
            (row.Question, row.Status, row.Stopped, row.Error) = (question, ResearchStatus.Pending, false, null);
            (row.Web, row.NextLookAt) = (web, web ? Now() : null);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another start on this topic committed first.
            return null;
        }

        await transaction.CommitAsync(ct);
        return ToResearch(row);
    }

    public async Task<Research?> GetAsync(KnowledgeOwner owner, string id, CancellationToken ct) =>
        await GetForWorkerAsync(id, ct) is { } research && research.Owner == owner ? research : null;

    public async Task<Research?> GetForWorkerAsync(string id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var row = await db.Researches.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        return row is null ? null : ToResearch(row);
    }

    public async Task<IReadOnlyList<Research>> ListAsync(KnowledgeOwner owner, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var rows = await db.Researches.AsNoTracking()
            .Where(r => r.OwnerProvider == owner.Provider && r.OwnerUserId == owner.UserId)
            .OrderByDescending(r => r.CreatedAt).ThenBy(r => EF.Functions.Collate(r.Id, "C"))
            .ToListAsync(ct);
        return [.. rows.Select(ToResearch)];
    }

    public Task<Research?> ChangeAsync(KnowledgeOwner owner, string id, string? question, bool? stopped, bool? web, CancellationToken ct) =>
        LockedAsync<Research?>(id, async (db, row) =>
        {
            if (!Owns(owner, row))
            {
                return null;
            }

            var (wasStopped, wasWeb) = (row.Stopped, row.Web);
            row.Web = web ?? row.Web;
            row.Question = question ?? row.Question;
            row.Stopped = stopped ?? row.Stopped;
            if (stopped == true)
            {
                (row.Run, row.RunQueued, row.RunAgain, row.Error) = (row.Run + 1, false, false, null);
                if (row.Status is ResearchStatus.Pending or ResearchStatus.Running or ResearchStatus.WaitingQuota)
                {
                    row.Status = ResearchStatus.Ready;
                }
            }

            if (row.Stopped || !row.Web)
            {
                row.NextLookAt = null;
                await EndLooksAsync(db, row, db.ResearchQuestions.Where(q => q.ResearchId == id), ct);
            }
            else if (!wasWeb || wasStopped)
            {
                row.NextLookAt = Now();
            }

            return ToResearch(row);
        }, null, ct);

    public Task<bool> RequestRunAsync(string id, CancellationToken ct) =>
        LockedAsync(id, (_, row) =>
        {
            if (row.Stopped)
            {
                return Task.FromResult(false);
            }

            if (row.Status == ResearchStatus.Running)
            {
                row.RunAgain = true;
                return Task.FromResult(false);
            }

            if (row.RunQueued || row.Status == ResearchStatus.WaitingQuota)
            {
                return Task.FromResult(false);
            }

            (row.RunQueued, row.Status, row.Error) = (true, ResearchStatus.Pending, null);
            return Task.FromResult(true);
        }, false, ct);

    public Task<int?> BeginRunAsync(string id, CancellationToken ct) =>
        LockedAsync<int?>(id, (_, row) =>
        {
            if (row.Stopped || !(row.RunQueued || row.Status is ResearchStatus.Running or ResearchStatus.WaitingQuota))
            {
                return Task.FromResult<int?>(null);
            }

            if (row.RunQueued)
            {
                (row.RunQueued, row.RunAgain) = (false, false);
            }

            row.Status = ResearchStatus.Running;
            return Task.FromResult<int?>(++row.Run);
        }, null, ct);

    public Task<bool> WaitRunAsync(string id, int run, CancellationToken ct) =>
        LockedAsync(id, (_, row) =>
        {
            if (!Writable(row, run))
            {
                return Task.FromResult(false);
            }

            row.Status = ResearchStatus.WaitingQuota;
            return Task.FromResult(true);
        }, false, ct);

    public Task<bool> FailRunAsync(string id, string error, int? run, CancellationToken ct) =>
        LockedAsync(id, (_, row) =>
        {
            if (!Writable(row, run))
            {
                return Task.FromResult(false);
            }

            if (run is not null && row.RunAgain)
            {
                Requeue(row);
                return Task.FromResult(true);
            }

            (row.RunQueued, row.RunAgain, row.Status, row.Error) = (false, false, ResearchStatus.Failed, error);
            return Task.FromResult(false);
        }, false, ct);

    public Task<bool> FinishRunAsync(string id, int run, ResearchResult result, CancellationToken ct) =>
        LockedAsync(id, async (db, row) =>
        {
            if (!Writable(row, run))
            {
                return false;
            }

            var now = Now();
            (row.Answer, row.Citations, row.UpdatedAt, row.Status, row.Error) =
                (result.Answer, JsonSerializer.Serialize(result.Citations), now, ResearchStatus.Ready, null);

            await db.ResearchFindings.Where(f => f.ResearchId == id && f.Origin == ResearchOrigin.Model).ExecuteDeleteAsync(ct);
            var finding = await NextFindingPositionAsync(db, id, ct);
            db.ResearchFindings.AddRange(result.Findings.Select(f => Finding(id, f.Text, JsonSerializer.Serialize(f.Citations), f.Kind, ResearchOrigin.Model, finding++, now, f.Why)));

            var answered = result.AnsweredQuestions.ToArray();
            var looking = await db.ResearchQuestions
                .Where(q => q.ResearchId == id && q.Origin == ResearchOrigin.Model && q.State == QuestionState.Looking)
                .Select(q => q.Text)
                .ToListAsync(ct);
            await db.ResearchQuestions.Where(q => q.ResearchId == id
                    && (q.Origin == ResearchOrigin.User ? answered.Contains(q.Text) : q.State != QuestionState.Looking))
                .ExecuteDeleteAsync(ct);
            var question = await NextQuestionPositionAsync(db, id, ct);
            var asked = looking.ToHashSet(StringComparer.OrdinalIgnoreCase);
            db.ResearchQuestions.AddRange(result.OpenQuestions.Where(text => !asked.Contains(text))
                .Take(Math.Max(0, ResearchLimits.MaxModelQuestions - looking.Count))
                .Select(text => Question(id, text, ResearchOrigin.Model, question++, now)));

            if (!row.RunAgain)
            {
                return false;
            }

            Requeue(row);
            return true;
        }, false, ct);

    public async Task<IReadOnlyList<string>> ListQueuedRunsAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Researches.Where(r => !r.Stopped && (r.RunQueued || r.Status == ResearchStatus.Pending)).Select(r => r.Id).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<string>> ListBusyRunsAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Researches
            .Where(r => !r.Stopped && (r.Status == ResearchStatus.Running || r.Status == ResearchStatus.WaitingQuota))
            .Select(r => r.Id).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ResearchFinding>?> ListFindingsAsync(KnowledgeOwner owner, string id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (!await Owned(db, owner, id).AnyAsync(ct))
        {
            return null;
        }

        var rows = await db.ResearchFindings.AsNoTracking().Where(f => f.ResearchId == id)
            .OrderBy(f => f.Origin != ResearchOrigin.Model).ThenBy(f => f.Position)
            .ToListAsync(ct);
        return [.. rows.Select(ToFinding)];
    }

    public async Task<IReadOnlyList<ResearchQuestion>?> ListQuestionsAsync(KnowledgeOwner owner, string id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (!await Owned(db, owner, id).AnyAsync(ct))
        {
            return null;
        }

        return await db.ResearchQuestions.Where(q => q.ResearchId == id).OrderBy(q => q.Position)
            .Select(q => new ResearchQuestion(q.Id, q.Text, q.Origin, q.State))
            .ToListAsync(ct);
    }

    public Task<ResearchQuestion?> AddQuestionAsync(KnowledgeOwner owner, string id, string text, CancellationToken ct) =>
        LockedAsync<ResearchQuestion?>(id, async (db, row) =>
        {
            if (!Owns(owner, row)
                || await db.ResearchQuestions.CountAsync(q => q.ResearchId == id && q.Origin == ResearchOrigin.User, ct) >= ResearchLimits.MaxUserQuestions)
            {
                return null;
            }

            var question = Question(id, text, ResearchOrigin.User, await NextQuestionPositionAsync(db, id, ct), Now());
            db.ResearchQuestions.Add(question);
            return ToQuestion(question);
        }, null, ct);

    public async Task<ResearchMessage?> AddMessageAsync(KnowledgeOwner owner, string id, string question, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (!await Owned(db, owner, id).AnyAsync(ct))
        {
            return null;
        }

        var row = new ResearchMessageRow { Id = NewId(), ResearchId = id, Question = question, Status = AskStatus.Pending, Citations = "[]", CreatedAt = Now() };
        db.ResearchMessages.Add(row);
        await db.SaveChangesAsync(ct);
        return ToMessage(row);
    }

    public async Task<IReadOnlyList<ResearchMessage>?> ListMessagesAsync(KnowledgeOwner owner, string id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (!await Owned(db, owner, id).AnyAsync(ct))
        {
            return null;
        }

        var rows = await db.ResearchMessages.AsNoTracking().Where(m => m.ResearchId == id)
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => EF.Functions.Collate(m.Id, "C"))
            .Take(ResearchLimits.MaxListedMessages)
            .ToListAsync(ct);
        rows.Reverse();
        return [.. rows.Select(ToMessage)];
    }

    public async Task<IReadOnlyList<ResearchMessage>> ListRecentMessagesAsync(KnowledgeOwner owner, int count, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var rows = await db.ResearchMessages.AsNoTracking()
            .Where(m => db.Researches.Any(r => r.Id == m.ResearchId && r.OwnerProvider == owner.Provider && r.OwnerUserId == owner.UserId))
            .OrderByDescending(m => m.CreatedAt).ThenBy(m => EF.Functions.Collate(m.Id, "C"))
            .Take(count)
            .ToListAsync(ct);
        return [.. rows.Select(ToMessage)];
    }

    public async Task<ResearchMessage?> GetMessageForWorkerAsync(string messageId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var row = await db.ResearchMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == messageId, ct);
        return row is null ? null : ToMessage(row);
    }

    public async Task<IReadOnlyList<string>> ListOpenMessagesAsync(DateTimeOffset createdBefore, CancellationToken ct)
    {
        var before = createdBefore.ToUniversalTime();
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.ResearchMessages
            .Where(m => m.Status != AskStatus.Answered && m.Status != AskStatus.Failed && m.CreatedAt < before)
            .Select(m => m.Id).ToListAsync(ct);
    }

    public async Task<bool> SetMessageStatusAsync(string messageId, string status, string? error, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await Open(db, messageId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, status).SetProperty(m => m.Error, error), ct) == 1;
    }

    public async Task<bool> CompleteMessageAsync(string messageId, string answer, IReadOnlyList<string> citations, bool answered, string kind,
        CancellationToken ct)
    {
        var cited = JsonSerializer.Serialize(citations);
        bool? held = answered;
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await Open(db, messageId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, AskStatus.Answered)
                .SetProperty(m => m.Answer, answer)
                .SetProperty(m => m.Citations, cited)
                .SetProperty(m => m.Answered, held)
                .SetProperty(m => m.Kind, kind)
                .SetProperty(m => m.Error, (string?)null), ct) == 1;
    }

    public Task<ResearchFinding?> KeepAsync(KnowledgeOwner owner, string id, string messageId, CancellationToken ct) =>
        LockedAsync<ResearchFinding?>(id, async (db, row) =>
        {
            if (!Owns(owner, row)
                || await db.ResearchMessages.SingleOrDefaultAsync(m => m.Id == messageId && m.ResearchId == id, ct) is not
                    { Status: AskStatus.Answered, Answered: true } message)
            {
                return null;
            }

            if (message.KeptFindingId is { } kept)
            {
                return await db.ResearchFindings.SingleOrDefaultAsync(f => f.Id == kept, ct) is { } existing ? ToFinding(existing) : null;
            }

            var finding = Finding(id, message.Answer!, message.Citations, message.Kind!, ResearchOrigin.Chat, await NextFindingPositionAsync(db, id, ct), Now());
            db.ResearchFindings.Add(finding);
            message.KeptFindingId = finding.Id;
            return ToFinding(finding);
        }, null, ct);

    public Task<int> AddSuggestionsAsync(string researchId, IReadOnlyList<ResearchSuggestion> found, int maxPerWeek, CancellationToken ct) =>
        LockedAsync(researchId, async (db, row) =>
        {
            if (row.Stopped || !row.Web)
            {
                return 0;
            }

            var now = Now();
            var since = now - ResearchLimits.SuggestionWindow;
            var recent = await db.ResearchSuggestions.CountAsync(s => s.ResearchId == researchId && s.FoundAt > since, ct);
            var addresses = (await db.ResearchSuggestions.Where(s => s.ResearchId == researchId).Select(s => s.Url).ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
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

                db.ResearchSuggestions.Add(new ResearchSuggestionRow
                {
                    Id = NewId(),
                    ResearchId = researchId,
                    Title = one.Title,
                    Url = url,
                    Place = one.Place,
                    Reason = one.Reason,
                    State = SuggestionState.Waiting,
                    FoundAt = now,
                });
                stored++;
            }

            if (stored > 0)
            {
                row.Changes++;
            }

            return stored;
        }, 0, ct);

    public async Task<IReadOnlyList<ResearchSuggestion>?> ListSuggestionsAsync(KnowledgeOwner owner, string researchId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (!await Owned(db, owner, researchId).AnyAsync(ct))
        {
            return null;
        }

        var rows = await db.ResearchSuggestions.AsNoTracking().Where(s => s.ResearchId == researchId)
            .OrderBy(s => s.FoundAt).ThenBy(s => EF.Functions.Collate(s.Id, "C"))
            .ToListAsync(ct);
        return [.. rows.Select(ToSuggestion)];
    }

    public Task<ResearchSuggestion?> DecideAsync(KnowledgeOwner owner, string researchId, string suggestionId, string state, string? itemId,
        CancellationToken ct) =>
        LockedAsync<ResearchSuggestion?>(researchId, async (db, row) =>
        {
            if (!Owns(owner, row)
                || await db.ResearchSuggestions.SingleOrDefaultAsync(s => s.Id == suggestionId && s.ResearchId == researchId, ct) is not { } suggestion)
            {
                return null;
            }

            if (suggestion.State == SuggestionState.Waiting)
            {
                (suggestion.State, suggestion.ItemId) = (state, state == SuggestionState.Kept ? itemId : null);
                row.Changes++;
            }

            return ToSuggestion(suggestion);
        }, null, ct);

    public Task<LookStart> BeginLookAsync(KnowledgeOwner owner, string researchId, string questionId, int maxPerDay, CancellationToken ct) =>
        LockedAsync(researchId, async (db, row) =>
        {
            if (!Owns(owner, row)
                || await db.ResearchQuestions.SingleOrDefaultAsync(q => q.Id == questionId && q.ResearchId == researchId, ct) is not { } question)
            {
                return LookStart.Unknown;
            }

            if (question.State == QuestionState.Looking)
            {
                return LookStart.AlreadyLooking;
            }

            // The limit counts over all research of the owner, so the lock of one research is not enough.
            var key = $"research-look/{owner.Provider}/{owner.UserId}";
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
            var now = Now();
            var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var tomorrow = today.AddDays(1);
            if (await db.ResearchLooks.CountAsync(l => l.OwnerProvider == owner.Provider && l.OwnerUserId == owner.UserId
                    && l.LookedAt >= today && l.LookedAt < tomorrow, ct) >= maxPerDay)
            {
                return LookStart.LimitReached;
            }

            db.ResearchLooks.Add(new ResearchLookRow { Id = NewId(), OwnerProvider = owner.Provider, OwnerUserId = owner.UserId, LookedAt = now });
            question.State = QuestionState.Looking;
            row.Changes++;
            return LookStart.Started;
        }, LookStart.Unknown, ct);

    public async Task<ResearchLookQuestion?> GetQuestionForWorkerAsync(string questionId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var row = await db.ResearchQuestions.AsNoTracking().SingleOrDefaultAsync(q => q.Id == questionId, ct);
        return row is null ? null : new ResearchLookQuestion(row.ResearchId, ToQuestion(row));
    }

    public async Task EndLookAsync(string questionId, CancellationToken ct)
    {
        if (await GetQuestionForWorkerAsync(questionId, ct) is not { } found)
        {
            return;
        }

        await LockedAsync(found.ResearchId, async (db, row) =>
        {
            await EndLooksAsync(db, row, db.ResearchQuestions.Where(q => q.Id == questionId), ct);
            return true;
        }, false, ct);
    }

    public async Task<IReadOnlyList<string>> ListLookingQuestionsAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.ResearchQuestions.Where(q => q.State == QuestionState.Looking).Select(q => q.Id).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<string>> DueForLookAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        var until = now.ToUniversalTime();
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Researches.Where(r => !r.Stopped && r.Web && r.NextLookAt <= until)
            .OrderBy(r => r.NextLookAt).ThenBy(r => EF.Functions.Collate(r.Id, "C"))
            .Take(limit)
            .Select(r => r.Id)
            .ToListAsync(ct);
    }

    public Task ScheduleLookAsync(string researchId, DateTimeOffset at, CancellationToken ct) =>
        LockedAsync(researchId, (_, row) =>
        {
            if (!row.Stopped && row.Web)
            {
                row.NextLookAt = SquirrelDbContext.ToTimestamp(CaptureValidator.FormatTimestamp(at));
            }

            return Task.FromResult(true);
        }, false, ct);

    private static async Task EndLooksAsync(SquirrelDbContext db, ResearchRow row, IQueryable<ResearchQuestionRow> questions, CancellationToken ct)
    {
        var looking = await questions.Where(q => q.State == QuestionState.Looking).ToListAsync(ct);
        looking.ForEach(q => q.State = QuestionState.Open);
        if (looking.Count > 0)
        {
            row.Changes++;
        }
    }

    /// <summary>Runs <paramref name="change"/> on the locked row of the research and commits it; <paramref name="unknown"/> when there is none.</summary>
    private async Task<T> LockedAsync<T>(string id, Func<SquirrelDbContext, ResearchRow, Task<T>> change, T unknown, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = (await db.Researches.FromSql($"SELECT * FROM researches WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault();
        if (row is null)
        {
            return unknown;
        }

        var result = await change(db, row);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private static IQueryable<ResearchRow> Owned(SquirrelDbContext db, KnowledgeOwner owner, string id) =>
        db.Researches.Where(r => r.Id == id && r.OwnerProvider == owner.Provider && r.OwnerUserId == owner.UserId);

    private static bool Owns(KnowledgeOwner owner, ResearchRow row) => row.OwnerProvider == owner.Provider && row.OwnerUserId == owner.UserId;

    private static bool Writable(ResearchRow row, int? run) => !row.Stopped && (run is null || run == row.Run);

    private static void Requeue(ResearchRow row) =>
        (row.RunQueued, row.RunAgain, row.Status, row.Error) = (true, false, ResearchStatus.Pending, null);

    // The message while it is not final. The condition is part of the update, so two workers cannot race past it.
    private static IQueryable<ResearchMessageRow> Open(SquirrelDbContext db, string messageId) =>
        db.ResearchMessages.Where(m => m.Id == messageId && m.Status != AskStatus.Answered && m.Status != AskStatus.Failed);

    private static async Task<int> NextFindingPositionAsync(SquirrelDbContext db, string researchId, CancellationToken ct) =>
        (await db.ResearchFindings.Where(f => f.ResearchId == researchId).MaxAsync(f => (int?)f.Position, ct) ?? -1) + 1;

    private static async Task<int> NextQuestionPositionAsync(SquirrelDbContext db, string researchId, CancellationToken ct) =>
        (await db.ResearchQuestions.Where(q => q.ResearchId == researchId).MaxAsync(q => (int?)q.Position, ct) ?? -1) + 1;

    private static ResearchFindingRow Finding(string researchId, string text, string citations, string kind, string origin, int position, DateTimeOffset now,
        string? why = null) =>
        new() { Id = NewId(), ResearchId = researchId, Text = text, Why = why, Citations = citations, Kind = kind, Origin = origin, Position = position, CreatedAt = now };

    private static ResearchQuestionRow Question(string researchId, string text, string origin, int position, DateTimeOffset now) =>
        new() { Id = NewId(), ResearchId = researchId, Text = text, Origin = origin, State = QuestionState.Open, Position = position, CreatedAt = now };

    private static string NewId() => Guid.NewGuid().ToString();

    // Millisecond precision, like the contract format.
    private DateTimeOffset Now() => SquirrelDbContext.ToTimestamp(CaptureValidator.FormatTimestamp(time.GetUtcNow()));

    private static string[] Ids(string citations) => JsonSerializer.Deserialize<string[]>(citations)!;

    private static Research ToResearch(ResearchRow row) => new(
        row.Id,
        new KnowledgeOwner(row.OwnerProvider, row.OwnerUserId),
        row.TopicId,
        row.Question,
        row.Status,
        row.Stopped,
        row.Answer,
        Ids(row.Citations),
        CaptureValidator.FormatTimestamp(row.CreatedAt),
        row.UpdatedAt is { } updatedAt ? CaptureValidator.FormatTimestamp(updatedAt) : null,
        row.Error,
        row.Web,
        row.NextLookAt is { } nextLookAt ? CaptureValidator.FormatTimestamp(nextLookAt) : null,
        row.Changes);

    private static ResearchQuestion ToQuestion(ResearchQuestionRow row) => new(row.Id, row.Text, row.Origin, row.State);

    private static ResearchSuggestion ToSuggestion(ResearchSuggestionRow row) =>
        new(row.Id, row.Title, row.Url, row.Place, row.Reason, row.State, CaptureValidator.FormatTimestamp(row.FoundAt), row.ItemId);

    private static ResearchFinding ToFinding(ResearchFindingRow row) => new(row.Id, row.Text, Ids(row.Citations), row.Kind, row.Origin, row.Why);

    private static ResearchMessage ToMessage(ResearchMessageRow row) => new(
        row.Id,
        row.ResearchId,
        row.Question,
        row.Status,
        row.Answer,
        Ids(row.Citations),
        row.Answered,
        row.KeptFindingId,
        CaptureValidator.FormatTimestamp(row.CreatedAt),
        row.Error);
}
