-- Places that span several counties keep every official county relationship.
CREATE TABLE city_municipality(city_id bigint NOT NULL REFERENCES city ON DELETE CASCADE,municipality_id bigint NOT NULL REFERENCES municipality,PRIMARY KEY(city_id,municipality_id));
CREATE INDEX city_municipality_municipality ON city_municipality(municipality_id);
INSERT INTO city_municipality SELECT id,municipality_id FROM city WHERE municipality_id IS NOT NULL;
-- Every locality included in a query is recorded, including localities grouped into one regional search.
CREATE TABLE discovery_query_locality(query_id bigint NOT NULL REFERENCES discovery_query ON DELETE CASCADE,city_id bigint NOT NULL REFERENCES city,PRIMARY KEY(query_id,city_id));
CREATE INDEX discovery_query_locality_city ON discovery_query_locality(city_id);
INSERT INTO discovery_query_locality SELECT q.id,j.city_id FROM discovery_query q JOIN discovery_job j ON j.id=q.job_id;
CREATE INDEX discovery_job_region ON discovery_job(provider,step,status) WHERE step=0;
CREATE OR REPLACE VIEW localities AS SELECT c.id,c.state_id,c.municipality_id,c.city_name,c.search_name,c.population,c.latitude,c.longitude,c.geographic_source,
 c.external_geographic_id,c.kind,c.discovery_priority,c.discovery_status,c.last_discovery_date,c.next_discovery_date,c.total_artists_discovered,c.total_queries_executed,
 s.country_code,s.code AS state_code,s.name AS state_name,
 coalesce(m.name,(SELECT string_agg(x.name,' / ' ORDER BY x.name) FROM city_municipality cm JOIN municipality x ON x.id=cm.municipality_id WHERE cm.city_id=c.id)) AS municipality_or_county
 FROM city c JOIN state s ON s.id=c.state_id LEFT JOIN municipality m ON m.id=c.municipality_id;
