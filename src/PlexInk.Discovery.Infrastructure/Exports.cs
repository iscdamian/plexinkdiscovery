using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CsvHelper;
using Microsoft.Extensions.Options;
using Npgsql;
using PlexInk.Discovery.Application;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public sealed record ArtistFilter(string? Country=null,string? State=null,string? City=null,int? MinLeadScore=null,
    string? ContactMethod=null,string? VerificationStatus=null,string? TattooStyle=null,DateTimeOffset? Since=null,string? OutreachStatus=null,
    string? Search=null,string? BookingMethod=null,bool? Independent=null,decimal? MinConfidence=null);
public sealed record ExportRequest(string Kind="tattoo_artists_all",ArtistFilter? Filters=null,bool Incremental=false,bool Bom=false);
public static class DirectoryQuery
{
    public static (string Sql,object?[] Args) Build(ArtistFilter f)
    {
        var where=new List<string>{"true"};var args=new List<object?>();
        void Add(string clause,object value){where.Add(clause.Replace("?", "@p"+args.Count));args.Add(value);}
        if(f.Country!=null) Add("country_code=any(?)",f.Country.ToUpperInvariant().Split(',',StringSplitOptions.TrimEntries));
        if(f.State!=null) Add("(state=? or state_code=?)",f.State);
        if(f.City!=null) Add("lower(city)=lower(?)",f.City);
        if(f.MinLeadScore is <0 or >100||f.MinConfidence is <0 or >1) throw new ArgumentException("Score or confidence outside range.");
        if(f.MinLeadScore!=null) Add("lead_score>=?",f.MinLeadScore);
        if(f.MinConfidence!=null) Add("classification_confidence>=?",f.MinConfidence);
        if(f.ContactMethod!=null) where.Add(f.ContactMethod.ToLowerInvariant() switch{"email"=>"business_email is not null","phone"=>"business_phone is not null","instagram"=>"instagram_username is not null","whatsapp"=>"business_whatsapp is not null",_=>throw new ArgumentException("Invalid contact method.")});
        if(f.VerificationStatus!=null) Add("verification_status=?",f.VerificationStatus);
        if(f.TattooStyle!=null) Add("lower(?)=any(string_to_array(lower(tattoo_styles),' | '))",f.TattooStyle);
        if(f.Since!=null) Add("first_discovered_at>=?",f.Since.Value.UtcDateTime);
        if(f.OutreachStatus!=null) Add("outreach_status=?",f.OutreachStatus);
        if(f.Search!=null) Add("(artist_name ilike ? or professional_alias ilike ? or instagram_username ilike ?)", "%"+f.Search+"%");
        if(f.BookingMethod!=null) Add("booking_method=?",f.BookingMethod);
        if(f.Independent!=null) Add("is_independent=?",f.Independent);
        return (string.Join(" and ",where),args.ToArray());
    }
}
public sealed class Exports(NpgsqlDataSource data,IOptions<DiscoveryOptions> settings)
{
    public const string Header="artist_id,artist_name,professional_alias,instagram_username,instagram_url,country,country_code,state,city,municipality_or_county,studio_name,is_independent,tattoo_styles,website_url,booking_url,booking_method,business_email,business_phone,business_whatsapp,facebook_url,tiktok_url,preferred_language,followers_count,accepting_bookings,existing_booking_software,lead_score,classification_confidence,geographic_confidence,verification_status,discovery_source,source_url,first_discovered_at,last_verified_at,outreach_status,do_not_contact";
    static readonly Dictionary<string,string> Segments=new(){
        ["all"]="true",["us"]="country_code='US'",["mx"]="country_code='MX'",["verified"]="verification_status='Verified'",
        ["with_email"]="business_email is not null",["with_phone"]="business_phone is not null",
        ["instagram_only"]="instagram_username is not null and business_email is null and business_phone is null and website_url is null and business_whatsapp is null and booking_url is null and facebook_url is null and tiktok_url is null",
        ["high_priority"]="lead_score>=75",["independent"]="is_independent",["accepting_bookings"]="accepting_bookings",["not_contacted"]="outreach_status='NotContacted'"};
    public static readonly string[] Kinds=[..Segments.Keys.Select(k=>"tattoo_artists_"+k),"tattoo_studios_all","tattoo_studios_us","tattoo_studios_mx","geographic_coverage","discovery_costs"];
    public string PathFor(Guid id,string name)=>Path.Combine(settings.Value.ExportDirectory,id.ToString(),name);
    public async Task<Guid> Enqueue(ExportRequest request,CancellationToken ct)
    {
        if(!Kinds.Contains(request.Kind)) throw new ArgumentException("Unknown export type.");
        if(!request.Kind.StartsWith("tattoo_artists_")&&(request.Filters!=null||request.Incremental)) throw new ArgumentException("Custom and incremental filters apply to artist exports.");
        DirectoryQuery.Build(request.Filters??new());
        await using var db=await data.OpenConnectionAsync(ct);
        var scope=JsonData.Hash(request.Kind+"|"+JsonData.Write(request.Filters??new()));
        return await db.One<Guid>("insert into export_job(kind,filters,scope) values(@p0,@p1::jsonb,@p2) returning id",ct,request.Kind,JsonData.Write(request),scope);
    }
    public async Task<bool> Generate(CancellationToken ct,Guid? only=null)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        // Session lock precedes the snapshot. A process crash automatically releases it.
        if(!await db.One<bool>("select pg_try_advisory_lock(849203)",ct)) return false;
        Guid id=default;
        string? temp=null;
        try
        {
            await using var tx=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
            var jobs=await db.Rows("select id,kind,filters::text,scope from export_job where status='Queued' and (@p0::uuid is null or id=@p0) order by created_at,id limit 1 for update",ct,only);
            if(jobs.Count==0) return false;
            var job=jobs[0];id=(Guid)job["id"]!;
            var req=JsonSerializer.Deserialize<ExportRequest>((string)job["filters"]!,JsonData.Options)!;
            var (predicate,args)=DirectoryQuery.Build(req.Filters??new());
            var watermark=await db.One<DateTime>("select transaction_timestamp()",ct);
            var snapshot=await db.One<string>("select pg_current_snapshot()::text",ct);
            string query;
            if(req.Kind.StartsWith("tattoo_artists_"))
            {
                query=$"select {Header} from exportable_artists where {Segments[req.Kind["tattoo_artists_".Length..]]} and {predicate}";
                if(req.Incremental)
                {
                    var previous=await db.One<string?>("select h.snapshot from export_history h join export_job j on j.id=h.job_id where j.scope=@p0 order by h.completed_at desc limit 1",ct,job["scope"]);
                    if(previous!=null)
                    {
                        query+=$" and exists(select 1 from artist a where a.id=artist_id and not pg_visible_in_snapshot(a.change_xid,@p{args.Length}::pg_snapshot))";
                        args=[..args,previous];
                    }
                }
                query+=" order by artist_id";
            }
            else if(req.Kind.StartsWith("tattoo_studios_"))
            {
                query="select s.id,s.name,s.website_url,s.instagram_username,l.country_code,l.state_name,l.city_name,s.source_url from studio s left join studio_location sl on sl.studio_id=s.id left join localities l on l.id=sl.city_id";
                if(!req.Kind.EndsWith("_all")){query+=" where l.country_code=@p0";args=[req.Kind[^2..].ToUpperInvariant()];}
                query+=" order by s.id,l.id";
            }
            else query=req.Kind=="geographic_coverage"?"select * from localities order by id":"select provider,created_at::date as day,count(*) as requests,sum(reserved_usd) as reserved_usd from provider_usage group by provider,created_at::date order by day,provider";
            var name=req.Kind+".csv";var file=PathFor(id,name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            temp=file+".partial";
            long rows=0;
            await using(var cmd=db.Command(query,args))
            {
                cmd.CommandTimeout=0;
                await using var r=await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess,ct);
                await using var writer=new StreamWriter(temp,false,new UTF8Encoding(req.Bom),65536);
                await using var csv=new CsvWriter(writer,CultureInfo.InvariantCulture);
                for(int i=0;i<r.FieldCount;i++) csv.WriteField(r.GetName(i));
                await csv.NextRecordAsync();
                while(await r.ReadAsync(ct))
                {
                    for(int i=0;i<r.FieldCount;i++)
                    {
                        var v=r.GetValue(i);
                        csv.WriteField(v switch{DBNull=>"",DateTime t=>t.ToUniversalTime().ToString("O"),string s=>Rules.CsvSafe(s),bool b=>b?"true":"false",_=>Convert.ToString(v,CultureInfo.InvariantCulture)});
                    }
                    await csv.NextRecordAsync();rows++;
                }
            }
            File.Move(temp,file,true);
            await db.Run("insert into export_history(job_id,file_name,rows,watermark,snapshot) values(@p0,@p1,@p2,@p3,@p4); update export_job set status='Completed' where id=@p0",ct,id,name,rows,watermark,snapshot);
            await tx.CommitAsync(ct);
            return true;
        }
        catch(Exception ex) when(!ct.IsCancellationRequested && id!=default)
        {
            await db.Run("update export_job set status='Failed',error=@p1 where id=@p0",ct,id,ex.GetType().Name);
            throw;
        }
        finally
        {
            if(temp!=null) File.Delete(temp);
            await db.Run("select pg_advisory_unlock(849203)",CancellationToken.None);
        }
    }
    public async Task AutoSchedule(CancellationToken ct)
    {
        if(!settings.Value.AutoExport) return;
        await using var db=await data.OpenConnectionAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        if(!await db.One<bool>("select pg_try_advisory_xact_lock(849204)",ct)) return;
        if(await db.One<bool>("select exists(select 1 from system_configuration where key='lastAutoExport' and (value#>>'{}')::timestamptz>now()-make_interval(hours=>@p0))",ct,settings.Value.AutoExportIntervalHours)) return;
        foreach(string kind in Kinds)
            await db.Run("insert into export_job(kind,filters,scope) values(@p0,@p1::jsonb,@p2)",ct,kind,JsonData.Write(new ExportRequest(kind)),JsonData.Hash(kind+"|"+JsonData.Write(new ArtistFilter())));
        await db.Run("insert into system_configuration values('lastAutoExport',to_jsonb(now())) on conflict(key) do update set value=excluded.value",ct);
        await tx.CommitAsync(ct);
    }
}
