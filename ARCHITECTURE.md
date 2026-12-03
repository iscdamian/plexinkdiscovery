# PlexInk.Discovery

The API and worker share one PostgreSQL database and the same application services. The dashboard calls the administrative API through a same-origin reverse proxy. The CLI supports offline imports and operates the same queue as the API. UTC is used throughout. The deployment boundary is a single trusted operator installation.

## Data flow and identity

1. Import versioned geography using country, source and external ID. Preserve distinct localities with identical names. An initial search covers one explicit locality.
2. Schedule one durable provider job per locality. Checkpoint completed queries, reserve request costs before network I/O, and prioritize initial attempts before adaptive expansion. A lease allows another worker to recover interrupted work. An uncertain external call may be charged twice on retry. Keep both reservations in the ledger.
3. Normalize source observations and classify the subject. A search target, studio address or exhibition venue alone cannot establish an artist's location. Keep unknowns nullable and require attributable evidence for verification.
4. Use strong identity keys for reconciliation. Retain ambiguous matches for human review. Keep original observations when merging.
5. Stream selected rows to CSV using a snapshot, a scoped incremental watermark and an atomic file rename. Apply permanent suppression before releasing contact data.

## Source decisions and credentials

* Brave web search accepts X-Subscription-Token. The standard agreement restricts persistent storage and derivative uses. Enable only with a contract covering this database and its exports. Configure the per-request reservation from the actual account schedule. [API](https://api-dashboard.search.brave.com/app/documentation/web-search/get-started) · [Pricing](https://brave.com/search/api/) · [Terms](https://api-dashboard.search.brave.com/documentation/resources/terms-of-service)
* SerpApi uses an API key and returns organic results. Plans have monthly query allowances and throughput caps. A subscription alone does not establish rights in third-party material. Configure usage rights and a conservative unit cost for the selected plan. [API](https://serpapi.com/organic-results) · [Pricing](https://serpapi.com/pricing) · [Terms](https://serpapi.com/legal)
* Instagram links are normalized locally. Manual verification can use permitted public evidence. Business Discovery requires a supported Meta professional account, reviewed permissions and suitable platform terms. [Meta reference](https://developers.facebook.com/docs/graph-api/reference/shadow-ig-user)
* Optional OpenAI classification requires an API key, authorized evidence and a configured spend allowance. Default to deterministic rules.
* Census Gazetteer place identifiers and INEGI locality identifiers support repeatable geography loads. Population, crosswalks and boundary changes require source evidence. [Census downloads](https://www2.census.gov/geo/docs/maps-data/data/gazetteer/2025_Gazetteer/) · [INEGI catalogue](https://www.inegi.org.mx/servicios/catalogounico/)
* Published contact channels describe professional contact preferences. Evaluate consent, purpose, notice, retention and access or deletion requests before using exports. US commercial email requires truthful headers and subjects, sender identification, a postal address and an effective opt-out honored within ten business days. In Mexico, address the privacy notice, applicable consent basis, proportionality, security and ARCO rights. Maintain opt-outs across imports. [FTC guide](https://www.ftc.gov/business-guidance/resources/can-spam-act-compliance-guide-business) · [Mexican federal law](https://www.diputados.gob.mx/LeyesBiblio/pdf/LFPDPPP.pdf)

## Operating assumptions

One administrator role is sufficient for a private instance. Place TLS in front of the loopback-bound dashboard. Suppression excludes an entire artist from CSV release. Coverage measures imported geographic units with completed searches. There is no known denominator for all practicing artists. Geography files and API contracts are versioned independently of the application. No initial artist data is seeded.
