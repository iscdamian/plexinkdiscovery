ALTER TABLE artist_location ADD COLUMN status text NOT NULL DEFAULT 'Claimed';
CREATE TABLE artist_region(artist_id uuid REFERENCES artist,state_id bigint REFERENCES state,municipality_id bigint REFERENCES municipality,evidence text NOT NULL,verified_at timestamptz NOT NULL DEFAULT now(),PRIMARY KEY(artist_id,state_id));
CREATE OR REPLACE VIEW artist_directory AS SELECT a.id AS artist_id,a.artist_name,a.professional_alias,ig.username AS instagram_username,ig.url AS instagram_url,
 co.name AS country,coalesce(l.country_code,region.country_code) as country_code,coalesce(l.state_name,region.state_name) AS state,l.city_name AS city,coalesce(l.municipality_or_county,region.municipality_or_county) as municipality_or_county,
 st.name AS studio_name,a.is_independent,styles.names AS tattoo_styles,a.website_url,a.booking_url,a.booking_method,
 ac.business_email,ac.business_phone,ac.business_whatsapp,fb.url AS facebook_url,tt.url AS tiktok_url,a.preferred_language,
 a.followers_count,a.accepting_bookings,a.existing_booking_software,coalesce(sc.score,0) AS lead_score,a.classification_confidence,
 a.geographic_confidence,a.verification_status,src.provider AS discovery_source,src.url AS source_url,a.first_discovered_at,a.last_verified_at,
 coalesce(o.status,'NotContacted') AS outreach_status,
 EXISTS(SELECT 1 FROM suppression_entry s JOIN artist member ON member.id=s.artist_id WHERE coalesce(member.merged_into,member.id)=a.id) AS do_not_contact,
 a.updated_at,a.entity_type,a.requires_manual_review,l.id AS city_id,coalesce(l.state_code,region.state_code) as state_code
 FROM artist a
 LEFT JOIN LATERAL(SELECT p.* FROM artist_social_profile p JOIN artist m ON m.id=p.artist_id WHERE coalesce(m.merged_into,m.id)=a.id AND p.platform='Instagram' AND p.active ORDER BY (m.id=a.id) DESC,p.first_seen DESC,p.username LIMIT 1) ig ON true
 LEFT JOIN LATERAL(SELECT url FROM artist_social_profile WHERE artist_id=a.id AND platform='Facebook' ORDER BY url LIMIT 1) fb ON true
 LEFT JOIN LATERAL(SELECT url FROM artist_social_profile WHERE artist_id=a.id AND platform='TikTok' ORDER BY url LIMIT 1) tt ON true
 LEFT JOIN LATERAL(SELECT l.* FROM artist_location al JOIN localities l ON l.id=al.city_id JOIN artist m on m.id=al.artist_id WHERE coalesce(m.merged_into,m.id)=a.id AND al.status in ('Verified','Claimed') ORDER BY (al.status='Verified') DESC,(m.id=a.id) DESC,l.id LIMIT 1) l ON true
 LEFT JOIN LATERAL(SELECT s.country_code,s.code as state_code,s.name as state_name,m.name as municipality_or_county from artist_region r join state s on s.id=r.state_id left join municipality m on m.id=r.municipality_id where r.artist_id=a.id order by r.verified_at desc limit 1) region ON true
 LEFT JOIN country co ON co.code=coalesce(l.country_code,region.country_code)
 LEFT JOIN LATERAL(SELECT s.name FROM studio_artist sa JOIN studio s ON s.id=sa.studio_id WHERE sa.artist_id=a.id ORDER BY s.id LIMIT 1) st ON true
 LEFT JOIN LATERAL(SELECT string_agg(style,' | ' ORDER BY style) AS names FROM artist_tattoo_style WHERE artist_id=a.id) styles ON true
 LEFT JOIN LATERAL(SELECT min(value) FILTER(WHERE kind='Email') business_email,min(value) FILTER(WHERE kind='Phone') business_phone,min(value) FILTER(WHERE kind='WhatsApp') business_whatsapp FROM artist_contact c JOIN artist m ON m.id=c.artist_id WHERE coalesce(m.merged_into,m.id)=a.id) ac ON true
 LEFT JOIN LATERAL(SELECT s.* FROM discovered_entity e JOIN discovery_source s ON s.id=e.source_id WHERE e.artist_id=a.id ORDER BY e.id LIMIT 1) src ON true
 LEFT JOIN lead_score sc ON sc.artist_id=a.id LEFT JOIN outreach_status o ON o.artist_id=a.id WHERE a.merged_into IS NULL;
