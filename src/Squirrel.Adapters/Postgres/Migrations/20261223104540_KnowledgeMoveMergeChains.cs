using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <summary>
    /// Completes the move of #560 (#567, docs/pipeline-contract.md "Knowledge owner"): the function follows a whole merge chain and repoints
    /// rows that still name a merged entity, and open digest runs without a job end. No table change; the previous release runs on the result.
    /// </summary>
    public partial class KnowledgeMoveMergeChains : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
-- A digest run without a live job never finishes, and while it is open no new run is queued.
UPDATE digest_runs r SET status = 'failed', finished_at = now()
WHERE r.status IN ('requested', 'running')
  AND NOT EXISTS (SELECT 1 FROM queue_jobs j WHERE j.kind = 'topic-digest' AND j.item_id = r.id AND j.poisoned_at IS NULL);

CREATE OR REPLACE FUNCTION squirrel_move_knowledge_to_item_owners() RETURNS void LANGUAGE plpgsql AS $move$
BEGIN
-- Workers that start together run this one after the other.
PERFORM pg_advisory_xact_lock(hashtext('squirrel_move_knowledge_to_item_owners'));

-- The last entity of each merge chain (A into B into C: A and B go to C).
CREATE TEMP TABLE kg_final AS
WITH RECURSIVE f(id, target) AS (
  SELECT id, id FROM entities WHERE merged_into IS NULL
  UNION SELECT e.id, f.target FROM f JOIN entities e ON e.merged_into = f.id)
SELECT id, target FROM f WHERE id <> target;

-- A link or claim that still names a merged entity (the first version of this function followed one step of a chain) goes to the last one.
CREATE TEMP TABLE kg_repoint AS
SELECT l.id, l.provider, l.user_id, l.kind, COALESCE(ff.target, l.from_id) AS from_id, COALESCE(tf.target, l.to_id) AS to_id
FROM links l
LEFT JOIN kg_final ff ON l.from_type = 'entity' AND ff.id = l.from_id
LEFT JOIN kg_final tf ON l.to_type = 'entity' AND tf.id = l.to_id
WHERE ff.id IS NOT NULL OR tf.id IS NOT NULL;

DELETE FROM links WHERE id IN (
  SELECT x.id FROM (
    SELECT r.*, row_number() OVER (PARTITION BY r.provider, r.user_id, r.kind, r.from_id, r.to_id ORDER BY r.id) AS n FROM kg_repoint r) x
  WHERE x.n > 1 OR EXISTS (SELECT 1 FROM links o WHERE o.provider = x.provider AND o.user_id = x.user_id
    AND o.kind = x.kind AND o.from_id = x.from_id AND o.to_id = x.to_id));

UPDATE links l SET from_id = r.from_id, to_id = r.to_id FROM kg_repoint r WHERE l.id = r.id;

UPDATE claims c SET subject_entity_id = f.target FROM kg_final f WHERE c.subject_entity_id = f.id;

-- The links and claims of an item whose owner is not the owner of the row.
CREATE TEMP TABLE kg_links AS
SELECT l.id, c.owner_provider AS to_provider, c.owner_user_id AS to_user, l.kind, l.from_type, l.from_id, l.to_type, l.to_id,
  l.provider, l.user_id, l.confidence, l.created_at
FROM links l JOIN captures c ON c.id = COALESCE(l.source_item_id, CASE WHEN l.from_type = 'item' THEN l.from_id END)
WHERE c.owner_provider IS NOT NULL AND c.owner_user_id IS NOT NULL AND (c.owner_provider <> l.provider OR c.owner_user_id <> l.user_id);

CREATE TEMP TABLE kg_claims AS
SELECT cl.id, c.owner_provider AS to_provider, c.owner_user_id AS to_user, cl.subject_entity_id
FROM claims cl JOIN captures c ON c.id = cl.item_id
WHERE c.owner_provider IS NOT NULL AND c.owner_user_id IS NOT NULL AND (c.owner_provider <> cl.provider OR c.owner_user_id <> cl.user_id);

-- The topics and entities those rows use, and their counterpart in the item owner's graph (matched by name, else created).
CREATE TEMP TABLE kg_topics AS
SELECT old_id, to_provider, to_user, NULL::text AS new_id FROM (
  SELECT from_id AS old_id, to_provider, to_user FROM kg_links WHERE from_type = 'topic'
  UNION SELECT to_id, to_provider, to_user FROM kg_links WHERE to_type = 'topic') n;

