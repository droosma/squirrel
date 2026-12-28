using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>UserDataStore adapter (D116): one transaction over every table with rows of a user.</summary>
public sealed class PostgresUserDataStore(IDbContextFactory<SquirrelDbContext> factory) : IUserDataStore
{
    public async Task DeleteAllAsync(ItemOwner owner, CancellationToken ct)
    {
        var (provider, userId) = owner;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var captures = db.Captures.Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId);
        var asks = db.Asks.Where(a => a.OwnerProvider == provider && a.OwnerUserId == userId);
        var runs = db.DigestRuns.Where(r => r.Provider == provider && r.UserId == userId);
        var researches = db.Researches.Where(r => r.OwnerProvider == provider && r.OwnerUserId == userId);
        var messages = db.ResearchMessages.Where(m => researches.Any(r => r.Id == m.ResearchId));
        var questions = db.ResearchQuestions.Where(q => researches.Any(r => r.Id == q.ResearchId));

        // Lock the captures before anything else: this waits for the holds of PostgresKnowledgeStore.HoldItemAsync, so the
        // statements below see what was written under them. A later hold waits for the commit and finds no item.
        await db.Database.ExecuteSqlAsync($"SELECT id FROM captures WHERE owner_provider = {provider} AND owner_user_id = {userId} FOR UPDATE", ct);

        await db.Database.ExecuteSqlAsync($"""SELECT id FROM learnings WHERE owner_provider = {provider} AND owner_user_id = {userId} ORDER BY id COLLATE "C" FOR UPDATE""", ct);

        var vaultJobId = JobKinds.VaultSyncItemId(owner);

        // The jobs first: they name their item, ask, research, message or digest run, and the queue has no owner column.
        await db.QueueJobs.Where(j =>
                (j.Kind == null && captures.Any(c => c.Id == j.ItemId))
                || (j.Kind == JobKinds.Ask && asks.Any(a => a.Id == j.ItemId))
                || (j.Kind == JobKinds.TopicDigest && runs.Any(r => r.Id == j.ItemId))
                || (j.Kind == JobKinds.ResearchRun && researches.Any(r => r.Id == j.ItemId))
                || (j.Kind == JobKinds.ResearchChat && messages.Any(m => m.Id == j.ItemId))
                || (j.Kind == JobKinds.ResearchLook && (researches.Any(r => r.Id == j.ItemId) || questions.Any(q => q.Id == j.ItemId)))
                || (j.Kind == JobKinds.VaultSync && j.ItemId == vaultJobId))
            .ExecuteDeleteAsync(ct);

        await db.Learnings.Where(l => l.OwnerProvider == provider && l.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        // Claims before entities: a claim refers to its subject. Aliases go with their entity.
        await db.Links.Where(l => l.Provider == provider && l.UserId == userId).ExecuteDeleteAsync(ct);
        await db.Claims.Where(c => c.Provider == provider && c.UserId == userId).ExecuteDeleteAsync(ct);
        await db.Entities.Where(e => e.Provider == provider && e.UserId == userId).ExecuteDeleteAsync(ct);
        // Findings, questions, messages and suggestions go with their research (foreign keys).
        await researches.ExecuteDeleteAsync(ct);
        // After the research: this waits for a "Look" that holds a research row, so its row is seen.
        await db.ResearchLooks.Where(l => l.OwnerProvider == provider && l.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        await db.Topics.Where(t => t.Provider == provider && t.UserId == userId).ExecuteDeleteAsync(ct);
        await runs.ExecuteDeleteAsync(ct);
        await db.ReadingQueue.Where(q => q.OwnerProvider == provider && q.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        await asks.ExecuteDeleteAsync(ct);
        await db.AccessTokens.Where(t => t.Provider == provider && t.UserId == userId).ExecuteDeleteAsync(ct);
        // The connection before the notes: its row lock waits for a change of the notes (PostgresVaultStore.ChangeNotesAsync).
        await db.OneDriveConnections.Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        await db.VaultNotes.Where(n => n.OwnerProvider == provider && n.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        // Contents and steps go with their capture (foreign keys).
        await captures.ExecuteDeleteAsync(ct);

        await transaction.CommitAsync(ct);
    }
}
