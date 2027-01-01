using System.Text.Json;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>
/// The Postgres schema (EF Core migrations, D30). Tables: captures (one row per item, the old steps jsonb column is dropped, #23),
/// queue_jobs (the lease queue, D29), capture_contents (artifacts of an item, D45, D51), capture_steps (step history, D51),
/// worker_heartbeats (D37), access_tokens (D68), the knowledge tables topics, entities, entity_aliases, claims and links (D80), reading_queue (D104), asks (D108), researches with research_findings, research_questions and research_messages (D809), research_suggestions and research_looks (D824), learnings with learning_sources and learning_pairs (D928), item_extracts (the entries of the extract kinds), onedrive_connections and vault_notes (vault sync), users (D113), user_logins (D1030), instance_settings with instance_settings_version (D118), setup_state (D124) and data_protection_keys (cookie keys, D26). Change it only by expand/contract (CLAUDE.md).
/// The recall search columns (D102): captures, capture_contents, claims, entities, entity_aliases, topics and learnings carry a
/// generated <c>search</c> tsvector column with a GIN index (migration RecallSearch). The columns are not mapped
/// here; the recall adapter reads and writes them with raw SQL, so the previous release never sees them.
/// </summary>
public sealed class SquirrelDbContext(DbContextOptions<SquirrelDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<CaptureItem> Captures => Set<CaptureItem>();

    public DbSet<QueueJobRow> QueueJobs => Set<QueueJobRow>();

    public DbSet<CaptureContentRow> CaptureContents => Set<CaptureContentRow>();

    public DbSet<CaptureStepRow> CaptureSteps => Set<CaptureStepRow>();

    public DbSet<WorkerHeartbeatRow> WorkerHeartbeats => Set<WorkerHeartbeatRow>();

    public DbSet<AccessToken> AccessTokens => Set<AccessToken>();

    public DbSet<AppUser> Users => Set<AppUser>();

    public DbSet<UserLoginRow> UserLogins => Set<UserLoginRow>();

    public DbSet<InstanceSettingRow> InstanceSettings => Set<InstanceSettingRow>();

    public DbSet<SettingsVersionRow> SettingsVersions => Set<SettingsVersionRow>();

    public DbSet<SetupStateRow> SetupStates => Set<SetupStateRow>();

    public DbSet<TopicRow> Topics => Set<TopicRow>();

    public DbSet<EntityRow> Entities => Set<EntityRow>();

    public DbSet<EntityAliasRow> EntityAliases => Set<EntityAliasRow>();

    public DbSet<ClaimRow> Claims => Set<ClaimRow>();

    public DbSet<LinkRow> Links => Set<LinkRow>();

    public DbSet<DigestRunRow> DigestRuns => Set<DigestRunRow>();

    public DbSet<ReadingQueueRow> ReadingQueue => Set<ReadingQueueRow>();

    public DbSet<AskRow> Asks => Set<AskRow>();

    public DbSet<ResearchRow> Researches => Set<ResearchRow>();

    public DbSet<ResearchFindingRow> ResearchFindings => Set<ResearchFindingRow>();

    public DbSet<ResearchQuestionRow> ResearchQuestions => Set<ResearchQuestionRow>();

    public DbSet<ResearchMessageRow> ResearchMessages => Set<ResearchMessageRow>();

    public DbSet<ResearchSuggestionRow> ResearchSuggestions => Set<ResearchSuggestionRow>();

    public DbSet<ResearchLookRow> ResearchLooks => Set<ResearchLookRow>();

    public DbSet<LearningRow> Learnings => Set<LearningRow>();

    public DbSet<LearningSourceRow> LearningSources => Set<LearningSourceRow>();

    public DbSet<LearningPairRow> LearningPairs => Set<LearningPairRow>();

    public DbSet<ItemExtractRow> ItemExtracts => Set<ItemExtractRow>();

    public DbSet<OneDriveConnectionRow> OneDriveConnections => Set<OneDriveConnectionRow>();

    public DbSet<VaultNoteRow> VaultNotes => Set<VaultNoteRow>();

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    /// <summary>Npgsql with snake_case names. Both hosts and the design-time factory use this.</summary>
    public static void Configure(DbContextOptionsBuilder builder, string connectionString) =>
        builder.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Replace<ForeignKeyIndexConvention>(services =>
            new ContractForeignKeyIndexConvention(services.GetRequiredService<ProviderConventionSetBuilderDependencies>()));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CaptureItem>(capture =>
        {
            // Stored as timestamptz; read back in the contract's fixed-width UTC form.
            capture.Ignore(c => c.Problem); // read-time field (D65), not stored
            capture.Ignore(c => c.Tools); // read-time fields (contract v17), not stored
            capture.Ignore(c => c.Things); // read-time fields (contract v32), not stored
            capture.Ignore(c => c.Thing);
            capture.Ignore(c => c.FoundVia);
            capture.Ignore(c => c.Related);
            capture.Ignore(c => c.Learnings); // read-time fields (contract v23), not stored
            capture.Ignore(c => c.KnownLearnings);
            capture.Ignore(c => c.Extracts); // read-time field (contract v27), not stored
            capture.Ignore(c => c.Creator);
            capture.Ignore(c => c.Topics); // read-time field (contract v43), not stored
            capture.Ignore(c => c.HasText); // read-time field (contract v42), not stored
            capture.Property(c => c.CapturedAt).HasConversion(v => ToTimestamp(v), v => CaptureValidator.FormatTimestamp(v));
            capture.Property(c => c.ReceivedAt).HasConversion(v => ToTimestamp(v), v => CaptureValidator.FormatTimestamp(v));
            // v2 columns (expand only): rows of the previous release get tags '{}' by default and updated_at null.
            // A null updated_at reads as received_at (CaptureItem.WithV2Defaults).
            capture.PrimitiveCollection(c => c.Tags).HasDefaultValueSql("'{}'");
            capture.Property(c => c.ArchivedAt).HasConversion(v => ToTimestamp(v!), v => CaptureValidator.FormatTimestamp(v));
            capture.Property(c => c.UpdatedAt).IsRequired(false).HasConversion(v => ToTimestamp(v), v => CaptureValidator.FormatTimestamp(v));
            // Steps live in capture_steps (D51); the item's Steps list is filled at read time. The old captures.steps column is dropped (#23 step 4b).
            capture.Ignore(c => c.Steps);
            // v8 owner columns (D97, expand only): null for every row of the previous release, until the owner-backfill job fills them (D98).
            capture.Ignore(c => c.Owner); // the computed view of the two columns below
            capture.Property(c => c.OwnerProvider).HasColumnName("owner_provider");
            capture.Property(c => c.OwnerUserId).HasColumnName("owner_user_id");
            // v3 column (expand only): null for every row of the previous release.
            capture.Property(c => c.Links).HasColumnType("jsonb").HasConversion(
                v => v == null ? null : JsonSerializer.Serialize(v, SquirrelJson.Options),
                v => v == null ? null : JsonSerializer.Deserialize<List<ItemLink>>(v, SquirrelJson.Options),
                new ValueComparer<IReadOnlyList<ItemLink>?>(
                    (a, b) => JsonSerializer.Serialize(a, SquirrelJson.Options) == JsonSerializer.Serialize(b, SquirrelJson.Options),
                    v => JsonSerializer.Serialize(v, SquirrelJson.Options).GetHashCode(StringComparison.Ordinal)));
            // v3 column (expand only): null for every row of the previous release.
            capture.Property(c => c.Progress).HasColumnType("jsonb").HasConversion(
                v => v == null ? null : JsonSerializer.Serialize(v, SquirrelJson.Options),
                v => v == null ? null : JsonSerializer.Deserialize<RunProgress>(v, SquirrelJson.Options));
            // The owner filter (D97): the caller's items, newest first.
            capture.HasIndex(c => new { c.OwnerProvider, c.OwnerUserId, c.CapturedAt }).IsDescending(false, false, true);
            // The list query: newest first, optionally filtered on one or both columns (keyset on captured_at, id).
            capture.HasIndex(c => new { c.CapturedAt, c.Id });
            capture.HasIndex(c => new { c.Status, c.CapturedAt, c.Id });
            capture.HasIndex(c => new { c.SourceType, c.CapturedAt, c.Id });
            // The tag filter: @tags <@ tags (GIN).
            capture.HasIndex(c => c.Tags).HasMethod("gin");
        });

        modelBuilder.Entity<QueueJobRow>(job =>
        {
            job.Property(j => j.Id).UseIdentityAlwaysColumn();
            job.Property(j => j.VisibleAt).HasDefaultValueSql("now()");
            job.Property(j => j.EnqueuedAt).HasDefaultValueSql("now()");
            // The claim query: the next visible job that is not poisoned.
            job.HasIndex(j => new { j.VisibleAt, j.Id }).HasFilter("poisoned_at IS NULL");
        });

        // Large text of an item. The foreign key deletes it with the item and refuses text for an item that does not exist.
        modelBuilder.Entity<CaptureContentRow>(row =>
        {
            row.HasKey(c => new { c.ItemId, c.Name });
            row.HasOne<CaptureItem>().WithMany().HasForeignKey(c => c.ItemId).OnDelete(DeleteBehavior.Cascade);
        });

        // One row per worker name (D37, BUG-8).
        modelBuilder.Entity<WorkerHeartbeatRow>(row => row.HasKey(h => h.Worker));

        // Personal access tokens (D68): only the SHA-256 hash is stored. The list query filters on (provider, user_id).
        modelBuilder.Entity<AccessToken>(row =>
        {
            row.ToTable("access_tokens");
            row.HasKey(t => t.Id);
            row.HasIndex(t => t.Hash).IsUnique();
            row.HasIndex(t => new { t.Provider, t.UserId, t.CreatedAt });
        });

        // The users (D113): role and status are lower-case text.
        modelBuilder.Entity<AppUser>(row =>
        {
            row.ToTable("users");
            row.HasKey(u => new { u.Provider, u.UserId });
            row.Property(u => u.Role).HasConversion(v => PostgresUserStore.Text(v), v => Enum.Parse<UserRole>(v, true));
            row.Property(u => u.Status).HasConversion(v => PostgresUserStore.Text(v), v => Enum.Parse<UserStatus>(v, true));
        });

        // The logins (D1030). No foreign key to users: a previous release deletes a user and keeps its logins.
        modelBuilder.Entity<UserLoginRow>(row =>
        {
            row.ToTable("user_logins");
            row.HasKey(l => new { l.Provider, l.LoginId });
            row.HasIndex(l => new { l.UserProvider, l.UserId, l.Provider }).IsUnique().HasFilter("removed_at IS NULL");
        });

        // The stored settings (D118): the data is encrypted before it gets here (D119). The version is one row with id 1.
        modelBuilder.Entity<InstanceSettingRow>(row =>
        {
            row.ToTable("instance_settings");
            row.HasKey(s => s.Name);
            row.Property(s => s.Last4).HasColumnName("last4");
        });
        modelBuilder.Entity<SettingsVersionRow>(row =>
        {
            row.ToTable("instance_settings_version");
            row.Property(v => v.Id).ValueGeneratedNever();
        });

        // The setup state (D124): one row with id 1. The key itself is never stored.
        modelBuilder.Entity<SetupStateRow>(row =>
        {
            row.ToTable("setup_state", t => t.HasCheckConstraint("ck_setup_state_one_row", "id = 1"));
            row.Property(s => s.Id).ValueGeneratedNever();
        });

        // The step history (D51): one row per result, never updated. Deleted with the item.
        modelBuilder.Entity<CaptureStepRow>(row =>
        {
            row.Property(s => s.Id).UseIdentityAlwaysColumn();
            row.Property(s => s.Result).HasColumnType("json"); // json keeps the handler output as written (jsonb reorders keys)
            row.HasIndex(s => new { s.ItemId, s.Id });
            row.HasOne<CaptureItem>().WithMany().HasForeignKey(s => s.ItemId).OnDelete(DeleteBehavior.Cascade);
        });

        // The reading queue (D104): one entry per owner and item, deleted with the item.
        modelBuilder.Entity<ReadingQueueRow>(row =>
        {
            row.ToTable("reading_queue");
            row.HasKey(q => new { q.OwnerProvider, q.OwnerUserId, q.ItemId });
            row.HasOne<CaptureItem>().WithMany().HasForeignKey(q => q.ItemId).OnDelete(DeleteBehavior.Cascade);
            row.HasIndex(q => new { q.OwnerProvider, q.OwnerUserId, q.DoneAt, q.QueuedAt }).IsDescending(false, false, false, true);
        });

        // The asks (D108). No foreign key to captures: an ask outlives the items it cites.
        modelBuilder.Entity<AskRow>(row =>
        {
            row.ToTable("asks");
            row.HasKey(a => a.Id);
            row.Property(a => a.Citations).HasColumnType("jsonb");
            row.Property(a => a.Evidence).HasColumnType("jsonb");
            row.HasIndex(a => new { a.OwnerProvider, a.OwnerUserId, a.CreatedAt }).IsDescending(false, false, true);
        });

        // Research (D809). A topic has at most one running research; research goes with its topic and the rest with its research.
        // Citations are item ids without a foreign key: they outlive the items.
        modelBuilder.Entity<ResearchRow>(row =>
        {
            row.ToTable("researches");
            row.HasKey(r => r.Id);
            row.Property(r => r.Citations).HasColumnType("jsonb");
            row.Property(r => r.Run).HasDefaultValue(0);
            row.Property(r => r.Web).HasDefaultValue(false);
            row.Property(r => r.Changes).HasDefaultValue(0);
            row.HasOne<TopicRow>().WithMany().HasForeignKey(r => r.TopicId).OnDelete(DeleteBehavior.Cascade);
            row.HasIndex(r => r.TopicId).IsUnique().HasFilter("NOT stopped");
            row.HasIndex(r => new { r.OwnerProvider, r.OwnerUserId, r.CreatedAt }).IsDescending(false, false, true);
        });
        modelBuilder.Entity<ResearchFindingRow>(row =>
        {
            row.ToTable("research_findings");
            row.HasKey(f => f.Id);
            row.Property(f => f.Citations).HasColumnType("jsonb");
            row.HasOne<ResearchRow>().WithMany().HasForeignKey(f => f.ResearchId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ResearchQuestionRow>(row =>
        {
            row.ToTable("research_questions");
            row.HasKey(q => q.Id);
            row.Property(q => q.State).HasDefaultValue("open");
            row.HasOne<ResearchRow>().WithMany().HasForeignKey(q => q.ResearchId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ResearchMessageRow>(row =>
        {
            row.ToTable("research_messages");
            row.HasKey(m => m.Id);
            row.Property(m => m.Citations).HasColumnType("jsonb");
            row.HasOne<ResearchRow>().WithMany().HasForeignKey(m => m.ResearchId).OnDelete(DeleteBehavior.Cascade);
            row.HasIndex(m => new { m.ResearchId, m.CreatedAt });
        });
        modelBuilder.Entity<ResearchSuggestionRow>(row =>
        {
            row.ToTable("research_suggestions");
            row.HasKey(s => s.Id);
            row.HasOne<ResearchRow>().WithMany().HasForeignKey(s => s.ResearchId).OnDelete(DeleteBehavior.Cascade);
            row.HasIndex(s => new { s.ResearchId, s.Url }).IsUnique();
        });
        modelBuilder.Entity<ResearchLookRow>(row =>
        {
            row.ToTable("research_looks");
            row.HasKey(l => l.Id);
            row.HasIndex(l => new { l.OwnerProvider, l.OwnerUserId, l.LookedAt });
        });

        modelBuilder.Entity<LearningRow>(row =>
        {
            row.ToTable("learnings");
            row.HasKey(l => l.Id);
            row.HasIndex(l => new { l.OwnerProvider, l.OwnerUserId });
        });
        modelBuilder.Entity<LearningSourceRow>(row =>
        {
            row.ToTable("learning_sources");
            row.HasKey(s => new { s.LearningId, s.ItemId });
            row.HasOne<LearningRow>().WithMany().HasForeignKey(s => s.LearningId).OnDelete(DeleteBehavior.Cascade);
            row.HasOne<CaptureItem>().WithMany().HasForeignKey(s => s.ItemId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<LearningPairRow>(row =>
        {
            row.ToTable("learning_pairs");
            row.HasKey(p => new { p.AId, p.BId });
            row.HasOne<LearningRow>().WithMany().HasForeignKey(p => p.AId).OnDelete(DeleteBehavior.Cascade);
            row.HasOne<LearningRow>().WithMany().HasForeignKey(p => p.BId).OnDelete(DeleteBehavior.Cascade);
            row.HasIndex(p => new { p.OwnerProvider, p.OwnerUserId });
            row.HasIndex(p => p.ReasonItemId);
        });

        modelBuilder.Entity<OneDriveConnectionRow>(row =>
        {
            row.ToTable("onedrive_connections");
            row.HasKey(c => new { c.OwnerProvider, c.OwnerUserId });
        });
        modelBuilder.Entity<VaultNoteRow>(row =>
        {
            row.ToTable("vault_notes");
            row.HasKey(n => new { n.OwnerProvider, n.OwnerUserId, n.AccountId, n.NodeType, n.NodeId });
            row.HasIndex(n => new { n.OwnerProvider, n.OwnerUserId, n.AccountId, n.NameKey }).IsUnique();
        });

        modelBuilder.Entity<ItemExtractRow>(row =>
        {
            row.ToTable("item_extracts");
            row.HasKey(e => new { e.ItemId, e.Kind, e.Position });
            row.Property(e => e.Text).HasMaxLength(ExtractEntry.MaxTextLength);
            row.Property(e => e.Detail).HasMaxLength(ExtractEntry.MaxDetailLength);
            row.Property(e => e.Quote).HasMaxLength(ExtractEntry.MaxQuoteLength);
            row.HasOne<CaptureItem>().WithMany().HasForeignKey(e => e.ItemId).OnDelete(DeleteBehavior.Cascade);
        });

        // The knowledge model (D80). New tables only. Names are matched on the lower-case key; prefix indexes use text_pattern_ops (no pg_trgm, D81).
        modelBuilder.Entity<TopicRow>(row =>
        {
            row.HasKey(t => t.Id);
            row.HasIndex(t => new { t.Provider, t.UserId, t.NameKey }).IsUnique();
            row.HasIndex(t => new { t.Provider, t.UserId, t.State });
        });

        // At most one open run per owner: the partial unique index makes a second request race lose (D93).
        modelBuilder.Entity<DigestRunRow>(row =>
        {
            row.ToTable("digest_runs");
            row.HasKey(r => r.Id);
            row.HasIndex(r => new { r.Provider, r.UserId }).IsUnique().HasFilter("status IN ('requested', 'running')");
        });

        modelBuilder.Entity<EntityRow>(row =>
        {
            row.HasKey(e => e.Id);
            row.HasIndex(e => new { e.Provider, e.UserId, e.Type, e.NameKey }).IsUnique();
            row.HasIndex(e => new { e.Provider, e.UserId, e.NameKey }).HasOperators("text_ops", "text_ops", "text_pattern_ops");
            row.HasOne<EntityRow>().WithMany().HasForeignKey(e => e.MergedInto);
        });

        modelBuilder.Entity<EntityAliasRow>(row =>
        {
            row.HasKey(a => new { a.EntityId, a.AliasKey });
            row.HasIndex(a => a.AliasKey).HasOperators("text_pattern_ops");
            row.HasOne<EntityRow>().WithMany().HasForeignKey(a => a.EntityId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ClaimRow>(row =>
        {
            row.HasKey(c => c.Id);
            row.HasIndex(c => new { c.Provider, c.UserId, c.ItemId });
            row.HasIndex(c => c.SubjectEntityId);
            row.HasOne<CaptureItem>().WithMany().HasForeignKey(c => c.ItemId).OnDelete(DeleteBehavior.Cascade);
            row.HasOne<EntityRow>().WithMany().HasForeignKey(c => c.SubjectEntityId);
        });

        modelBuilder.Entity<LinkRow>(row =>
        {
            row.Property(l => l.Id).UseIdentityAlwaysColumn();
            row.HasIndex(l => new { l.Provider, l.UserId, l.Kind, l.FromId, l.ToId }).IsUnique();
            row.HasIndex(l => new { l.Provider, l.UserId, l.FromType, l.FromId });
            row.HasIndex(l => new { l.Provider, l.UserId, l.ToType, l.ToId });
            row.HasIndex(l => l.SourceItemId);
            row.HasOne<CaptureItem>().WithMany().HasForeignKey(l => l.SourceItemId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    /// <summary>A contract timestamp as a timestamptz value (UTC).</summary>
    internal static DateTimeOffset ToTimestamp(string value) => CaptureValidator.ParseTimestamp(value)!.Value.ToUniversalTime();
}

/// <summary>
/// EF adds an index for every foreign key. The pipeline contract defines one index for reading_queue ("Reading queue"), so that table gets none for its foreign key.
/// </summary>
internal sealed class ContractForeignKeyIndexConvention(ProviderConventionSetBuilderDependencies dependencies) : ForeignKeyIndexConvention(dependencies)
{
    protected override IConventionIndex? CreateIndex(IReadOnlyList<IConventionProperty> properties, bool unique, IConventionEntityTypeBuilder entityTypeBuilder) =>
        entityTypeBuilder.Metadata.ClrType == typeof(ReadingQueueRow) ? null : base.CreateIndex(properties, unique, entityTypeBuilder);
}

/// <summary>One job of the Postgres queue. A job with PoisonedAt set is in the poison store.</summary>
public sealed class QueueJobRow
{
    public long Id { get; set; }

    public required string ItemId { get; set; }

    public required string Reason { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset VisibleAt { get; set; }

    public Guid? LeaseToken { get; set; }

    public DateTimeOffset EnqueuedAt { get; set; }

    public DateTimeOffset? PoisonedAt { get; set; }

    /// <summary>The step a reprocess starts at. Null means every step.</summary>
    public string? FromStep { get; set; }

    /// <summary>What the job does. Null means a pipeline run.</summary>
    public string? Kind { get; set; }

    /// <summary>The lane. Null means the default lane.</summary>
    public string? Lane { get; set; }
}

/// <summary>One large text of an item (ContentStore).</summary>
public sealed class CaptureContentRow
{
    public required string ItemId { get; set; }

    public required string Name { get; set; }

    public required string Text { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>The latest heartbeat of one worker.</summary>
public sealed class WorkerHeartbeatRow
{
    public required string Worker { get; set; }

    public DateTimeOffset BeatAt { get; set; }

    public string? MediaState { get; set; }

    public string? MediaReason { get; set; }

    public bool? ClaudeTokenSet { get; set; }

    public bool? MediaEnabledSet { get; set; }

    public bool? SpeechEndpointSet { get; set; }

    public bool? SpeechKeySet { get; set; }

    public int? BackfillLeft { get; set; }

    public string? BackfillWait { get; set; }

    public DateTimeOffset? BackfillWaitUntil { get; set; }
}

/// <summary>The connection of a user to OneDrive (VaultStore).</summary>
public sealed class OneDriveConnectionRow
{
    public required string OwnerProvider { get; set; }

    public required string OwnerUserId { get; set; }

    public required string AccountId { get; set; }

    public required string AccountName { get; set; }

    public required byte[] Token { get; set; }

    public DateTimeOffset SavedAt { get; set; }

    public string? Trouble { get; set; }

    public DateTimeOffset? RetryAfter { get; set; }

    public string? Folder { get; set; }

    public string? FolderItemId { get; set; }

    public DateTimeOffset? LastRunAt { get; set; }

    public int Waiting { get; set; }

    public string? FolderUrl { get; set; }

    public int? ProgressDone { get; set; }

    public int? ProgressTotal { get; set; }

    public string? ProgressCurrent { get; set; }

    public DateTimeOffset? ProgressAt { get; set; }
}

/// <summary>One note that was written to a OneDrive (VaultStore).</summary>
public sealed class VaultNoteRow
{
    public required string OwnerProvider { get; set; }

    public required string OwnerUserId { get; set; }

    public required string AccountId { get; set; }

    public required string NodeType { get; set; }

    public required string NodeId { get; set; }

    public required string Folder { get; set; }

    public required string Name { get; set; }

    /// <summary>The name in upper case: equal for names that are equal with <see cref="StringComparer.OrdinalIgnoreCase"/>.</summary>
    public required string NameKey { get; set; }

    public string? ItemId { get; set; }

    public string? Etag { get; set; }

    public int Format { get; set; }

    public required string State { get; set; }

    public string? OwnHash { get; set; }

    public string? ContentHash { get; set; }

    public DateTimeOffset? WrittenAt { get; set; }

    public string? SendingHash { get; set; }

    public string? SendingContentHash { get; set; }

    public bool LookedSinceGone { get; set; }

    public bool NotThere { get; set; }

    public string? FileName { get; set; }

    public string? Searched { get; set; }

    public bool NamedByUser { get; set; }
}

/// <summary>One stored setting (SettingsStore).</summary>
public sealed class InstanceSettingRow
{
    public required string Name { get; set; }

    public required byte[] Data { get; set; }

    public string? Last4 { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>The version of the stored settings: one row, made by the first write.</summary>
public sealed class SettingsVersionRow
{
    public int Id { get; set; }

    public long Version { get; set; }
}

/// <summary>The setup state (SetupStore): one row, made by the first key or completion.</summary>
public sealed class SetupStateRow
{
    public int Id { get; set; }

    public byte[]? KeyHash { get; set; }

    public DateTimeOffset? KeyExpiresAt { get; set; }

    public string? Epoch { get; set; }

    public bool Reopened { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>One step result in the history (StepStore). Timestamps are timestamptz; Result is the handler output as JSON text.</summary>
public sealed class CaptureStepRow
{
    public long Id { get; set; }

    public required string ItemId { get; set; }

    public string? RunId { get; set; }

    public required string Step { get; set; }

    public required string Handler { get; set; }

    public required string Version { get; set; }

    public string? ConfigHash { get; set; }

    public required string Status { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public string? Result { get; set; }

    public string? Error { get; set; }
}

/// <summary>One reading queue entry (ReadingQueueStore). The entry is unread while DoneAt is null.</summary>
public sealed class ReadingQueueRow
{
    public required string OwnerProvider { get; set; }

    public required string OwnerUserId { get; set; }

    public required string ItemId { get; set; }

    public DateTimeOffset QueuedAt { get; set; }

    public DateTimeOffset? DoneAt { get; set; }

    /// <summary>Set together with <see cref="EstimateKind"/>.</summary>
    public int? EstimateSeconds { get; set; }

    public string? EstimateKind { get; set; }
}

/// <summary>One ask (AskStore). Citations is a JSON array of item ids, Evidence the recall result as JSON.</summary>
public sealed class AskRow
{
    public required string Id { get; set; }

    public required string OwnerProvider { get; set; }

    public required string OwnerUserId { get; set; }

    public required string Question { get; set; }

    public required string Status { get; set; }

    public string? Answer { get; set; }

    public required string Citations { get; set; }

    public string? Evidence { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? AnsweredAt { get; set; }

    public string? Error { get; set; }
}

/// <summary>One research (ResearchStore). Citations is a JSON array of item ids; Run is the number of the run that can write.</summary>
public sealed class ResearchRow
{
    public required string Id { get; set; }

    public required string OwnerProvider { get; set; }

    public required string OwnerUserId { get; set; }

    public required string TopicId { get; set; }

    public required string Question { get; set; }

    public required string Status { get; set; }

    public bool Stopped { get; set; }

    public string? Answer { get; set; }

    public required string Citations { get; set; }

    public bool RunQueued { get; set; }

    public bool RunAgain { get; set; }

    public int Run { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public string? Error { get; set; }

    public bool Web { get; set; }

    public DateTimeOffset? NextLookAt { get; set; }

    public int Changes { get; set; }
}

/// <summary>One suggested source of a research (D824).</summary>
public sealed class ResearchSuggestionRow
{
    public required string Id { get; set; }

    public required string ResearchId { get; set; }

    public required string Title { get; set; }

    public required string Url { get; set; }

    public required string Place { get; set; }

    public required string Reason { get; set; }

    public required string State { get; set; }

    public DateTimeOffset FoundAt { get; set; }

    public string? ItemId { get; set; }
}

/// <summary>One accepted "Look" of an owner, for the daily limit (D824). It stays when its research goes.</summary>
public sealed class ResearchLookRow
{
    public required string Id { get; set; }

    public required string OwnerProvider { get; set; }

    public required string OwnerUserId { get; set; }

    public DateTimeOffset LookedAt { get; set; }
}

/// <summary>One finding of a research. Position is the order of insert within the research.</summary>
public sealed class ResearchFindingRow
{
    public required string Id { get; set; }

    public required string ResearchId { get; set; }

    public required string Text { get; set; }

    /// <summary>Null for a finding from the chat and for one from before this column.</summary>
    public string? Why { get; set; }

    public required string Citations { get; set; }

    public required string Kind { get; set; }

    public required string Origin { get; set; }

    public int Position { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One open question of a research. Position is the order of insert within the research.</summary>
public sealed class ResearchQuestionRow
{
    public required string Id { get; set; }

    public required string ResearchId { get; set; }

    public required string Text { get; set; }

    public required string Origin { get; set; }

    public required string State { get; set; }

    public int Position { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One chat turn of a research.</summary>
public sealed class ResearchMessageRow
{
    public required string Id { get; set; }

    public required string ResearchId { get; set; }

    public required string Question { get; set; }

    public required string Status { get; set; }

    public string? Answer { get; set; }

    public required string Citations { get; set; }

    public bool? Answered { get; set; }

    public string? Kind { get; set; }

    public string? KeptFindingId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string? Error { get; set; }
}

/// <summary>For dotnet ef (migrations, bundle). The bundle gets the real connection string from Postgres__ConnectionString.</summary>
public sealed class SquirrelDbContextFactory : IDesignTimeDbContextFactory<SquirrelDbContext>
{
    public SquirrelDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder<SquirrelDbContext>();
        SquirrelDbContext.Configure(builder, Environment.GetEnvironmentVariable("Postgres__ConnectionString") ?? "Host=localhost;Database=squirrel");
        return new SquirrelDbContext(builder.Options);
    }
}
