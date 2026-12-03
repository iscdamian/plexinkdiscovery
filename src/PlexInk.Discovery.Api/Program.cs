using CsvHelper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PlexInk.Discovery.Infrastructure;
using System.Threading.RateLimiting;
using System.Text.Json;

var builder=WebApplication.CreateBuilder(args);
if((builder.Configuration["Admin:Password"]?.Length??0)<16) throw new InvalidOperationException("Set Admin__Password to at least 16 characters.");
Setup.Register(builder.Services,builder.Configuration);
builder.Services.AddOpenApi();builder.Services.AddProblemDetails();
builder.Services.AddAuthentication("Admin").AddScheme<AuthenticationSchemeOptions,AdminAuth>("Admin",null);
builder.Services.AddAuthorization(o=>o.AddPolicy("Operator",p=>p.RequireRole("Administrator")));
builder.Services.AddRateLimiter(o=>{
    o.RejectionStatusCode=429;
    o.AddPolicy("admin",c=>RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString()??"local",_=>new(){PermitLimit=600,Window=TimeSpan.FromMinutes(1)}));
});
var app=builder.Build();
await Setup.Initialize(app.Services,app.Lifetime.ApplicationStopping);
app.UseExceptionHandler(error=>error.Run(async c=>{
    var ex=c.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    int status=ex switch{KeyNotFoundException=>404,ArgumentException or JsonException or CsvHelperException or FormatException or BadHttpRequestException=>400,
        PostgresException p when p.SqlState.StartsWith("23")=>400,_=>500};
    await Results.Problem(statusCode:status,title:status==500?"Operation failed":status==404?"Record not found":"Invalid request",detail:ex is ArgumentException?ex.Message:null).ExecuteAsync(c);
}));
app.UseRateLimiter();app.UseAuthentication();app.UseAuthorization();
app.Use(async(c,next)=>{
    c.Response.Headers.CacheControl="no-store";
    if(c.Request.Path.StartsWithSegments("/api")&&!HttpMethods.IsGet(c.Request.Method)&&!HttpMethods.IsHead(c.Request.Method)&&c.Request.Headers["X-PlexInk"]!="admin")
    {await Results.Problem(statusCode:403,title:"Administrative request header required").ExecuteAsync(c);return;}
    await next();
});
app.MapGet("/health",async(DiscoveryDb db,CancellationToken ct)=>await db.Database.CanConnectAsync(ct)?Results.Ok(new{status="healthy"}):Results.StatusCode(503));
app.MapOpenApi().RequireAuthorization("Operator");
var api=app.MapGroup("/api").RequireAuthorization("Operator").RequireRateLimiting("admin");
api.MapGet("/session",()=>new{role="Administrator"});
api.MapGet("/statistics",(Administration a,CancellationToken ct)=>a.Stats(ct));
api.MapGet("/artists",(HttpRequest r,Administration a,CancellationToken ct)=>{
    var f=new ArtistFilter(Q(r,"country"),Q(r,"state"),Q(r,"city"),Int(r,"minLeadScore"),Q(r,"contactMethod"),Q(r,"verificationStatus"),Q(r,"tattooStyle"),
        Date(r,"since"),Q(r,"outreachStatus"),Q(r,"search"),Q(r,"bookingMethod"),Q(r,"independent") is {} b?bool.Parse(b):null,Dec(r,"minConfidence"));
    var (p,s)=Page(r);return a.Artists(f,p,s,Q(r,"sort"),ct);
});
api.MapGet("/artists/{id:guid}",async(Guid id,Administration a,CancellationToken ct)=>Single(await a.Read("select * from artist_directory where artist_id=@p0",ct,id)));
api.MapPatch("/artists/{id:guid}",async(Guid id,ArtistEdit edit,Administration a,CancellationToken ct)=>{await a.Edit(id,edit,ct);return Results.NoContent();});
api.MapGet("/artists/{id:guid}/evidence",(Guid id,Administration a,CancellationToken ct)=>a.Read("""
    select f.*,s.url,s.provider,e.retrieved_at from discovery_evidence f join discovered_entity e on e.id=f.entity_id join discovery_source s on s.id=e.source_id
    join artist member on member.id=e.artist_id where coalesce(member.merged_into,member.id)=@p0 order by last_seen desc limit 1000
    """,ct,id));
