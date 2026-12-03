CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE INDEX artist_similar_name ON artist USING gin(lower(artist_name) gin_trgm_ops);
CREATE INDEX artist_alias_name ON artist_alias(lower(name));
ALTER TABLE duplicate_candidate ADD COLUMN likelihood numeric;
ALTER TABLE discovery_query ADD COLUMN new_candidates int;
ALTER TABLE discovered_entity ADD COLUMN first_seen timestamptz NOT NULL DEFAULT clock_timestamp();
ALTER TABLE discovered_entity ADD COLUMN reviewed boolean NOT NULL DEFAULT false;
CREATE INDEX pending_review ON discovered_entity(id) WHERE artist_id IS NULL AND studio_id IS NULL AND NOT reviewed;
CREATE TABLE suppression_version(singleton boolean PRIMARY KEY CHECK(singleton),changed_xid xid8 NOT NULL);
CREATE FUNCTION advance_suppression_version() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
INSERT INTO suppression_version VALUES(true,pg_current_xact_id()) ON CONFLICT(singleton) DO UPDATE SET changed_xid=excluded.changed_xid;
RETURN NULL; END $$;
CREATE TRIGGER suppression_version_changed AFTER INSERT ON suppression_entry FOR EACH STATEMENT EXECUTE FUNCTION advance_suppression_version();
CREATE TRIGGER merge_version_changed AFTER INSERT OR UPDATE ON merge_history FOR EACH STATEMENT EXECUTE FUNCTION advance_suppression_version();
CREATE FUNCTION contact_key(kind text,value text) RETURNS text LANGUAGE sql IMMUTABLE STRICT AS $$
SELECT 'contact:'||kind||':'||CASE WHEN kind IN ('Phone','WhatsApp') THEN regexp_replace(value,'[^0-9]','','g') ELSE lower(trim(value)) END
$$;
CREATE INDEX outbound_contact_key ON artist_contact(contact_key(kind,value));
CREATE TABLE artist_signal(artist_id uuid REFERENCES artist,key text,points int NOT NULL,PRIMARY KEY(artist_id,key));
INSERT INTO artist_signal SELECT artist_id,key,value::int FROM lead_score CROSS JOIN LATERAL jsonb_each_text(breakdown);
CREATE TABLE artist_workplace(artist_id uuid REFERENCES artist,city_id bigint REFERENCES city,verified_at timestamptz,evidence text NOT NULL,PRIMARY KEY(artist_id,city_id));
CREATE VIEW exportable_artists AS SELECT d.* FROM artist_directory d WHERE NOT d.do_not_contact AND d.verification_status<>'Rejected'
AND NOT EXISTS(SELECT 1 FROM artist_contact c JOIN artist a ON a.id=c.artist_id JOIN suppression_entry s ON s.identity_key=contact_key(c.kind,c.value)
WHERE coalesce(a.merged_into,a.id)=d.artist_id);
