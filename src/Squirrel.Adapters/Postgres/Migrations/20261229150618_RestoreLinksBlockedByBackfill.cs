using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class RestoreLinksBlockedByBackfill : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
            WITH knowledge (step) AS (
                VALUES ('follow'), ('distil'), ('things'), ('repos'), ('confirm'), ('articles'), ('found'), ('learnings'), ('extracts')),
            blocked AS (
                SELECT c.id, c.status, problem.run_id, summary.id AS summary_id, summary.finished_at AS summarised_at
                FROM captures c
                CROSS JOIN LATERAL (
                    SELECT s.step, s.status, s.run_id FROM capture_steps s
                    WHERE s.item_id = c.id AND s.status <> 'done' ORDER BY s.id DESC LIMIT 1) problem
                CROSS JOIN LATERAL (
                    SELECT s.id, s.finished_at FROM capture_steps s
                    WHERE s.item_id = c.id AND s.step = 'summarise' AND s.status = 'done' ORDER BY s.id DESC LIMIT 1) summary
                WHERE c.status IN ('blocked-quota', 'blocked-auth') AND c.summary IS NOT NULL
                    AND problem.status = c.status AND problem.step IN (SELECT step FROM knowledge)),
            restored AS (
                UPDATE captures c SET status = 'summarised', progress = NULL
                FROM blocked b
                WHERE c.id = b.id AND (
                    EXISTS (
                        SELECT 1 FROM capture_steps earlier
                        WHERE earlier.item_id = b.id AND earlier.status = 'done' AND earlier.step IN (SELECT step FROM knowledge)
                            AND earlier.run_id IS DISTINCT FROM b.run_id
                            AND NOT EXISTS (
                                SELECT 1 FROM capture_steps other
                                WHERE other.item_id = b.id AND other.run_id IS NOT DISTINCT FROM earlier.run_id AND other.status <> 'done'))
                    OR (
                        SELECT min(first.started_at) FROM capture_steps first
                        WHERE first.item_id = b.id AND first.id > b.summary_id AND first.status = b.status) > b.summarised_at + interval '1 day')
                RETURNING c.id)
            DELETE FROM queue_jobs q USING restored r
            WHERE q.item_id = r.id AND q.reason = 'reprocess' AND q.lane = 'knowledge' AND q.kind IS NULL AND q.poisoned_at IS NULL;
            """);

            migrationBuilder.Sql("""
            UPDATE queue_jobs q SET reason = 'backfill' FROM captures c
            WHERE c.id = q.item_id AND c.status IN ('summarised', 'processed') AND c.summary IS NOT NULL
                AND q.reason = 'reprocess' AND q.lane = 'knowledge' AND q.kind IS NULL AND q.poisoned_at IS NULL
                AND q.from_step IN ('distil', 'things', 'learnings', 'extracts')
                AND EXISTS (
                    SELECT 1 FROM capture_steps earlier
                    WHERE earlier.item_id = c.id AND earlier.status = 'done'
                        AND earlier.step IN ('follow', 'distil', 'things', 'repos', 'confirm', 'articles', 'found', 'learnings', 'extracts')
                        AND NOT EXISTS (
                            SELECT 1 FROM capture_steps other
                            WHERE other.item_id = c.id AND other.run_id IS NOT DISTINCT FROM earlier.run_id AND other.status <> 'done'));
            """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