api.MapGet("/artists/{id:guid}/verification",(Guid id,Administration a,CancellationToken ct)=>a.Read("select * from verification_history where artist_id=@p0 order by created_at desc limit 200",ct,id));
api.MapGet("/studios/{id:guid}",async(Guid id,Administration a,CancellationToken ct)=>Single(await a.Read("select s.*,array(select artist_id from studio_artist where studio_id=s.id) as artists from studio s where id=@p0",ct,id)));
api.MapGet("/geography/countries",(Administration a,CancellationToken ct)=>a.Read("select * from country order by code",ct));
api.MapGet("/geography/states",(HttpRequest r,Administration a,CancellationToken ct)=>a.Read("select * from state where (@p0::text is null or country_code=@p0) order by name",ct,Q(r,"country")));
api.MapGet("/geography/cities",(HttpRequest r,Administration a,CancellationToken ct)=>{
    var (p,s)=Page(r);
    return a.Read("""
        select * from localities where (@p0::text is null or country_code=@p0) and (@p1::text is null or state_code=@p1) and
        (@p2::text is null or city_name ilike '%'||@p2||'%') and (@p3::text is null or discovery_status=@p3)
        and (@p4::bigint is null or population>=@p4) and (@p5::bigint is null or population<=@p5)
        and (@p6::text is null or municipality_or_county ilike @p6) and (@p7::timestamptz is null or last_discovery_date>=@p7)
        and (@p8::text is null or exists(select 1 from discovery_job j where j.city_id=localities.id and j.provider=@p8))
        order by discovery_priority desc,id limit @p9 offset @p10
        """,ct,Q(r,"country"),Q(r,"state"),Q(r,"city"),Q(r,"status"),Int(r,"minPopulation"),Int(r,"maxPopulation"),Q(r,"municipality"),Date(r,"since")?.UtcDateTime,Q(r,"provider"),s,(long)(p-1)*s);
});
api.MapGet("/geography/coverage",(HttpRequest r,Administration a,CancellationToken ct)=>a.Read("""
    select country_code,state_code,state_name,discovery_status,count(*) as localities,count(last_discovery_date) as searched,
    sum(total_queries_executed) as queries,sum(total_artists_discovered) as artists,count(*) filter(where next_discovery_date<=now()) as due
    from localities where (@p0::text is null or country_code=@p0) group by 1,2,3,4 order by 1,2,4
    """,ct,Q(r,"country")));
api.MapGet("/geography/map",(HttpRequest r,Administration a,CancellationToken ct)=>a.Read("""
    select round(latitude::numeric,0) lat,round(longitude::numeric,0) lon,count(*) as localities,count(last_discovery_date) as searched,
    sum((select count(*) from artist_location a join artist ar on ar.id=a.artist_id where a.city_id=l.id and a.status in ('Claimed','Verified') and ar.merged_into is null)) as artists
    from localities l where latitude is not null and longitude is not null and (@p0::text is null or country_code=@p0) group by 1,2 order by 1,2
    """,ct,Q(r,"country")));
