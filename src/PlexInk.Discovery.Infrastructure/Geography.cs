using System.Text.Json;
using Npgsql;
using PlexInk.Discovery.Application;

namespace PlexInk.Discovery.Infrastructure;

public sealed class Geography(NpgsqlDataSource source)
{
    public async Task<long> Import(TextReader reader,CancellationToken ct)
    {
        long count=0;
        var batch=new List<Dictionary<string,object?>>(1000);
        await using var db=await source.OpenConnectionAsync(ct);
        while(await reader.ReadLineAsync(ct) is {} line)
        {
            if(string.IsNullOrWhiteSpace(line)) continue;
            var row=JsonSerializer.Deserialize<Dictionary<string,object?>>(line)??throw new ArgumentException("Invalid geography row.");
            row["search_name"]=Rules.Fold(row.GetValueOrDefault("name")?.ToString());
            batch.Add(row);
            if(row.ContainsKey("external")) count++;
            if(batch.Count==1000) {await Flush(db,batch,ct);batch.Clear();}
        }
        if(batch.Count>0) await Flush(db,batch,ct);
        return count;
    }
    static async Task Flush(NpgsqlConnection db,List<Dictionary<string,object?>> batch,CancellationToken ct)
    {
        await using var tx=await db.BeginTransactionAsync(ct);
        await db.Run("""
            create temp table geo_stage on commit drop as select * from jsonb_to_recordset(@p0::jsonb) as x(
            country text,state text,state_name text,municipality text,mid text,name text,search_name text,source text,external text,
            latitude float8,longitude float8,population bigint,kind text,alias text,postal text,postal_codes text[],mids text[]);
            insert into state(country_code,code,name) select distinct country,state,state_name from geo_stage
            on conflict(country_code,code) do update set name=excluded.name;
            insert into municipality(state_id,external_id,name) select distinct s.id,g.mid,g.municipality from geo_stage g join state s on s.country_code=g.country and s.code=g.state where g.mid is not null
            on conflict(state_id,external_id) do update set name=excluded.name;
            insert into city(state_id,municipality_id,city_name,search_name,geographic_source,external_geographic_id,latitude,longitude,population,kind,discovery_priority)
            select distinct on(g.source,g.external) s.id,m.id,g.name,g.search_name,g.source,g.external,g.latitude,g.longitude,g.population,g.kind,coalesce(g.population,0)
            from geo_stage g join state s on s.country_code=g.country and s.code=g.state left join municipality m on m.state_id=s.id and m.external_id=g.mid where g.external is not null
            on conflict(geographic_source,external_geographic_id) do update set state_id=excluded.state_id,municipality_id=excluded.municipality_id,
            city_name=excluded.city_name,search_name=excluded.search_name,latitude=excluded.latitude,longitude=excluded.longitude,population=excluded.population,
            kind=excluded.kind,discovery_priority=excluded.discovery_priority;
            delete from city_municipality cm using geo_stage g join city c on c.geographic_source=g.source and c.external_geographic_id=g.external
            where cm.city_id=c.id and (g.mid is not null or g.mids is not null);
            insert into city_municipality select distinct c.id,m.id from geo_stage g join state s on s.country_code=g.country and s.code=g.state
            join city c on c.geographic_source=g.source and c.external_geographic_id=g.external
            cross join lateral unnest(coalesce(g.mids,array[]::text[])||g.mid) as x(mid_code) join municipality m on m.state_id=s.id and m.external_id=x.mid_code on conflict do nothing;
            insert into city_alias select c.id,g.alias from geo_stage g join city c on c.geographic_source=g.source and c.external_geographic_id=g.external where g.alias is not null on conflict do nothing;
            insert into postal_code select c.id,g.postal from geo_stage g join city c on c.geographic_source=g.source and c.external_geographic_id=g.external where g.postal is not null on conflict do nothing;
            insert into postal_code select c.id,code from geo_stage g join city c on c.geographic_source=g.source and c.external_geographic_id=g.external cross join lateral unnest(g.postal_codes) as code on conflict do nothing
            """,ct,JsonData.Write(batch));
        await tx.CommitAsync(ct);
    }
}
