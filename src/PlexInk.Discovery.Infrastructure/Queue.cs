using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using PlexInk.Discovery.Application;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public sealed record Work(long Id,Guid Lease,string Provider,int Step,int Streak,Locality City)
{
    public IReadOnlyList<Locality> Region {get;init;}=[City];
}
public sealed class Queue(NpgsqlDataSource data,IEnumerable<IDiscoveryProvider> providers,Ingestion ingest,Websites websites,Preferences preferences,IOptions<DiscoveryOptions> settings,ILogger<Queue> log)
{
    readonly DiscoveryOptions options=settings.Value;
    readonly Dictionary<string,IDiscoveryProvider> adapters=providers.ToDictionary(p=>p.Name);

    public async Task<bool> Tick(CancellationToken ct)
    {
        var work=await Claim(ct);
        if(work==null) return false;
        var terms=work.Provider=="Wikidata"?null:await preferences.Terms(ct);
        var queryOptions=terms==null?options:new DiscoveryOptions{EnglishTerms=terms.English,SpanishTerms=terms.Spanish};
        var query=work.Provider=="Wikidata"?$"P106=Q1861368 P937={work.City.CityName}, {work.City.StateCode}, {work.City.CountryCode}":Queries.Build(work.Region,work.Step,queryOptions);
        try
        {
            var result=await adapters[work.Provider].SearchAsync(new(work.City,query),ct);
            await Complete(work,query,result,ct);
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            string reason=ex is ProviderFailure?ex.Message:ex.GetType().Name;
            log.LogWarning("Discovery job {JobId} using {Provider} failed with {Reason}",work.Id,work.Provider,reason);
            await using var db=await data.OpenConnectionAsync(ct);
            await using var tx=await db.BeginTransactionAsync(ct);
            var delay=Math.Max(0,(ex as ProviderFailure)?.RetryAfter?.TotalSeconds??0);
            // Regional members share the lease, so they are released together and remain individually recoverable.
            var failed=await db.Rows("""
                update discovery_job set attempts=attempts+1,lease=null,last_error=@p2,
                status=case when attempts+1>=@p3 then 'Dead' else 'Waiting' end,
                next_run=now()+make_interval(secs=>greatest(@p4,power(2,least(10,attempts+1))*5))
                where lease=@p1 and city_id=any(@p0) and provider=@p5 returning city_id,status
                """,ct,work.Region.Select(x=>x.Id).ToArray(),work.Lease,reason,options.RetryLimit,delay,work.Provider);
            if(failed.Count>0)
            {
                await db.Run("update discovery_provider set consecutive_failures=consecutive_failures+1,next_allowed=greatest(next_allowed,now()+make_interval(secs=>greatest(@p1,case when consecutive_failures>=2 then 300 else 0 end))) where name=@p0",ct,work.Provider,delay);
                foreach(var row in failed) await db.Run("update city set discovery_status=@p1 where id=@p0",ct,row["city_id"],(string?)row["status"]=="Dead"?"Error":"Queued");
            }
            await tx.CommitAsync(ct);
        }
        return true;
    }
    public async Task<Work?> Claim(CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        await db.Run("select pg_advisory_xact_lock(849202)",ct);
        if(await db.One<bool>("select value::boolean from system_configuration where key='paused'",ct)) return null;
        if(await db.One<long>("select count(*) from discovery_job where status='Processing' and lease_until>now()",ct)>=options.MaxConcurrentJobs) return null;
        var eligible=adapters.Keys.Where(p=>p=="Wikidata"||options.EnablePaidRequests).ToArray();
        // Untouched localities first, then initial queries breadth-first, then expansion ordered by population plus recent yield.
        var rows=await db.Rows($"""
            select j.id,j.provider,j.step,j.empty_streak,l.municipality_id,{Columns}
            from discovery_job j join localities l on l.id=j.city_id join discovery_provider p on p.name=j.provider
            where j.provider=any(@p0) and p.enabled and p.next_allowed<=now() and ((j.status in('Queued','Waiting') and j.next_run<=now()) or (j.status='Processing' and j.lease_until<now()))
            order by (l.last_discovery_date is null) desc,least(j.step,@p1),j.priority desc,coalesce((select unit_usd from provider_cost c where c.provider=j.provider),0),j.created_at,j.id limit 1 for update of j skip locked
            """,ct,eligible,options.InitialQueriesPerLocality);
        if(rows.Count==0) return null;
        var r=rows[0];
        var p=(string)r["provider"]!;
        var id=(long)r["id"]!;
        var account=options.Providers.GetValueOrDefault(p);
        if(p!="Wikidata")
        {
            var allowed=await db.One<bool>("""
                select exists(select 1 from budget_configuration b cross join provider_cost c where c.provider=@p0 and
                c.unit_usd+coalesce((select sum(reserved_usd) from provider_usage where created_at>=date_trunc('day',now())),0)<=b.daily and
                c.unit_usd+coalesce((select sum(reserved_usd) from provider_usage where created_at>=date_trunc('month',now())),0)<=b.monthly and
                c.unit_usd+coalesce((select sum(reserved_usd) from provider_usage where provider=@p0 and created_at>=date_trunc('month',now())),0)<=c.monthly_limit)
                """,ct,p);
            if(!allowed)
            {
                // A provider-wide cooldown prevents a nationwide backlog from spinning on a depleted budget.
                await db.Run("update discovery_provider set next_allowed=now()+interval '1 minute' where name=@p0; update discovery_job set status='Waiting',next_run=now(),lease=null,last_error='Budget limit' where id=@p1",ct,p,id);
                await tx.CommitAsync(ct);
                return null;
            }
        }
        var region=new List<Dictionary<string,object?>>{r};
        if(p!="Wikidata"&&options.RegionalGroupSize>1&&(int?)r["step"]==0&&r["municipality_id"] is long municipality&&((long?)r["population"]??0)<=options.RegionalGroupMaxPopulation)
        {
            region.AddRange(await db.Rows($"""
                select j.id,{Columns} from discovery_job j join localities l on l.id=j.city_id
                where j.provider=@p0 and j.id<>@p1 and j.step=0 and l.municipality_id=@p2 and coalesce(l.population,0)<=@p3
                and ((j.status in('Queued','Waiting') and j.next_run<=now()) or (j.status='Processing' and j.lease_until<now()))
                order by l.population desc nulls last,l.id limit @p4 for update of j skip locked
                """,ct,p,id,municipality,options.RegionalGroupMaxPopulation,options.RegionalGroupSize-1));
        }
        var lease=Guid.NewGuid();
        await db.Run("""
            insert into provider_usage(provider,job_id,reserved_usd) values(@p0,@p1,coalesce((select unit_usd from provider_cost where provider=@p0),0));
            update discovery_provider set next_allowed=now()+make_interval(secs=>@p2) where name=@p0;
            update discovery_job set status='Processing',lease=@p3,lease_until=now()+interval '3 minutes' where id=any(@p4);
            update city set discovery_status='Processing' where id=any(@p5)
            """,ct,p,id,p=="Wikidata"?0:Math.Max(1,account!.IntervalSeconds),lease,region.Select(x=>(long)x["id"]!).ToArray(),region.Select(x=>(long)x["city_id"]!).ToArray());
        await tx.CommitAsync(ct);
        return new(id,lease,p,(int)r["step"]!,(int)r["empty_streak"]!,Read(r)){Region=region.Select(Read).ToArray()};
    }
    // Multi-county places are searched by name and state; the joined county list is kept for exports.
    const string Columns="l.id as city_id,l.country_code,l.state_code,l.state_name,l.city_name,l.population,l.latitude,l.longitude,l.geographic_source,l.external_geographic_id,case when l.municipality_id is null then null else l.municipality_or_county end as municipality_or_county";
    static Locality Read(Dictionary<string,object?> r)=>new((long)r["city_id"]!,(string)r["country_code"]!,(string)r["state_code"]!,(string)r["state_name"]!,
        (string)r["city_name"]!,(long?)r["population"],(double?)r["latitude"],(double?)r["longitude"],(string?)r["geographic_source"],(string?)r["external_geographic_id"],(string?)r["municipality_or_county"]);
    async Task Complete(Work w,string query,DiscoveryResult result,CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        if(!await db.One<bool>("select true from discovery_job where id=@p0 and lease=@p1 for update",ct,w.Id,w.Lease)) return;
        var observations=new List<Observation>();
        foreach(var c in result.Candidates) { observations.Add(await ingest.Apply(db,c,w.Provider,ct)); await websites.Seed(db,c.Website??c.SourceUrl,0,ct); }
        int fresh=observations.Count(x=>x.NewArtist),duplicates=observations.Count(x=>x.ArtistId!=null&&!x.NewArtist);
        int newCandidates=observations.Count(x=>x.NewEntity);
        int count=observations.Count,step=w.Step+1,streak=newCandidates==0?w.Streak+1:0;
        var queryId=await db.One<long>("insert into discovery_query(job_id,query_text,candidates,new_artists,duplicates,new_candidates) values(@p0,@p1,@p2,@p3,@p4,@p5) returning id",ct,w.Id,query,count,fresh,duplicates,newCandidates);
        foreach(var entity in observations.DistinctBy(x=>x.EntityId)) await db.Run("insert into discovery_result values(@p0,@p1)",ct,queryId,entity.EntityId);
        var cities=w.Region.Select(x=>x.Id).ToArray();
        bool regional=cities.Length>1;
        await db.Run("insert into discovery_query_locality select @p0,unnest(@p1::bigint[]) on conflict do nothing",ct,queryId,cities);
        bool saturated=streak>=options.EmptyThreshold;
        bool repetitive=count>0&&(decimal)duplicates/count>=options.DuplicateThreshold;
        // An empty regional search completes its small localities until rediscovery instead of paying for one search per place.
        bool done=w.Provider=="Wikidata"||step>=options.MaxQueriesPerLocality||step>=options.InitialQueriesPerLocality&&(saturated||!options.EnableAdaptiveDiscovery)||regional&&newCandidates==0;
        await db.Run("""
            update discovery_job j set status=@p1,step=@p2,empty_streak=@p3,lease=null,lease_until=null,last_error=null,attempts=0,
            next_run=now()+make_interval(hours=>case when @p11 then @p12 else 0 end),
            priority=c.discovery_priority+@p13*(select coalesce(sum(q.new_artists),0) from (select new_artists from discovery_query where job_id=@p0 order by id desc limit 3) q)
            from city c where c.id=j.city_id and j.lease=@p14 and j.city_id=any(@p6) and j.provider=@p4;
            update discovery_provider set consecutive_failures=0 where name=@p4;
            update city set total_queries_executed=total_queries_executed+1,total_artists_discovered=total_artists_discovered+@p5,last_discovery_date=now(),
            discovery_status=case when exists(select 1 from discovery_job where city_id=city.id and status in('Queued','Waiting','Processing')) then 'Queued'
            when @p7 then 'Saturated' when total_artists_discovered+@p5=0 and @p8=0 then 'NoResults' else 'Searched' end,
            next_discovery_date=case when @p9 then now()+make_interval(days=>@p10) else null end where id=any(@p6)
            """,ct,w.Id,done?"Completed":"Queued",step,streak,w.Provider,regional?0:fresh,cities,saturated,count,done,options.RediscoveryDays,
            repetitive&&!done,options.DuplicateBackoffHours,options.YieldPriorityBoost,w.Lease);
        await tx.CommitAsync(ct);
    }
    public async Task Rediscover(CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        await db.Run("""
            with jobs as(update discovery_job j set status='Queued',step=0,empty_streak=0,next_run=now() from city c
            where c.id=j.city_id and c.next_discovery_date<=now() and j.status='Completed' returning j.city_id)
            update city set next_discovery_date=null,discovery_status='Queued' where id in(select city_id from jobs)
            """,ct);
    }
}
