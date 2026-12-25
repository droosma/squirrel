using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>
/// ResearchStore adapter: researches, research_findings, research_questions and research_messages (D809).
/// Each change of a research locks its row first, so the run state and the positions of its rows have one writer at a time.
/// </summary>
public sealed class PostgresResearchStore(IDbContextFactory<SquirrelDbContext> contexts, TimeProvider time) : IResearchStore
{
    public async Task<Research?> StartAsync(KnowledgeOwner owner, string topicId, string question, CancellationToken ct)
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

    public Task<Research?> ChangeAsync(KnowledgeOwner owner, string id, string? question, bool? stopped, CancellationToken ct) =>
        LockedAsync<Research?>(id, (_, row) =>
        {
            if (!Owns(owner, row))
            {
                return Task.FromResult<Research?>(null);
            }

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

            return Task.FromResult<Research?>(ToResearch(row));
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
            db.ResearchFindings.AddRange(result.Findings.Select(f => Finding(id, f.Text, JsonSerializer.Serialize(f.Citations), f.Kind, ResearchOrigin.Model, finding++, now)));

            var answered = result.AnsweredQuestions.ToArray();
            await db.ResearchQuestions.Where(q => q.ResearchId == id && (q.Origin != ResearchOrigin.User || answered.Contains(q.Text))).ExecuteDeleteAsync(ct);
            var question = await NextQuestionPositionAsync(db, id, ct);
            db.ResearchQuestions.AddRange(result.OpenQuestions.Select(text => Question(id, text, ResearchOrigin.Model, question++, now)));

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
        return await db.Researches.Where(r => r.RunQueued && !r.Stopped).Select(r => r.Id).ToListAsync(ct);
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
            .Select(q => new ResearchQuestion(q.Id, q.Text, q.Origin))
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
            return new ResearchQuestion(question.Id, question.Text, question.Origin);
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

    private static ResearchFindingRow Finding(string researchId, string text, string citations, string kind, string origin, int position, DateTimeOffset now) =>
        new() { Id = NewId(), ResearchId = researchId, Text = text, Citations = citations, Kind = kind, Origin = origin, Position = position, CreatedAt = now };

    private static ResearchQuestionRow Question(string researchId, string text, string origin, int position, DateTimeOffset now) =>
        new() { Id = NewId(), ResearchId = researchId, Text = text, Origin = origin, Position = position, CreatedAt = now };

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
        row.Error);

    private static ResearchFinding ToFinding(ResearchFindingRow row) => new(row.Id, row.Text, Ids(row.Citations), row.Kind, row.Origin);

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
