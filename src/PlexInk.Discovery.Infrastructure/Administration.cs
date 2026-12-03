using System.Globalization;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;
using Npgsql;
using PlexInk.Discovery.Application;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public sealed record OutreachUpdate(string Status,string? Notes=null,DateTimeOffset? NextFollowUp=null,DateTimeOffset? LastContactDate=null);
public sealed record ArtistEdit(string? ArtistName=null,string? ProfessionalAlias=null,string? VerificationStatus=null,string? Evidence=null,long? CityId=null,string? InstagramUsername=null,string? LocationStatus=null,long? StateId=null,long? MunicipalityId=null);
public sealed class Administration(NpgsqlDataSource data)
{
    public async Task<List<Dictionary<string,object?>>> Read(string sql,CancellationToken ct,params object?[] args)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        return await db.Rows(sql,ct,args);
    }
    public async Task<List<Dictionary<string,object?>>> Artists(ArtistFilter filter,int page,int size,string? sort,CancellationToken ct)
    {
        var (predicate,args)=DirectoryQuery.Build(filter);
        var order=sort switch{"name"=>"artist_name nulls last","newest"=>"first_discovered_at desc",_=>"lead_score desc"};
        return await Read($"select * from artist_directory where {predicate} order by {order},artist_id limit @p{args.Length} offset @p{args.Length+1}",ct,[..args,size,(long)(page-1)*size]);
    }
    public async Task Edit(Guid id,ArtistEdit edit,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(edit.Evidence)) throw new ArgumentException("Describe the evidence for this edit.");
        if(edit.VerificationStatus is not(null or "Verified" or "Unverified" or "Rejected")) throw new ArgumentException("Unknown verification status.");
        await using var db=await data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await db.Run("select pg_advisory_xact_lock(849201)",ct);
        if(await db.Run("""
            update artist set artist_name=coalesce(@p1,artist_name),professional_alias=coalesce(@p2,professional_alias),
            verification_status=coalesce(@p3,verification_status),requires_manual_review=case when @p3='Verified' then false else requires_manual_review end,
            last_verified_at=case when @p3='Verified' then now() else last_verified_at end,
            geographic_confidence=case when @p4::bigint is not null then 1 else geographic_confidence end where id=@p0 and merged_into is null
            """,ct,id,edit.ArtistName,edit.ProfessionalAlias,edit.VerificationStatus,edit.CityId)==0) throw new KeyNotFoundException();
        if(edit.LocationStatus is not(null or "Verified" or "Historical" or "Rejected" or "Claimed"))throw new ArgumentException("Invalid location status.");
        if(edit.CityId.HasValue)
            await db.Run("insert into artist_location(artist_id,city_id,status) values(@p0,@p1,@p2) on conflict(artist_id,city_id) do update set status=excluded.status",ct,id,edit.CityId,edit.LocationStatus??"Verified");
        if(edit.StateId.HasValue)
        {
            if(edit.MunicipalityId!=null&&!await db.One<bool>("select exists(select 1 from municipality where id=@p0 and state_id=@p1)",ct,edit.MunicipalityId,edit.StateId))
                throw new ArgumentException("Municipality belongs to a different state.");
            await db.Run("insert into artist_region(artist_id,state_id,municipality_id,evidence) values(@p0,@p1,@p2,@p3) on conflict(artist_id,state_id) do update set municipality_id=excluded.municipality_id,evidence=excluded.evidence,verified_at=now()",ct,id,edit.StateId,edit.MunicipalityId,edit.Evidence);
        }
        if(edit.CityId.HasValue||edit.StateId.HasValue)
            await db.Run("update artist set geographic_confidence=case when exists(select 1 from artist_region where artist_id=@p0) or exists(select 1 from artist_location where artist_id=@p0 and status='Verified') then 1 else null end where id=@p0",ct,id);
        if(edit.InstagramUsername!=null)
        {
            string ig=Rules.Instagram("@"+edit.InstagramUsername.TrimStart('@'))??throw new ArgumentException("Invalid handle.");
            var owner=await db.One<Guid?>("select artist_id from artist_identity where identity_key=@p0",ct,"ig:"+ig);
            if(owner!=null&&owner!=id) throw new ArgumentException("Handle belongs to another record. Review a duplicate first.");
            await db.Run("""
                update artist_social_profile set active=false where artist_id=@p0 and platform='Instagram';
                insert into artist_social_profile(artist_id,platform,username,url) values(@p0,'Instagram',@p1,@p2)
                on conflict(platform,username) do update set active=true where artist_social_profile.artist_id=excluded.artist_id;
                insert into artist_identity values(@p3,@p0) on conflict do nothing
                """,ct,id,ig,$"https://www.instagram.com/{ig}/","ig:"+ig);
        }
        await db.Run("insert into verification_history(artist_id,status,evidence) values(@p0,@p1,@p2)",ct,id,edit.VerificationStatus??"Edited",JsonData.Write(edit));
        await tx.CommitAsync(ct);
    }
    public async Task Outreach(Guid id,OutreachUpdate update,CancellationToken ct)
    {
        if(!Enum.TryParse<OutreachState>(update.Status,false,out var state)||state.ToString()!=update.Status) throw new ArgumentException("Invalid outreach status.");
        await using var db=await data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await db.Run("select pg_advisory_xact_lock(849201)",ct);
        if(!await db.One<bool>("select true from artist where id=@p0 and merged_into is null for update",ct,id)) throw new KeyNotFoundException();
        if(state!=OutreachState.DoNotContact && await db.One<bool>("select do_not_contact from artist_directory where artist_id=@p0",ct,id))
            throw new ArgumentException("This artist has a permanent suppression.");
        if(state==OutreachState.DoNotContact)
            await db.Run("""
                insert into suppression_entry(identity_key,artist_id,reason) select identity_key,@p0,@p1 from artist_identity where artist_id=@p0 on conflict do nothing;
                insert into suppression_entry(identity_key,artist_id,reason) select contact_key(c.kind,c.value),@p0,@p1 from artist_contact c join artist a on a.id=c.artist_id where coalesce(a.merged_into,a.id)=@p0 and kind in('Phone','Email','WhatsApp') on conflict do nothing;
                insert into suppression_entry(identity_key,artist_id,reason) values('artist:'||@p0::text,@p0,@p1) on conflict do nothing
                """,ct,id,update.Notes);
        await db.Run("""
            insert into outreach_status(artist_id,status,notes,next_follow_up,last_contact_date) values(@p0,@p1,@p2,@p3,@p4)
            on conflict(artist_id) do update set status=excluded.status,notes=coalesce(excluded.notes,outreach_status.notes),
            next_follow_up=excluded.next_follow_up,last_contact_date=coalesce(excluded.last_contact_date,outreach_status.last_contact_date);
            insert into outreach_history(artist_id,status,notes) values(@p0,@p1,@p2);
            update artist set updated_at=now() where id=@p0
            """,ct,id,update.Status,update.Notes,update.NextFollowUp?.UtcDateTime,update.LastContactDate?.UtcDateTime??(state==OutreachState.Contacted?DateTime.UtcNow:null));
        await tx.CommitAsync(ct);
    }
    public async Task Duplicate(long id,string action,CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await db.Run("select pg_advisory_xact_lock(849201)",ct);
        var row=(await db.Rows("select * from duplicate_candidate where id=@p0 for update",ct,id)).SingleOrDefault()??throw new KeyNotFoundException();
        string status=(string)row["status"]!;
        if(action=="undo"&&status=="Merged")
            await db.Run("""
                update artist set merged_into=null where id=@p1; update artist set updated_at=now() where id=@p2;
                update merge_history set undone_at=now() where candidate_id=@p0 and undone_at is null;
                update duplicate_candidate set status='Pending' where id=@p0
                """,ct,id,row["right_id"],row["left_id"]);
        else if(action=="reject"&&status=="Pending") await db.Run("update duplicate_candidate set status='Rejected' where id=@p0",ct,id);
        else if(action=="merge"&&status=="Pending")
        {
            if(await db.One<bool>("select exists(select 1 from artist where (id in(@p0,@p1) and merged_into is not null) or merged_into=@p1)",ct,row["left_id"],row["right_id"]))
                throw new ArgumentException("Resolve existing merge groups first.");
            await db.Run("""
                update artist set merged_into=@p2 where id=@p1; update artist set updated_at=now() where id=@p2;
                update duplicate_candidate set status='Merged' where id=@p0;
                insert into merge_history(candidate_id,from_id,to_id) values(@p0,@p1,@p2)
                """,ct,id,row["right_id"],row["left_id"]);
        }
        else throw new ArgumentException("Action conflicts with current duplicate status.");
        await tx.CommitAsync(ct);
    }
    public async Task<object> Stats(CancellationToken ct)=>(await Read("""
        select count(*) as total_artists,count(*) filter(where verification_status='Verified') as verified_artists,
        count(*) filter(where first_discovered_at>=current_date) as today,count(*) filter(where first_discovered_at>=date_trunc('week',now())) as this_week,
        count(*) filter(where country_code='US') as us,count(*) filter(where country_code='MX') as mx,
        count(instagram_username) as instagram_profiles,count(business_email) as business_emails,count(business_phone) as business_phones,
        (select count(*) from studio) as studios,(select count(*) from city) as localities,(select count(*) from city where last_discovery_date is not null) as searched,
        (select count(*) from discovery_job where status='Processing') as active_jobs,(select count(*) from discovery_job where status='Dead') as failed_jobs,
        (select count(*) from merge_history where undone_at is null) as merged,(select coalesce(sum(reserved_usd),0) from provider_usage) as spending,
        (select coalesce(sum(reserved_usd),0) from provider_usage)/nullif(count(*),0) as cost_per_artist from artist_directory
        """,ct)).Single();
}
public sealed class Imports(Ingestion ingest,Administration admin,Websites websites,NpgsqlDataSource data)
{
    static CsvReader Csv(TextReader reader)=>new(reader,new CsvConfiguration(CultureInfo.InvariantCulture){
        PrepareHeaderForMatch=a=>a.Header.Replace("_","").ToLowerInvariant(),MaxFieldSize=16384});
    public async Task<long> Read(Stream input,string format,CancellationToken ct)
    {
        long count=0;
        async Task Save(Candidate c)
        {
            await ingest.Import(c,"Manual",ct);
            await using var db=await data.OpenConnectionAsync(ct);
            await websites.Seed(db,c.Website??c.SourceUrl,0,ct);count++;
        }
        if(format=="json")
        {
            await foreach(var c in JsonSerializer.DeserializeAsyncEnumerable<Candidate>(input,JsonData.Options,ct))
                await Save(c??throw new ArgumentException("Null candidate."));
        }
        else if(format=="csv")
        {
            using var reader=new StreamReader(input,leaveOpen:true);using var csv=Csv(reader);
            if(!await csv.ReadAsync()) return 0;
            csv.ReadHeader();
            var names=typeof(Candidate).GetProperties().ToDictionary(p=>p.Name,StringComparer.OrdinalIgnoreCase);
            while(await csv.ReadAsync())
            {
                var values=new Dictionary<string,object?>();
                for(int i=0;i<csv.HeaderRecord!.Length;i++)
                {
                    var key=csv.HeaderRecord[i].Replace("_","").ToLowerInvariant() switch{
                        "instagramusername" or "instagramurl"=>"Instagram","websiteurl"=>"Website",var k=>k};
                    if(!names.TryGetValue(key,out var prop)||string.IsNullOrWhiteSpace(csv.GetField(i))) continue;
                    string value=csv.GetField(i)!;
                    values[prop.Name]=prop.PropertyType==typeof(bool?)?bool.Parse(value):prop.PropertyType==typeof(long?)?long.Parse(value,CultureInfo.InvariantCulture):
                        prop.PropertyType==typeof(string[])?value.Split('|',StringSplitOptions.TrimEntries):value;
                }
                await Save(JsonSerializer.Deserialize<Candidate>(JsonData.Write(values),JsonData.Options)??throw new ArgumentException("Invalid CSV row."));
            }
        }
        else if(format=="txt")
        {
            using var r=new StreamReader(input,leaveOpen:true);
            while(await r.ReadLineAsync(ct) is {} line)
            {
                if(string.IsNullOrWhiteSpace(line)) continue;
                var name=Rules.Instagram(line)??Rules.Instagram("@"+line.Trim());
                var url=name==null?Rules.Url(line.Trim()):$"https://www.instagram.com/{name}/";
                await Save(new(url??throw new ArgumentException("Invalid seed URL or handle."),Instagram:name==null?null:"@"+name));
            }
        }
        else throw new ArgumentException("Supported formats are CSV, JSON arrays and TXT.");
        return count;
    }
    public async Task<long> Outreach(Stream input,CancellationToken ct)
    {
        using var reader=new StreamReader(input,leaveOpen:true);using var csv=Csv(reader);
        long count=0;if(!await csv.ReadAsync()) return 0;csv.ReadHeader();
        while(await csv.ReadAsync())
        {
            csv.TryGetField<string>("notes",out var notes);
            csv.TryGetField<DateTimeOffset?>("next_follow_up",out var next);
            csv.TryGetField<DateTimeOffset?>("last_contact_date",out var last);
            await admin.Outreach(csv.GetField<Guid>("artist_id"),new(csv.GetField("status")!,notes,next,last),ct);count++;
        }
        return count;
    }
}
