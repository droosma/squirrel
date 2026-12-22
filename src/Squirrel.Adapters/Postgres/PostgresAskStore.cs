using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>AskStore adapter: the asks table (D108).</summary>
public sealed class PostgresAskStore(IDbContextFactory<SquirrelDbContext> contexts, TimeProvider time) : IAskStore
{
    public async Task<Ask> CreateAsync(ItemOwner owner, string question, CancellationToken ct)
    {
        var row = new AskRow
        {
            Id = Guid.NewGuid().ToString(),
            OwnerProvider = owner.Provider,
            OwnerUserId = owner.UserId,
            Question = question,
            Status = AskStatus.Pending,
            Citations = "[]",
            CreatedAt = Now(),
        };
        await using var db = await contexts.CreateDbContextAsync(ct);
        db.Asks.Add(row);
        await db.SaveChangesAsync(ct);
        return ToAsk(row);
    }

    public async Task<Ask?> GetAsync(ItemOwner owner, string id, CancellationToken ct) =>
        await GetForWorkerAsync(id, ct) is { } ask && ask.Owner == owner ? ask : null;

    public async Task<Ask?> GetForWorkerAsync(string id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var row = await db.Asks.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        return row is null ? null : ToAsk(row);
    }

    public async Task<AskPage> ListAsync(ItemOwner owner, string? continuationToken, int pageSize, CancellationToken ct)
    {
        var after = continuationToken is null ? null : KeysetToken.DecodeAsks(continuationToken);
        await using var db = await contexts.CreateDbContextAsync(ct);
        var asks = db.Asks.AsNoTracking().Where(a => a.OwnerProvider == owner.Provider && a.OwnerUserId == owner.UserId);

        // Ids compare and sort in the "C" collation: the contract orders ties by ordinal id.
        if (after is not null)
        {
            var (at, id) = (after.CapturedAt, after.Id);
            asks = asks.Where(a => a.CreatedAt < at || (a.CreatedAt == at && string.Compare(EF.Functions.Collate(a.Id, "C"), id) > 0));
        }

        var rows = await asks.OrderByDescending(a => a.CreatedAt).ThenBy(a => EF.Functions.Collate(a.Id, "C")).Take(pageSize + 1).ToListAsync(ct);
        var page = rows.Take(pageSize).Select(ToAsk).ToList();
        return new AskPage(page, rows.Count > pageSize ? KeysetToken.EncodeAsks(page[^1].CreatedAt, page[^1].Id) : null);
    }

    public async Task<bool> SetStatusAsync(string id, string status, string? error, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await Open(db, id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, status).SetProperty(a => a.Error, error), ct) == 1;
    }

    public async Task<bool> CompleteAsync(string id, string answer, IReadOnlyList<string> citations, string evidenceJson, CancellationToken ct)
    {
        var cited = JsonSerializer.Serialize(citations);
        DateTimeOffset? now = Now();
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await Open(db, id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Status, AskStatus.Answered)
                .SetProperty(a => a.Answer, answer)
                .SetProperty(a => a.Citations, cited)
                .SetProperty(a => a.Evidence, evidenceJson)
                .SetProperty(a => a.AnsweredAt, now)
                .SetProperty(a => a.Error, (string?)null), ct) == 1;
    }

    // The ask while it is not final: answered and failed never change. The condition is part of the update, so two workers cannot race past it.
    private static IQueryable<AskRow> Open(SquirrelDbContext db, string id) =>
        db.Asks.Where(a => a.Id == id && a.Status != AskStatus.Answered && a.Status != AskStatus.Failed);

    // Millisecond precision, like the contract format, so a continuation token names the stored instant exactly.
    private DateTimeOffset Now() => SquirrelDbContext.ToTimestamp(CaptureValidator.FormatTimestamp(time.GetUtcNow()));

    private static Ask ToAsk(AskRow row) => new(
        row.Id,
        new ItemOwner(row.OwnerProvider, row.OwnerUserId),
        row.Question,
        row.Status,
        row.Answer,
        JsonSerializer.Deserialize<string[]>(row.Citations)!,
        row.Evidence,
        CaptureValidator.FormatTimestamp(row.CreatedAt),
        row.AnsweredAt is { } answeredAt ? CaptureValidator.FormatTimestamp(answeredAt) : null,
        row.Error);
}
