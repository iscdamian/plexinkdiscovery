using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Options;
using Npgsql;
using PlexInk.Discovery.Application;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public sealed class WebsiteOptions
{
    public string[] AuthorizedHosts {get;set;}=[];
    public int DailyRequestsPerHost {get;set;}=50;
    public int IntervalSeconds {get;set;}=5;
    public int MaxDepth {get;set;}=2;
}
public static class PublicHtml
{
    public static (List<Candidate> Candidates,List<string> Links) Extract(string html,Uri page)
    {
        var doc=new HtmlParser().ParseDocument(html);
        string? Link(IElement? el)=>Uri.TryCreate(page,el?.GetAttribute("href"),out var uri)&&el?.HasAttribute("href")==true?Rules.Url(uri.AbsoluteUri):null;
        var items=new List<Candidate>();
        var title=doc.QuerySelector("h1")?.TextContent.Trim()??doc.Title;
        var pageType=Rules.Classify(title);
        if(pageType is EntityType.TattooStudio or EntityType.TattooConvention)
            items.Add(new(page.AbsoluteUri,title,ArtistName:title,Website:page.AbsoluteUri,EntityType:pageType));
        // Scope each contact to an explicitly identified person's card or individual portfolio.
        var cards=doc.QuerySelectorAll("[itemtype$='/Person'],article.artist,.artist-card").ToList();
        if(cards.Count==0 && Rules.IsArtist(pageType) && doc.QuerySelector("main") is {} main) cards.Add(main);
        foreach(var card in cards)
        {
            var name=card.QuerySelector("[itemprop=name],h2,h3,h1")?.TextContent.Trim();
            var text=card.TextContent.Trim();
            var profession=Rules.Classify(card.QuerySelector("[itemprop=jobTitle],.role")?.TextContent??text);
            if(!Rules.IsArtist(profession)) continue;
            var anchors=card.QuerySelectorAll("a[href]");
            var profile=anchors.Select(Link).OfType<string>().FirstOrDefault(x=>Rules.Instagram(x)!=null);
            var booking=anchors.FirstOrDefault(a=>Regex.IsMatch(Rules.Fold(a.TextContent),"book|reserv|cita|agenda"));
            var email=anchors.FirstOrDefault(a=>IsProfessional(a)&&a.GetAttribute("href")!.StartsWith("mailto:",StringComparison.OrdinalIgnoreCase));
            var phone=anchors.FirstOrDefault(a=>IsProfessional(a)&&a.GetAttribute("href")!.StartsWith("tel:",StringComparison.OrdinalIgnoreCase));
            if(string.IsNullOrWhiteSpace(name)&&profile==null) continue;
            var portfolio=Link(card.QuerySelector("a[itemprop=url]"));
            items.Add(new(page.AbsoluteUri,text[..Math.Min(400,text.Length)],name,profile,portfolio,profession,
                BusinessEmail:email?.GetAttribute("href")?[7..].Split('?')[0],BusinessPhone:phone?.GetAttribute("href")?[4..],
                StudioName:pageType==EntityType.TattooStudio?title:null,BookingUrl:Link(booking)));
        }
        var links=doc.QuerySelectorAll("a[href]").Where(a=>Regex.IsMatch(Rules.Fold(a.TextContent+" "+a.GetAttribute("href")),"artist|artista|equipo|team|portfolio|exhibitor|expositor|resident|tatuador|lineup"))
            .Select(Link).OfType<string>().Where(x=>new Uri(x).Host==page.Host).Distinct().Take(30).ToList();
        return(items,links);
    }
    static bool IsProfessional(IElement a)=>Regex.IsMatch(Rules.Fold(a.TextContent+" "+a.ParentElement?.TextContent),"business|bookings?|appointments?|contratacion|reservas?|citas|profesional");
    public static (bool Allowed,int Delay) Robots(string file,string path)
    {
        bool applicable=false,hasRules=false;int delay=0;
        foreach(var raw in file.Split('\n'))
        {
            var line=raw.Split('#')[0].Trim().Split(':',2,StringSplitOptions.TrimEntries);
            if(line.Length!=2) continue;
            string key=line[0].ToLowerInvariant(),v=line[1];
            if(key=="user-agent")
            {
                if(hasRules){applicable=false;hasRules=false;}
                applicable|=v=="*"||"plexinkdiscovery".StartsWith(v,StringComparison.OrdinalIgnoreCase);
                continue;
            }
            hasRules=true;
            if(!applicable) continue;
            if(key=="crawl-delay"&&double.TryParse(v,System.Globalization.CultureInfo.InvariantCulture,out var d)) delay=Math.Max(delay,(int)Math.Ceiling(Math.Clamp(d,0,86400)));
            if(key!="disallow"||v.Length==0) continue;
            var pattern="^"+Regex.Escape(v.TrimEnd('$')).Replace("\\*",".*")+(v.EndsWith('$')?"$":"");
            if(Regex.IsMatch(path,pattern,RegexOptions.NonBacktracking|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100))) return(false,delay);
        }
        return(true,delay);
    }
}
public sealed class Websites(NpgsqlDataSource data,Ingestion ingest,IOptions<WebsiteOptions> config,HttpClient http)
{
    readonly WebsiteOptions opt=config.Value;
    public bool Authorized(Uri u)=>u.Scheme=="https"&&u.IsDefaultPort&&u.UserInfo==""&&opt.AuthorizedHosts.Contains(u.IdnHost,StringComparer.OrdinalIgnoreCase)&&
        !new[]{"instagram.com","facebook.com","tiktok.com"}.Any(h=>u.Host==h||u.Host.EndsWith("."+h,StringComparison.OrdinalIgnoreCase));
    public async Task Seed(NpgsqlConnection db,string url,int depth,CancellationToken ct)
    {
        if(Uri.TryCreate(url,UriKind.Absolute,out var u)&&Authorized(u)&&depth<=opt.MaxDepth)
            await db.Run("insert into website_job(url,depth) values(@p0,@p1) on conflict do nothing",ct,u.GetLeftPart(UriPartial.Path),depth);
    }
    async Task Reserve(string host,int delay,CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        while(true)
        {
            var reserved=await db.One<bool>("""
                insert into website_usage values(@p0,current_date,1,now()+make_interval(secs=>@p1))
                on conflict(host,day) do update set requests=website_usage.requests+1,next_allowed=now()+make_interval(secs=>@p1)
                where website_usage.requests<@p2 and website_usage.next_allowed<=now() returning true
                """,ct,host,Math.Max(opt.IntervalSeconds,delay),opt.DailyRequestsPerHost);
            if(reserved) return;
            if(await db.One<bool>("select requests>=@p1 from website_usage where host=@p0 and day=current_date",ct,host,opt.DailyRequestsPerHost))
                throw new ProviderFailure("Domain quota",DateTime.UtcNow.Date.AddDays(1)-DateTime.UtcNow);
            await Task.Delay(TimeSpan.FromSeconds(1),ct);
        }
    }
    async Task<string> Read(Uri u,bool robots,CancellationToken ct)
    {
        using var res=await http.GetAsync(u,HttpCompletionOption.ResponseHeadersRead,ct);
        if(robots && res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return "";
        ProviderFailure.Check(res);
        if(!robots && res.Content.Headers.ContentType?.MediaType!="text/html") throw new ArgumentException("Unsupported document type.");
        await res.Content.LoadIntoBufferAsync(robots?512000:2000000,ct);
        return await res.Content.ReadAsStringAsync(ct);
    }
    public async Task<bool> Tick(CancellationToken ct)
    {
        if(opt.AuthorizedHosts.Length==0) return false;
        await using var db=await data.OpenConnectionAsync(ct);
        // A row lock fences duplicate processing. Domain reservations commit separately before each request.
        await using var tx=await db.BeginTransactionAsync(ct);
        var rows=await db.Rows("select url,depth,attempts from website_job where status='Queued' and next_run<=now() order by depth,next_run limit 1 for update skip locked",ct);
        if(rows.Count==0) return false;
        var url=(string)rows[0]["url"]!;var uri=new Uri(url);int depth=(int)rows[0]["depth"]!;
        try
        {
            if(!Authorized(uri)) throw new ArgumentException("Host approval required.");
            await Reserve(uri.Host,0,ct);
            var rules=PublicHtml.Robots(await Read(new Uri(uri,"/robots.txt"),true,ct),uri.PathAndQuery);
            if(!rules.Allowed) throw new ArgumentException("Robots exclusion.");
            // Reserve again after the publisher-specified delay.
            if(rules.Delay>0) await Task.Delay(TimeSpan.FromSeconds(rules.Delay),ct);
            await Reserve(uri.Host,rules.Delay,ct);
            var result=PublicHtml.Extract(await Read(uri,false,ct),uri);
            foreach(var candidate in result.Candidates) await ingest.Apply(db,candidate,"Website",ct);
            foreach(var link in result.Links) await Seed(db,link,depth+1,ct);
            await db.Run("update website_job set status='Completed',last_error=null where url=@p0",ct,url);
        }
        catch(Exception e) when(!ct.IsCancellationRequested && e is not PostgresException)
        {
            bool quota=e is ProviderFailure {Message:"Domain quota"};
            var wait=(e as ProviderFailure)?.RetryAfter?.TotalSeconds??Math.Pow(2,(int)rows[0]["attempts"]!+1)*30;
            await db.Run("update website_job set attempts=attempts+@p1,last_error=@p2,status=case when @p3 or attempts>=4 then 'Dead' else 'Queued' end,next_run=now()+make_interval(secs=>@p4) where url=@p0",ct,url,quota?0:1,e.GetType().Name,e is ArgumentException,wait);
        }
        await tx.CommitAsync(ct);
        return true;
    }
    public static SocketsHttpHandler Handler()=>new(){AllowAutoRedirect=false,UseCookies=false,UseProxy=false,ConnectCallback=async(ctx,ct)=>{
        foreach(var ip in await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host,ct))
        {
            if(ip.AddressFamily!=AddressFamily.InterNetwork) continue;
            byte[] a=ip.GetAddressBytes();
            if(a[0] is 0 or 10 or 127 || a[0]>=224 || a[0]==169&&a[1]==254 || a[0]==172&&a[1] is >=16 and <=31 ||
                a[0]==192&&a[1] is 168 or 0 || a[0]==100&&a[1] is >=64 and <=127 || a[0]==198&&a[1] is 18 or 19) continue;
            var socket=new Socket(SocketType.Stream,ProtocolType.Tcp);
            try {await socket.ConnectAsync(ip,ctx.DnsEndPoint.Port,ct);return new NetworkStream(socket,true);}
            catch{socket.Dispose();throw;}
        }
        throw new HttpRequestException("No permitted public address.");
    }};
}
