ALTER TABLE discovery_provider ADD COLUMN enabled boolean NOT NULL DEFAULT true;
ALTER TABLE suppression_entry ADD COLUMN change_xid xid8 NOT NULL DEFAULT pg_current_xact_id();
CREATE TABLE ai_cache(fingerprint text PRIMARY KEY,model text NOT NULL,output jsonb NOT NULL,created_at timestamptz NOT NULL DEFAULT now());
CREATE TABLE enrichment_attempt(entity_id bigint REFERENCES discovered_entity,fingerprint text,attempts int NOT NULL DEFAULT 0,next_run timestamptz NOT NULL DEFAULT now(),PRIMARY KEY(entity_id,fingerprint));
ALTER TABLE artist ADD COLUMN professional_account boolean;
INSERT INTO discovery_provider(name) VALUES('Meta') ON CONFLICT DO NOTHING;
CREATE INDEX pending_observation ON discovered_entity(id) WHERE artist_id IS NULL AND studio_id IS NULL;
CREATE INDEX entity_source_lookup ON discovered_entity(artist_id,id);
CREATE INDEX locations_city_artist ON artist_location(city_id,artist_id);
CREATE INDEX job_recent ON discovery_job(created_at DESC,id);
CREATE INDEX city_state_priority ON city(state_id,discovery_priority DESC,id);
CREATE INDEX city_priority ON city(discovery_priority DESC,id);
CREATE INDEX artist_group ON artist((coalesce(merged_into,id)));
CREATE TABLE locality_boundary_history(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,city_id bigint NOT NULL REFERENCES city,old_name text NOT NULL,old_state_id bigint REFERENCES state,old_municipality_id bigint REFERENCES municipality,changed_at timestamptz NOT NULL DEFAULT now());
CREATE FUNCTION city_boundary_history() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
IF (OLD.city_name,OLD.state_id,OLD.municipality_id) IS DISTINCT FROM (NEW.city_name,NEW.state_id,NEW.municipality_id) THEN
INSERT INTO locality_boundary_history(city_id,old_name,old_state_id,old_municipality_id) VALUES(OLD.id,OLD.city_name,OLD.state_id,OLD.municipality_id);
INSERT INTO city_alias VALUES(OLD.id,OLD.city_name) ON CONFLICT DO NOTHING; END IF; RETURN NEW; END $$;
CREATE TRIGGER city_boundary_changed BEFORE UPDATE OF city_name,state_id,municipality_id ON city FOR EACH ROW EXECUTE FUNCTION city_boundary_history();
