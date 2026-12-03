using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Npgsql;
using PlexInk.Discovery.Application;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public static class JsonData
{
    public static readonly JsonSerializerOptions Options=new(JsonSerializerDefaults.Web){Converters={new JsonStringEnumConverter()}};
    public static string Write<T>(T value)=>JsonSerializer.Serialize(value,Options);
    public static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
public sealed record Observation(long EntityId,Guid? ArtistId,bool NewArtist,bool NewEntity=false);
public sealed class Ingestion(NpgsqlDataSource source,IOptions<DiscoveryOptions> settings)
{
    public async Task<Observation> Import(Candidate candidate,string provider,CancellationToken ct)
    {
        await using var db=await source.OpenConnectionAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        var result=await Apply(db,candidate,provider,ct);
        await tx.CommitAsync(ct);
        return result;
    }
    // Caller owns the transaction. All identity writes share one lock, including manual review.
    public async Task<Observation> Apply(NpgsqlConnection db,Candidate input,string provider,CancellationToken ct)
    {
        var url=Rules.Url(input.SourceUrl)??throw new ArgumentException("A public HTTP(S) source URL is required.");
        var ig=Rules.Instagram(input.Instagram)??(input.Instagram!=null?Rules.Instagram("@"+input.Instagram):null)??Rules.Instagram(url);
        var website=Rules.Url(input.Website);
        var type=input.EntityType??Rules.Classify(input.Description);
        if(!Enum.IsDefined(type)) throw new ArgumentException("Invalid entity type.");
        var c=input with {SourceUrl=url,Website=website,Instagram=ig,BusinessEmail=MailAddress.TryCreate(input.BusinessEmail??"",out var mail)&&mail.Address==input.BusinessEmail?mail.Address:null,
            BookingUrl=Rules.Url(input.BookingUrl),PortfolioUrl=Rules.Url(input.PortfolioUrl),ContactPage=Rules.Url(input.ContactPage)};
        var keys=new List<string>();
        if(ig!=null) keys.Add("ig:"+ig);
        if(!string.IsNullOrWhiteSpace(input.ExternalId)) keys.Add("ext:"+provider+":"+input.ExternalId);
        if(website!=null && Rules.IsArtist(type)) keys.Add("web:"+website.TrimEnd('/'));
        var subject=keys.FirstOrDefault()??"source:"+JsonData.Hash(url+"|"+Rules.Fold(input.ArtistName));
        await db.Run("select pg_advisory_xact_lock(849201)",ct);
        var sourceId=await db.One<long>("insert into discovery_source(provider,url) values(@p0,@p1) on conflict(provider,url) do update set provider=excluded.provider returning id",ct,provider,url);
        var saved=(await db.Rows("insert into discovered_entity(source_id,subject_key,entity_type) values(@p0,@p1,@p2) on conflict(source_id,subject_key) do update set retrieved_at=now() returning id,(xmax=0) as fresh",ct,sourceId,subject,type.ToString())).Single();
        var entity=(long)saved["id"]!;bool newEntity=(bool)saved["fresh"]!;
        var fields=JsonSerializer.SerializeToElement(c,JsonData.Options);
        foreach(var f in fields.EnumerateObject().Where(f=>f.Value.ValueKind!=JsonValueKind.Null))
        {
            string value=f.Value.ToString();
            if(value.Length>400) value=value[..400];
            await db.Run("insert into discovery_evidence(entity_id,field,value) values(@p0,@p1,@p2) on conflict(entity_id,field,value) do update set last_seen=now()",ct,entity,f.Name,value);
        }
        var confidence=type==EntityType.Unknown?0m:provider=="Manual"&&input.EntityType.HasValue?.95m:.80m;
        await db.Run("insert into classification_result values(@p0,@p1,'rules-v1',@p2::jsonb) on conflict do nothing",ct,entity,JsonData.Hash(fields.ToString()),JsonData.Write(new{entityType=type.ToString(),confidence}));
        if(type==EntityType.TattooStudio)
        {
            var studio=await db.One<Guid>("insert into studio(identity_key,name,website_url,instagram_username,source_url) values(@p0,@p1,@p2,@p3,@p4) on conflict(identity_key) do update set name=coalesce(excluded.name,studio.name) returning id",ct,subject,c.StudioName??c.ArtistName,website,ig,url);
            await db.Run("update discovered_entity set studio_id=@p1 where id=@p0",ct,entity,studio);
            if(c.CityId!=null) await db.Run("insert into studio_location values(@p0,@p1) on conflict do nothing",ct,studio,c.CityId);
        }
        if(!Rules.IsArtist(type)) return new(entity,null,false,newEntity);
        if(keys.Count==0 && string.IsNullOrWhiteSpace(c.ArtistName)) return new(entity,null,false,newEntity);
        keys.Add("observation:"+entity);
        var matches=await db.Rows("select distinct coalesce(a.merged_into,a.id) as id from artist_identity k join artist a on a.id=k.artist_id where k.identity_key=any(@p0) order by id",ct,(object)keys.ToArray());
        if(matches.Count>1)
        {
            foreach(var other in matches.Skip(1)) await Pair(db,(Guid)matches[0]["id"]!,(Guid)other["id"]!,"Conflicting identity keys",ct);
            return new(entity,null,false,newEntity);
        }
        var fresh=matches.Count==0;
        var artist=fresh?await db.One<Guid>("insert into artist(entity_type,classification_confidence) values(@p0,@p1) returning id",ct,type.ToString(),confidence):(Guid)matches[0]["id"]!;
        await db.Run("""
            update artist set artist_name=coalesce(artist_name,@p1),professional_alias=coalesce(professional_alias,@p2),website_url=coalesce(website_url,@p3),
            booking_method=coalesce(@p4,booking_method),booking_url=coalesce(booking_url,@p5),is_independent=coalesce(@p6::boolean,is_independent),
            accepting_bookings=coalesce(@p7::boolean,accepting_bookings),existing_booking_software=coalesce(existing_booking_software,@p8),
            preferred_language=coalesce(preferred_language,@p9),portfolio_url=coalesce(portfolio_url,@p10),updated_at=clock_timestamp() where id=@p0
            """,ct,artist,c.ArtistName,c.ProfessionalAlias,website,c.BookingMethod,c.BookingUrl,c.IsIndependent,c.AcceptingBookings,c.ExistingBookingSoftware,c.PreferredLanguage,c.PortfolioUrl);
        await db.Run("update discovered_entity set artist_id=@p0,entity_type=@p2 where id=@p1",ct,artist,entity,type.ToString());
        foreach(string key in keys) await db.Run("insert into artist_identity values(@p0,@p1) on conflict do nothing",ct,key,artist);
        if(c.ProfessionalAlias!=null) await db.Run("insert into artist_alias values(@p0,@p1) on conflict do nothing",ct,artist,c.ProfessionalAlias);
        if(c.CityId!=null) await db.Run("insert into artist_location(artist_id,city_id) values(@p0,@p1) on conflict do nothing",ct,artist,c.CityId);
        if(ig!=null) await db.Run("insert into artist_social_profile(artist_id,platform,username,url) values(@p0,'Instagram',@p1,@p2) on conflict do nothing",ct,artist,ig,$"https://www.instagram.com/{ig}/");
        foreach(var (platform,link) in new[]{("Facebook",Rules.Url(c.FacebookUrl)),("TikTok",Rules.Url(c.TiktokUrl))})
            if(link!=null) await db.Run("insert into artist_social_profile(artist_id,platform,username,url) values(@p0,@p1,@p2,@p2) on conflict do nothing",ct,artist,platform,link);
        foreach(var (kind,value) in new[]{("Email",c.BusinessEmail),("Phone",c.BusinessPhone),("WhatsApp",c.BusinessWhatsapp),("ContactPage",c.ContactPage)})
            if(!string.IsNullOrWhiteSpace(value)) await db.Run("insert into artist_contact values(@p0,@p1,@p2) on conflict do nothing",ct,artist,kind,value);
        foreach(var style in (c.TattooStyles??[]).Where(s=>!string.IsNullOrWhiteSpace(s)))
            await db.Run("insert into tattoo_style values(@p0) on conflict do nothing; insert into artist_tattoo_style values(@p1,@p0) on conflict do nothing",ct,style,artist);
        if(c.StudioName!=null)
        {
            // An unsourced name is scoped to this source, since studios may share a name.
            var studio=await db.One<Guid>("insert into studio(identity_key,name,source_url) values(@p0,@p1,@p2) on conflict(identity_key) do update set name=excluded.name returning id",ct,"affiliation:"+new Uri(url).Host+":"+Rules.Fold(c.StudioName),c.StudioName,url);
            await db.Run("insert into studio_artist values(@p0,@p1) on conflict do nothing",ct,studio,artist);
        }
        var score=Rules.Score(c,settings.Value.ScoreWeights);
        var revoked=new List<string>();
        if(c.IsIndependent==false)revoked.Add("Independent");
        if(c.AcceptingBookings==false)revoked.Add("AcceptingBookings");
        if(c.NoBookingSystem==false||c.ExistingBookingSoftware!=null)revoked.Add("NoBookingSystem");
        if(c.RecentlyActive==false||c.Inactive==true)revoked.Add("RecentActivity");
        if(c.Inactive==false)revoked.Add("Inactive");
        if(c.BookingMethod!=null&&!score.ContainsKey("InstagramDM"))revoked.Add("InstagramDM");
        await db.Run("delete from artist_signal where artist_id=@p0 and key=any(@p1);insert into artist_signal select @p0,key,value::int from jsonb_each_text(@p2::jsonb) on conflict(artist_id,key) do update set points=excluded.points",ct,artist,revoked.ToArray(),JsonData.Write(score));
        await db.Run("""
            insert into lead_score select @p0,0,coalesce(jsonb_object_agg(key,points),'{}'::jsonb) from artist_signal where artist_id=@p0 on conflict(artist_id) do update set breakdown=excluded.breakdown;
            update lead_score set score=greatest(0,least(100,(select coalesce(sum(value::int),0) from jsonb_each_text(breakdown)))) where artist_id=@p0;
            insert into outreach_status(artist_id) values(@p0) on conflict do nothing
            """,ct,artist);
        if(fresh) await db.Run("""
            insert into duplicate_candidate(left_id,right_id,reason)
            select least(id,@p0),greatest(id,@p0),'Shared professional name or contact' from artist a where id<>@p0 and merged_into is null
            and (lower(artist_name)=lower(@p1) or exists(select 1 from artist_contact c where c.artist_id=a.id and c.kind='Email' and lower(value)=lower(@p2))) limit 100
            on conflict do nothing
            """,ct,artist,c.ArtistName,c.BusinessEmail);
        if(fresh && c.ArtistName!=null && (c.CityId!=null||c.StudioName!=null||c.ProfessionalAlias!=null))
            await db.Run("""
                insert into duplicate_candidate(left_id,right_id,reason,likelihood)
                select least(a.id,@p0),greatest(a.id,@p0),'Similar name with corroborating location, studio or alias',similarity(lower(a.artist_name),lower(@p1))
                from artist a where a.id<>@p0 and a.merged_into is null and lower(a.artist_name) % lower(@p1) and similarity(lower(a.artist_name),lower(@p1))>=0.55
                and (exists(select 1 from artist_location l where l.artist_id=a.id and l.city_id=@p2::bigint)
                or exists(select 1 from artist_alias al where al.artist_id=a.id and lower(al.name)=lower(@p3))
                or exists(select 1 from studio_artist sa join studio st on st.id=sa.studio_id where sa.artist_id=a.id and lower(st.name)=lower(@p4)))
                order by similarity(lower(a.artist_name),lower(@p1)) desc limit 30 on conflict do nothing
                """,ct,artist,c.ArtistName,c.CityId,c.ProfessionalAlias,c.StudioName);
        return new(entity,artist,fresh,newEntity);
    }
    static Task<int> Pair(NpgsqlConnection db,Guid a,Guid b,string reason,CancellationToken ct)=>db.Run("insert into duplicate_candidate(left_id,right_id,reason) values(least(@p0,@p1),greatest(@p0,@p1),@p2) on conflict do nothing",ct,a,b,reason);
}
