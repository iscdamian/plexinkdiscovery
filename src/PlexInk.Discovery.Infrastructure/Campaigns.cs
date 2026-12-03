using Microsoft.Extensions.Options;
using Npgsql;
using PlexInk.Discovery.Application;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public sealed record Scope(string Country="US,MX",string? State=null,string? City=null,long? CityId=null);
public sealed class Campaigns(NpgsqlDataSource data,IOptions<DiscoveryOptions> settings,IEnumerable<IDiscoveryProvider> adapters)
{
    readonly DiscoveryOptions options=settings.Value;
    public string[] Providers=>adapters.Select(p=>p.Name).ToArray();
    const string Filter="country_code=any(@p0) and (@p1::text is null or state_code=@p1 or state_name=@p1) and (@p2::text is null or search_name=@p2) and (@p3::bigint is null or id=@p3)";
    static object?[] Params(Scope scope)
    {
        var countries=scope.Country.ToUpperInvariant().Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if(countries.Length==0||countries.Any(c=>c is not ("US" or "MX"))) throw new ArgumentException("Expected US, MX or US,MX.");
        return [countries,scope.State,scope.City==null?null:Rules.Fold(scope.City),scope.CityId];
    }
    public async Task<object> Estimate(Scope scope,CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        long count=await db.One<long>("select count(*) from localities where "+Filter,ct,Params(scope));
        // Small localities sharing a county or municipio can be covered by one regional request each.
        var grouping=(await db.Rows($"""
            select count(*) filter(where not small)::bigint as individual,coalesce(sum(ceil(n::numeric/@p5)) filter(where small),0)::bigint as regions from(
            select municipality_id,small,count(*) as n from(select municipality_id,municipality_id is not null and coalesce(population,0)<=@p4 and @p5>1 as small
            from localities where {Filter}) x group by 1,2) g
            """,ct,[..Params(scope),options.RegionalGroupMaxPopulation,options.RegionalGroupSize]))[0];
        long individual=(long)grouping["individual"]!,regions=(long)grouping["regions"]!;
        var costs=await db.Rows("select provider,unit_usd from provider_cost",ct);
        var plan=Providers.Select(p=>{
            var price=(decimal?)costs.FirstOrDefault(r=>(string?)r["provider"]==p)?.GetValueOrDefault("unit_usd");
            int initial=p=="Wikidata"?1:options.InitialQueriesPerLocality;
            long minimum=p=="Wikidata"?count:individual*initial+regions;
            return new{provider=p,initialRequests=count*initial,minimumInitialRequests=minimum,regionalSearches=p=="Wikidata"?0:regions,
                maximumRequests=count*(p=="Wikidata"?1:options.MaxQueriesPerLocality),estimatedInitialUsd=p=="Wikidata"?0:count*initial*price,
                estimatedMinimumInitialUsd=p=="Wikidata"?0:minimum*price};
        });
        return new{localities=count,providers=plan,paidEnabled=options.EnablePaidRequests};
    }
    public async Task<int> Start(Scope scope,CancellationToken ct)
    {
        if(Providers.Length==0) throw new ArgumentException("Enable at least one discovery provider.");
        await using var db=await data.OpenConnectionAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        int count=0;
        foreach(string p in Providers)
        {
            count+=await db.Run($"""
                with queued as (insert into discovery_job(city_id,provider,priority)
                select id,@p4,discovery_priority from localities where {Filter}
                on conflict(city_id,provider) do update set status='Queued',step=0,empty_streak=0,attempts=0,next_run=now(),lease=null,last_error=null
                where discovery_job.status in ('Completed','Cancelled','Dead') returning city_id)
                update city set discovery_status='Queued',next_discovery_date=null where id in(select city_id from queued)
                """,ct,[..Params(scope),p]);
        }
        await tx.CommitAsync(ct);
        return count;
    }
    public async Task<int> Control(string action,long? jobId,CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        return action switch{
            "pause" or "resume"=>await db.Run("update system_configuration set value=@p0::jsonb where key='paused'",ct,action=="pause"?"true":"false"),
            "cancel"=>await db.Run("with x as(update discovery_job set status='Cancelled',lease=null where status in('Queued','Processing','Waiting') and (@p0::bigint is null or id=@p0) returning city_id) update city set discovery_status=case when last_discovery_date is null then 'NotStarted' else 'Searched' end where id in(select city_id from x)",ct,jobId),
            "retry"=>await db.Run("with x as(update discovery_job set status='Queued',attempts=0,next_run=now(),last_error=null where status='Dead' and (@p0::bigint is null or id=@p0) returning city_id) update city set discovery_status='Queued' where id in(select city_id from x)",ct,jobId),
            _=>throw new ArgumentException("Unknown control.")
        };
    }
}