api.MapPost("/discovery/start",async(Scope scope,Campaigns jobs,CancellationToken ct)=>Results.Ok(new{queued=await jobs.Start(scope,ct)}));
api.MapPost("/discovery/estimate",(Scope scope,Campaigns jobs,CancellationToken ct)=>jobs.Estimate(scope,ct));
foreach(var action in new[]{"pause","resume","cancel"}) api.MapPost("/discovery/"+action,(long? id,Campaigns jobs,CancellationToken ct)=>jobs.Control(action,id,ct));
api.MapPost("/discovery/jobs/{id:long}/retry",(long id,Campaigns jobs,CancellationToken ct)=>jobs.Control("retry",id,ct));
api.MapPost("/artists/{id:guid}/enrich-instagram",(Guid id,Enrichment enrichment,CancellationToken ct)=>enrichment.Instagram(id,ct));
api.MapGet("/review/{id:long}",(long id,Administration a,CancellationToken ct)=>a.Read("select e.id,s.url,s.provider,c.model,c.result::text as classification,f.field,f.value from discovered_entity e join discovery_source s on s.id=e.source_id join discovery_evidence f on f.entity_id=e.id left join classification_result c on c.entity_id=e.id where e.id=@p0 order by c.model,f.field",ct,id));
api.MapGet("/discovery/terms",(Preferences prefs,CancellationToken ct)=>prefs.Terms(ct));
api.MapPut("/discovery/terms",async(TermSettings terms,Preferences prefs,CancellationToken ct)=>{await prefs.SetTerms(terms,ct);return Results.NoContent();});
api.MapPut("/providers/{name}",async(string name,ProviderToggle input,Preferences prefs,CancellationToken ct)=>{await prefs.Enable(name,input.Enabled,ct);return Results.NoContent();});
api.MapPost("/geography/cities/{id:long}/rediscovery",async(long id,Rediscovery date,NpgsqlDataSource source,CancellationToken ct)=>{
    await using var db=await source.OpenConnectionAsync(ct);
    if(await db.Run("update city set next_discovery_date=@p1 where id=@p0 and last_discovery_date is not null",ct,id,date.When.UtcDateTime)==0)throw new ArgumentException("Choose a previously searched locality.");
    return Results.NoContent();
});
api.MapPost("/review/{id:long}/classify",async(long id,ReviewDecision decision,Ingestion ingest,NpgsqlDataSource source,CancellationToken ct)=>{
    if(string.IsNullOrWhiteSpace(decision.Evidence)||!Enum.TryParse<PlexInk.Discovery.Domain.EntityType>(decision.EntityType,out var type)||!Enum.IsDefined(type))throw new ArgumentException("Supply an entity type and review evidence.");
    await using var db=await source.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
    var row=(await db.Rows("select s.url,s.provider from discovered_entity e join discovery_source s on s.id=e.source_id where e.id=@p0",ct,id)).SingleOrDefault()??throw new KeyNotFoundException();
    var candidate=new PlexInk.Discovery.Domain.Candidate((string)row["url"]!,decision.Evidence,decision.Name,decision.Instagram,EntityType:type,CityId:decision.CityId);
    var result=await ingest.Apply(db,candidate,(string)row["provider"]!,ct);
    await db.Run("update discovered_entity set reviewed=true,artist_id=@p1,entity_type=@p2 where id=@p0",ct,id,result.ArtistId,type.ToString());
    await tx.CommitAsync(ct);return Results.Ok(result);
});
api.MapGet("/providers",async(Campaigns jobs,Administration a,CancellationToken ct)=>new{enabled=jobs.Providers,accounts=await a.Read("select p.*,c.unit_usd,c.monthly_limit from discovery_provider p left join provider_cost c on c.provider=p.name order by name",ct)});
api.MapGet("/providers/usage",(Administration a,CancellationToken ct)=>a.Read("select provider,created_at::date as day,count(*) as requests,sum(reserved_usd) as cost from provider_usage group by 1,2 order by day desc limit 200",ct));
api.MapGet("/metrics",async(Administration a,CancellationToken ct)=>Single(await a.Read("""
    with q as (select sum(candidates) as candidates,sum(duplicates) as duplicates,count(*) as queries from discovery_query),
    u as (select coalesce(sum(reserved_usd),0) as cost from provider_usage),
    a as (select count(*) filter(where verification_status='Verified') as verified,
    count(*) filter(where not do_not_contact and verification_status<>'Rejected' and (business_email is not null or business_phone is not null or instagram_username is not null or business_whatsapp is not null)) as usable from artist_directory)
    select q.*,u.cost,a.*,u.cost/nullif(q.candidates,0) as cost_per_candidate,u.cost/nullif(a.verified,0) as cost_per_verified,u.cost/nullif(a.usable,0) as cost_per_contact,
    (select count(*) from discovered_entity where entity_type='Unknown') as unresolved from q,u,a
    """,ct)));
api.MapGet("/budget",async(Administration a,CancellationToken ct)=>Single(await a.Read("""
    select b.daily,b.monthly,coalesce(sum(reserved_usd) filter(where created_at>=current_date),0) as daily_used,
    coalesce(sum(reserved_usd) filter(where created_at>=date_trunc('month',now())),0) as monthly_used from budget_configuration b left join provider_usage on created_at>=date_trunc('month',now()) group by b.id
    """,ct)));