CREATE TEMP TABLE kg_entities AS
SELECT old_id, to_provider, to_user, NULL::text AS new_id FROM (
  SELECT from_id AS old_id, to_provider, to_user FROM kg_links WHERE from_type = 'entity'
  UNION SELECT to_id, to_provider, to_user FROM kg_links WHERE to_type = 'entity'
  UNION SELECT subject_entity_id, to_provider, to_user FROM kg_claims WHERE subject_entity_id IS NOT NULL) n;

INSERT INTO topics (id, provider, user_id, name, name_key, kind, state, created_at, updated_at)
SELECT DISTINCT ON (m.to_provider, m.to_user, t.name_key)
  replace(gen_random_uuid()::text, '-', ''), m.to_provider, m.to_user, t.name, t.name_key, t.kind, 'proposed', t.created_at, now()
FROM kg_topics m JOIN topics t ON t.id = m.old_id
ORDER BY m.to_provider, m.to_user, t.name_key, t.created_at
ON CONFLICT (provider, user_id, name_key) DO NOTHING;

UPDATE kg_topics m SET new_id = n.id FROM topics o, topics n
WHERE o.id = m.old_id AND n.provider = m.to_provider AND n.user_id = m.to_user AND n.name_key = o.name_key;

INSERT INTO entities (id, provider, user_id, type, name, name_key, created_at, url, status, checked_at)
SELECT DISTINCT ON (m.to_provider, m.to_user, e.type, e.name_key)
  replace(gen_random_uuid()::text, '-', ''), m.to_provider, m.to_user, e.type, e.name, e.name_key, e.created_at, e.url, e.status, e.checked_at
FROM kg_entities m JOIN entities e ON e.id = m.old_id
ORDER BY m.to_provider, m.to_user, e.type, e.name_key, e.created_at
ON CONFLICT (provider, user_id, type, name_key) DO NOTHING;

UPDATE kg_entities m SET new_id = COALESCE((SELECT f.target FROM kg_final f WHERE f.id = n.id), n.id) FROM entities o, entities n
WHERE o.id = m.old_id AND n.provider = m.to_provider AND n.user_id = m.to_user AND n.type = o.type AND n.name_key = o.name_key;

CREATE TEMP TABLE kg_moves AS
SELECT k.id, k.to_provider, k.to_user, k.kind,
  COALESCE(ft.new_id, fe.new_id, k.from_id) AS from_id, COALESCE(tt.new_id, te.new_id, k.to_id) AS to_id
FROM kg_links k
LEFT JOIN kg_topics ft ON k.from_type = 'topic' AND ft.old_id = k.from_id AND ft.to_provider = k.to_provider AND ft.to_user = k.to_user
LEFT JOIN kg_entities fe ON k.from_type = 'entity' AND fe.old_id = k.from_id AND fe.to_provider = k.to_provider AND fe.to_user = k.to_user
LEFT JOIN kg_topics tt ON k.to_type = 'topic' AND tt.old_id = k.to_id AND tt.to_provider = k.to_provider AND tt.to_user = k.to_user
LEFT JOIN kg_entities te ON k.to_type = 'entity' AND te.old_id = k.to_id AND te.to_provider = k.to_provider AND te.to_user = k.to_user;

-- A digest can hold text of an item that leaves the topic, and never folds in a moved link older than its last one: build both again.
UPDATE topics SET digest = NULL, digest_last_item_id = NULL, built_from_item_count = NULL, updated_at = now()
WHERE id IN (SELECT to_id FROM kg_links WHERE kind = 'item-topic' UNION SELECT to_id FROM kg_moves WHERE kind = 'item-topic');

-- A link that the item owner's graph has already is dropped, not moved.
DELETE FROM links WHERE id IN (
  SELECT x.id FROM (
    SELECT m.*, row_number() OVER (PARTITION BY m.to_provider, m.to_user, m.kind, m.from_id, m.to_id ORDER BY m.id) AS n FROM kg_moves m) x
  WHERE x.n > 1 OR EXISTS (SELECT 1 FROM links o WHERE o.provider = x.to_provider AND o.user_id = x.to_user
    AND o.kind = x.kind AND o.from_id = x.from_id AND o.to_id = x.to_id));

