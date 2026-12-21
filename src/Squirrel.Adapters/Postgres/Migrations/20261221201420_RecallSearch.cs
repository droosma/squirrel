using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    /// <summary>
    /// The recall search schema (D102, docs/pipeline-contract.md "Recall store"). Additive only (expand release, CLAUDE.md):
    /// one IMMUTABLE helper for the tags array, one generated <c>tsvector</c> column per searchable table (captures,
    /// capture_contents, claims, entities, entity_aliases, topics) and one GIN index per column. No column, index or
    /// function of the previous release changes, so the previous release keeps reading and writing on the new schema.
    /// The columns are not mapped in the model; the recall adapter reads and writes them with raw SQL.
    /// </summary>
    public partial class RecallSearch : Migration
    {
        /// <summary>
        /// The most characters of the text artifact the search column indexes. The text is unbounded and to_tsvector
        /// fails with "string is too long for tsvector" above 1048575 bytes of vector, so the vector indexes a
        /// prefix only: one large, high-cardinality document cannot fail this migration on existing data, nor a
        /// later content write, including writes of the previous release. A high-cardinality text of this size
        /// yields at most about 220 000 bytes of vector, well under the limit. The recall adapter rechecks a
        /// quoted phrase against the same bounded prefix.
        /// </summary>
        internal const int MaxIndexedTextChars = 100_000;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The tags helper: a text[] is not an immutable expression, so the tags field of the captures vector
            // goes through this IMMUTABLE wrapper (array_to_string over the tags, weighted B with summary and tags).
            migrationBuilder.Sql("""
                CREATE FUNCTION recall_tags_to_tsvector(tags text[]) RETURNS tsvector
                    LANGUAGE sql IMMUTABLE PARALLEL SAFE AS
                $$ SELECT setweight(to_tsvector('simple', coalesce(array_to_string(tags, ' '), '')), 'B') $$
                """);

            // One weighted vector per searchable row. A: title, displayTitle and note of the item, entity name and
            // aliases, topic name. B: item summary and tags, claim text, topic description and digest. C: the text
            // artifact (only the rows of that artifact hold tokens).
            migrationBuilder.Sql("""
                ALTER TABLE captures ADD COLUMN search tsvector GENERATED ALWAYS AS (
                    setweight(to_tsvector('simple', coalesce(title, '') || ' ' || coalesce(display_title, '') || ' ' || coalesce(note, '')), 'A')
                    || setweight(to_tsvector('simple', coalesce(summary, '')), 'B')
                    || recall_tags_to_tsvector(tags)
                ) STORED
                """);
            // The text artifact is unbounded and to_tsvector fails on a vector over 1048575 bytes, so the indexed
            // text is cut at MaxIndexedTextChars characters: one large, high-cardinality document must not fail this
            // migration on existing data, nor a later content write, including writes of the previous release.
            migrationBuilder.Sql($"""
                ALTER TABLE capture_contents ADD COLUMN search tsvector GENERATED ALWAYS AS (
                    CASE WHEN name = 'text' THEN setweight(to_tsvector('simple', left(coalesce(text, ''), {MaxIndexedTextChars})), 'C') ELSE ''::tsvector END
                ) STORED
                """);
            migrationBuilder.Sql("""
                ALTER TABLE claims ADD COLUMN search tsvector GENERATED ALWAYS AS (
                    setweight(to_tsvector('simple', coalesce(text, '')), 'B')
                ) STORED
                """);
            migrationBuilder.Sql("""
                ALTER TABLE entities ADD COLUMN search tsvector GENERATED ALWAYS AS (
                    setweight(to_tsvector('simple', coalesce(name, '')), 'A')
                ) STORED
                """);
            migrationBuilder.Sql("""
                ALTER TABLE entity_aliases ADD COLUMN search tsvector GENERATED ALWAYS AS (
                    setweight(to_tsvector('simple', coalesce(alias, '')), 'A')
                ) STORED
                """);
            migrationBuilder.Sql("""
                ALTER TABLE topics ADD COLUMN search tsvector GENERATED ALWAYS AS (
                    setweight(to_tsvector('simple', coalesce(name, '')), 'A')
                    || setweight(to_tsvector('simple', coalesce(description, '')), 'B')
                    || setweight(to_tsvector('simple', coalesce(digest, '')), 'B')
                ) STORED
                """);

            // One GIN index per search column: the recall queries match with @@ over these columns.
            migrationBuilder.Sql("CREATE INDEX ix_captures_search ON captures USING gin (search)");
            migrationBuilder.Sql("CREATE INDEX ix_capture_contents_search ON capture_contents USING gin (search)");
            migrationBuilder.Sql("CREATE INDEX ix_claims_search ON claims USING gin (search)");
            migrationBuilder.Sql("CREATE INDEX ix_entities_search ON entities USING gin (search)");
            migrationBuilder.Sql("CREATE INDEX ix_entity_aliases_search ON entity_aliases USING gin (search)");
            migrationBuilder.Sql("CREATE INDEX ix_topics_search ON topics USING gin (search)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX ix_topics_search");
            migrationBuilder.Sql("DROP INDEX ix_entity_aliases_search");
            migrationBuilder.Sql("DROP INDEX ix_entities_search");
            migrationBuilder.Sql("DROP INDEX ix_claims_search");
            migrationBuilder.Sql("DROP INDEX ix_capture_contents_search");
            migrationBuilder.Sql("DROP INDEX ix_captures_search");

            migrationBuilder.Sql("ALTER TABLE topics DROP COLUMN search");
            migrationBuilder.Sql("ALTER TABLE entity_aliases DROP COLUMN search");
            migrationBuilder.Sql("ALTER TABLE entities DROP COLUMN search");
            migrationBuilder.Sql("ALTER TABLE claims DROP COLUMN search");
            migrationBuilder.Sql("ALTER TABLE capture_contents DROP COLUMN search");
            migrationBuilder.Sql("ALTER TABLE captures DROP COLUMN search");

            migrationBuilder.Sql("DROP FUNCTION recall_tags_to_tsvector(tags text[])");
        }
    }
}