api.MapPut("/budget",async(BudgetInput input,NpgsqlDataSource ds,CancellationToken ct)=>{
    if(input.Daily<0||input.Monthly<0) throw new ArgumentException("Limits must be nonnegative.");
    await using var db=await ds.OpenConnectionAsync(ct);await db.Run("update budget_configuration set daily=@p0,monthly=@p1 where id=1",ct,input.Daily,input.Monthly);return Results.NoContent();
});
foreach(var action in new[]{"merge","reject","undo"}) api.MapPost("/duplicates/{id:long}/"+action,async(long id,Administration a,CancellationToken ct)=>{await a.Duplicate(id,action,ct);return Results.NoContent();});
foreach(var format in new[]{"csv","json","txt"}) api.MapPost("/imports/"+format,async(HttpRequest request,Imports imports,CancellationToken ct)=>new{imported=await imports.Read(request.Body,format,ct)});
api.MapPost("/exports",async(ExportRequest body,Exports exports,CancellationToken ct)=>Results.Accepted(value:new{id=await exports.Enqueue(body,ct)}));
api.MapGet("/exports/kinds",()=>Exports.Kinds);
api.MapGet("/exports/{id:guid}/download",async(Guid id,Administration a,Exports exports,CancellationToken ct)=>{
    var rows=await a.Read("select file_name from export_history h where job_id=@p0 and not exists(select 1 from suppression_version v where not pg_visible_in_snapshot(v.changed_xid,h.snapshot::pg_snapshot)) and not exists(select 1 from suppression_entry s where not pg_visible_in_snapshot(s.change_xid,h.snapshot::pg_snapshot))",ct,id);
    if(rows.Count==0) return Results.Problem(statusCode:409,title:"Generate a current export before downloading.");
    var name=(string)rows[0]["file_name"]!;return Results.File(Path.GetFullPath(exports.PathFor(id,name)),"text/csv; charset=utf-8",name);
});
api.MapPatch("/outreach/{artistId:guid}",async(Guid artistId,OutreachUpdate body,Administration a,CancellationToken ct)=>{await a.Outreach(artistId,body,ct);return Results.NoContent();});
api.MapPost("/outreach/bulk",async(BulkOutreach body,Administration a,CancellationToken ct)=>{
    if(body.ArtistIds.Length is <1 or >500)throw new ArgumentException("Select 1–500 artists.");
    foreach(var id in body.ArtistIds.Distinct())await a.Outreach(id,body.Update,ct);
    return Results.Ok(new{updated=body.ArtistIds.Distinct().Count()});
});
api.MapPost("/outreach/import",async(HttpRequest request,Imports i,CancellationToken ct)=>new{updated=await i.Outreach(request.Body,ct)});
api.MapPost("/suppression",async(Suppress input,Administration a,CancellationToken ct)=>{await a.Outreach(input.ArtistId,new("DoNotContact",input.Reason),ct);return Results.NoContent();});
api.MapGet("/outreach/{id:guid}/history",(Guid id,Administration a,CancellationToken ct)=>a.Read("select * from outreach_history where artist_id=@p0 order by created_at desc limit 200",ct,id));
foreach(var (path,sql) in new Dictionary<string,string>{
    ["/studios"]="select s.*,l.city_name,l.state_name,l.country_code,array(select artist_id from studio_artist where studio_id=s.id) as artists from studio s left join lateral(select c.* from studio_location sl join localities c on c.id=sl.city_id where sl.studio_id=s.id order by c.id limit 1)l on true order by s.name,s.id",
    ["/discovery/jobs"]="select j.*,l.city_name,l.state_code,l.country_code from discovery_job j join localities l on l.id=j.city_id order by j.created_at desc,j.id",
    ["/discovery/queries"]="select q.*,j.provider,l.city_name from discovery_query q join discovery_job j on j.id=q.job_id join city l on l.id=j.city_id order by q.id desc",
    ["/duplicates"]="select d.*,a.artist_name as left_name,b.artist_name as right_name from duplicate_candidate d join artist a on a.id=d.left_id join artist b on b.id=d.right_id order by d.id desc",
    ["/outreach"]="select o.*,a.artist_name,a.instagram_username,a.lead_score,a.do_not_contact from outreach_status o join artist_directory a on a.artist_id=o.artist_id order by o.next_follow_up nulls last,a.lead_score desc,o.artist_id",
    ["/suppression"]="select * from suppression_entry order by created_at desc,identity_key",
    ["/exports"]="select j.*,h.rows,h.file_name,h.completed_at from export_job j left join export_history h on h.job_id=j.id order by j.created_at desc,j.id",
    ["/review"]="select e.id,e.entity_type,e.retrieved_at,s.url,s.provider from discovered_entity e join discovery_source s on e.source_id=s.id where e.artist_id is null and e.studio_id is null and not reviewed order by e.id desc"})
    api.MapGet(path,(HttpRequest r,Administration a,CancellationToken ct)=>{var(p,s)=Page(r);return a.Read(sql+" limit @p0 offset @p1",ct,s,(long)(p-1)*s);});
await app.RunAsync();
static string? Q(HttpRequest r,string k)=>r.Query.TryGetValue(k,out var v)&&!string.IsNullOrWhiteSpace(v)?v.ToString():null;
static int? Int(HttpRequest r,string k)=>Q(r,k) is {} v?int.Parse(v):null;
static decimal? Dec(HttpRequest r,string k)=>Q(r,k) is {} v?decimal.Parse(v,System.Globalization.CultureInfo.InvariantCulture):null;
static DateTimeOffset? Date(HttpRequest r,string k)=>Q(r,k) is {} v?DateTimeOffset.Parse(v,System.Globalization.CultureInfo.InvariantCulture):null;
static (int,int) Page(HttpRequest r){int page=Int(r,"page")??1,size=Int(r,"pageSize")??50;if(page<1||size is <1 or >200) throw new ArgumentException("Invalid page or page size (1–200).");return(page,size);}
static IResult Single(List<Dictionary<string,object?>> rows)=>rows.Count==0?Results.NotFound():Results.Ok(rows[0]);
record BulkOutreach(Guid[] ArtistIds,OutreachUpdate Update);
record BudgetInput(decimal Daily,decimal Monthly);
record Suppress(Guid ArtistId,string? Reason);

record Rediscovery(DateTimeOffset When);
record ReviewDecision(string EntityType,string Evidence,string? Name=null,string? Instagram=null,long? CityId=null);
public partial class Program {}