UPDATE links l SET provider = m.to_provider, user_id = m.to_user, from_id = m.from_id, to_id = m.to_id FROM kg_moves m WHERE l.id = m.id;

DELETE FROM claims c USING kg_claims k WHERE c.id = k.id
  AND EXISTS (SELECT 1 FROM claims o WHERE o.provider = k.to_provider AND o.user_id = k.to_user AND o.item_id = c.item_id AND o.text = c.text);

UPDATE claims c SET provider = k.to_provider, user_id = k.to_user, subject_entity_id = e.new_id
FROM kg_claims k LEFT JOIN kg_entities e ON e.old_id = k.subject_entity_id AND e.to_provider = k.to_provider AND e.to_user = k.to_user
WHERE c.id = k.id;

-- A link between topics and entities is one row for all items that support it: the old graph keeps a copy when its items still use both ends.
CREATE TEMP TABLE kg_uses AS
SELECT provider, user_id, to_id AS node_id, from_id AS item_id FROM links WHERE from_type = 'item'
UNION ALL SELECT provider, user_id, subject_entity_id, item_id FROM claims WHERE subject_entity_id IS NOT NULL;

INSERT INTO links (provider, user_id, kind, from_type, from_id, to_type, to_id, origin, source_item_id, confidence, created_at)
SELECT k.provider, k.user_id, k.kind, k.from_type, k.from_id, k.to_type, k.to_id, 'model', f.item_id, k.confidence, k.created_at
FROM kg_links k
CROSS JOIN LATERAL (SELECT u.item_id FROM kg_uses u WHERE u.provider = k.provider AND u.user_id = k.user_id AND u.node_id = k.from_id ORDER BY u.item_id LIMIT 1) f
WHERE k.from_type <> 'item' AND k.to_type <> 'item'
  AND EXISTS (SELECT 1 FROM kg_uses u WHERE u.provider = k.provider AND u.user_id = k.user_id AND u.node_id = k.to_id)
ON CONFLICT (provider, user_id, kind, from_id, to_id) DO NOTHING;

-- Topics and entities that nothing in the old graph uses any more. A curated or described topic stays.
DELETE FROM topics t WHERE t.id IN (SELECT old_id FROM kg_topics) AND t.state = 'proposed' AND t.description IS NULL AND t.tag IS NULL
  AND NOT EXISTS (SELECT 1 FROM links l WHERE l.provider = t.provider AND l.user_id = t.user_id
    AND ((l.from_type = 'topic' AND l.from_id = t.id) OR (l.to_type = 'topic' AND l.to_id = t.id)));

-- An entity and the entities merged into it are used, or not, as one.
CREATE TEMP TABLE kg_groups AS
WITH RECURSIVE g(root, id) AS (
  SELECT old_id, old_id FROM kg_entities
  UNION SELECT g.root, e.id FROM g JOIN entities e ON e.merged_into = g.id)
SELECT root, id FROM g;

CREATE TEMP TABLE kg_orphans AS
SELECT g.root, g.id FROM kg_groups g WHERE NOT EXISTS (SELECT 1 FROM kg_groups u WHERE u.root = g.root AND (
  EXISTS (SELECT 1 FROM links l WHERE (l.from_type = 'entity' AND l.from_id = u.id) OR (l.to_type = 'entity' AND l.to_id = u.id))
  OR EXISTS (SELECT 1 FROM claims c WHERE c.subject_entity_id = u.id)));

-- Only when the entity goes to one user: an alias from one user's item must not reach another user's graph.
INSERT INTO entity_aliases (entity_id, alias_key, alias)
SELECT m.new_id, a.alias_key, a.alias
FROM kg_orphans o JOIN kg_entities m ON m.old_id = o.id JOIN entity_aliases a ON a.entity_id = o.id JOIN entities n ON n.id = m.new_id
WHERE a.alias_key <> n.name_key AND (SELECT count(*) FROM kg_entities x WHERE x.old_id = o.id) = 1
ON CONFLICT (entity_id, alias_key) DO NOTHING;

DELETE FROM entities WHERE id IN (SELECT id FROM kg_orphans);

DROP TABLE kg_final, kg_repoint, kg_links, kg_claims, kg_topics, kg_entities, kg_moves, kg_uses, kg_groups, kg_orphans;
END
$move$;

SELECT squirrel_move_knowledge_to_item_owners();
""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The replaced function does the same work for the previous release; KnowledgePerItemOwner drops it.
        }
    }
}
