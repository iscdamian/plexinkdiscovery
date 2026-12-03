using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using PlexInk.Discovery.Domain;
using PlexInk.Discovery.Infrastructure;
using Xunit;

namespace PlexInk.Discovery.IntegrationTests;
public sealed class DatabaseTests:IAsyncLifetime
{
    ServiceProvider sp=null!;
    readonly string folder=Path.Combine(Path.GetTempPath(),"plexink-"+Guid.NewGuid());
    readonly string database="plexink_test_"+Guid.NewGuid().ToString("N");
    string root="";
    T Get<T>() where T:notnull=>sp.GetRequiredService<T>();
    async Task<NpgsqlConnection> Db()=>await Get<NpgsqlDataSource>().OpenConnectionAsync();
    sealed class Fake:IDiscoveryProvider
    {
        public string Name=>"Brave";
        public bool Fail,Empty;
        public readonly List<string> Queries=[];
        public Task<DiscoveryResult> SearchAsync(DiscoveryRequest request,CancellationToken ct)
        {
            Queries.Add(request.Query);
            return Fail?throw new ProviderFailure("Fixture 429",TimeSpan.FromSeconds(30)):
                Task.FromResult(new DiscoveryResult(Empty?[]:[new("https://example.test/portfolio","tattoo artist","Fixture",Instagram:"@fixture")]));
        }
    }
    readonly Fake fake=new();
    public async Task InitializeAsync()
    {
        root=Environment.GetEnvironmentVariable("DISCOVERY_TEST_POSTGRES")??throw new InvalidOperationException("Use scripts/test to start an isolated PostgreSQL instance.");
        await using(var db=new NpgsqlConnection(root)){await db.OpenAsync();await db.Run("create database "+database,default);}
        var conn=new NpgsqlConnectionStringBuilder(root){Database=database}.ConnectionString;
        var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["ConnectionStrings:Discovery"]=conn,["Discovery:WikidataEnabled"]="false",["Discovery:EnablePaidRequests"]="true",["Discovery:ExportDirectory"]=folder,
            ["Discovery:InitialQueriesPerLocality"]="1",["Discovery:EnableAdaptiveDiscovery"]="false",["LogFile"]=Path.Combine(folder,"test.log")}).Build();
        var services=new ServiceCollection();services.AddLogging();Setup.Register(services,cfg);services.AddSingleton<IDiscoveryProvider>(fake);
        services.PostConfigure<DiscoveryOptions>(o=>o.Providers["Brave"]=new(){Enabled=true,UnitUsd=1,IntervalSeconds=10,MonthlyLimit=4});
        sp=services.BuildServiceProvider();await Setup.Initialize(sp,default);
    }
    public async Task DisposeAsync()
    {
        if(sp!=null)await sp.DisposeAsync();
        if(root!=""){await using var db=new NpgsqlConnection(root);await db.OpenAsync();await db.Run("drop database if exists "+database+" with (force)",default);}
        if(Directory.Exists(folder))Directory.Delete(folder,true);
    }
    async Task LoadCities()
    {
        string input=string.Join('\n',new[]{("A",100),("B",0)}.Select(x=>JsonData.Write(new{country="MX",state="BC",state_name="Baja California",name="Localidad",source="fixture",external=x.Item1,population=x.Item2})));
        await Get<Geography>().Import(new StringReader(input),default);
        await Get<Geography>().Import(new StringReader(input),default);
    }
    [Fact] public async Task QueuePrioritizesAndRecoversWithBudgetAndRateLimits()
    {
        await LoadCities();await using var db=await Db();
        Assert.Equal(2,await db.One<long>("select count(*) from city",default));
        Assert.Equal(2,await Get<Campaigns>().Start(new("MX"),default));
        Assert.Equal(0,await Get<Campaigns>().Start(new("MX"),default));
        var q=Get<Queue>();var lease=await q.Claim(default);
        Assert.Equal(100,lease!.City.Population);
        Assert.Null(await q.Claim(default)); // Shared provider throttle.
        await db.Run("update discovery_provider set next_allowed=now();update discovery_job set lease_until=now()-interval '1 second' where status='Processing'",default);
        Assert.True(await q.Tick(default));
        Assert.Equal(1,await db.One<long>("select count(*) from discovery_query",default));
        Assert.Equal(2,await db.One<long>("select count(*) from provider_usage",default)); // Uncertain request kept in ledger.
        await db.Run("update budget_configuration set daily=2;update discovery_provider set next_allowed=now()",default);
        Assert.Null(await q.Claim(default));Assert.Equal(1,await db.One<long>("select count(*) from discovery_job where status='Waiting'",default));
        await db.Run("update budget_configuration set daily=5;update discovery_provider set next_allowed=now()",default);
        fake.Fail=true;Assert.True(await q.Tick(default));
        Assert.Equal(1,await db.One<long>("select count(*) from discovery_job where last_error='Fixture 429' and status='Waiting'",default));
        Assert.Equal(1,await db.One<long>("select count(*) from city where last_discovery_date is not null",default));
        Assert.Null(await Get<Queue>().Claim(default));
    }
    [Fact] public async Task GroupsSmallLocalitiesExpandsByYieldAndBacksOffDuplicates()
    {
        var o=Get<IOptions<DiscoveryOptions>>().Value;o.EnableAdaptiveDiscovery=true;
        var rows=new object[]{
            new{country="US",state="TX",state_name="Texas",municipality="Alpha County",mid="48001"},
            new{country="US",state="TX",state_name="Texas",municipality="Beta County",mid="48003"},
            new{country="US",state="TX",state_name="Texas",name="Spanning",source="fixture",external="S",population=50000,mids=new[]{"48001","48003"}},
            new{country="US",state="TX",state_name="Texas",name="Tiny Two",source="fixture",external="T2",population=40,mid="48001",municipality="Alpha County"},
            new{country="US",state="TX",state_name="Texas",name="Tiny One",source="fixture",external="T1",population=20,mid="48001",municipality="Alpha County"},
            new{country="US",state="TX",state_name="Texas",name="Tiny Three",source="fixture",external="T3",mid="48001",municipality="Alpha County"}};
        await Get<Geography>().Import(new StringReader(string.Join('\n',rows.Select(r=>JsonData.Write(r)))),default);
        await using var db=await Db();
        Assert.Equal("Alpha County / Beta County",await db.One<string>("select municipality_or_county from localities where external_geographic_id='S'",default));
        Assert.Equal(4,await Get<Campaigns>().Start(new("US"),default));
        var q=Get<Queue>();
        async Task Tick(){await db.Run("update discovery_provider set next_allowed=now()",default);Assert.True(await q.Tick(default));}

        await Tick();
        Assert.DoesNotContain(" / ",fake.Queries[^1]);
        Assert.Equal(150000L,await db.One<long>("select priority from discovery_job j join city c on c.id=j.city_id where c.external_geographic_id='S'",default));
        Assert.Equal("Queued",await db.One<string>("select status from discovery_job j join city c on c.id=j.city_id where c.external_geographic_id='S'",default));

        fake.Empty=true;await Tick();
        Assert.Contains("(\"Tiny Two\" OR \"Tiny One\" OR \"Tiny Three\") \"Texas\" \"Alpha County\"",fake.Queries[^1]);
        Assert.Equal(3,await db.One<long>("select count(*) from discovery_query_locality where query_id=(select max(id) from discovery_query)",default));
        Assert.Equal(3,await db.One<long>("select count(*) from discovery_job j join city c on c.id=j.city_id where c.external_geographic_id like 'T%' and j.status='Completed'",default));
        Assert.Equal(3,await db.One<long>("select count(*) from city where external_geographic_id like 'T%' and discovery_status='NoResults' and next_discovery_date is not null",default));
        Assert.Equal(2,await db.One<long>("select count(*) from provider_usage",default));

        fake.Empty=false;await Tick();
        Assert.True(await db.One<bool>("select j.next_run>now()+interval '23 hours' and j.status='Queued' from discovery_job j join city c on c.id=j.city_id where c.external_geographic_id='S'",default));

        o.EmptyThreshold=2;await db.Run("update discovery_job set next_run=now()",default);await Tick();
        Assert.Equal("Saturated",await db.One<string>("select discovery_status from city where external_geographic_id='S' and next_discovery_date>now()",default));
        Assert.Equal("Completed",await db.One<string>("select status from discovery_job j join city c on c.id=j.city_id where c.external_geographic_id='S'",default));

        await db.Run("update city set next_discovery_date=now()-interval '1 minute' where external_geographic_id like 'T%'",default);
        await q.Rediscover(default);
        Assert.Equal(3,await db.One<long>("select count(*) from discovery_job j join city c on c.id=j.city_id where c.discovery_status='Queued' and j.status='Queued' and j.step=0",default));
    }
    sealed class Pages(Dictionary<string,string> pages):HttpMessageHandler
    {
        public readonly List<string> Requested=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var url=request.RequestUri!.AbsoluteUri;Requested.Add(url);
            if(!pages.TryGetValue(url,out var body)) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,url.EndsWith(".txt")?"text/plain":"text/html")});
        }
    }
    [Fact] public async Task CrawlsOnlyAuthorizedPagesAllowedByRobots()
    {
        var pages=new Pages(new(){
            ["https://studio.example/robots.txt"]="User-agent: *\nDisallow: /private",
            ["https://studio.example/"]="<h1>Ink House Tattoo Studio</h1><a href='/artists'>Our artists</a><a href='/private/team'>Team</a><a href='https://elsewhere.example/artists'>Partner artists</a>",
            ["https://studio.example/artists"]="<h1>Ink House Tattoo Studio</h1><article class='artist'><h2>Fixture One</h2><b class='role'>tattoo artist</b>"+
                "<p>Bookings: <a href='mailto:one@studio.example'>email</a></p><a href='https://www.instagram.com/fixture.one/'>Portfolio</a></article>"});
        var sites=new Websites(Get<NpgsqlDataSource>(),Get<Ingestion>(),Options.Create(new WebsiteOptions{AuthorizedHosts=["studio.example"],IntervalSeconds=0}),new HttpClient(pages));
        await using var db=await Db();
        await sites.Seed(db,"https://studio.example/",0,default);
        await sites.Seed(db,"https://unlisted.example/",0,default);
        await sites.Seed(db,"http://studio.example/insecure",0,default);
        while(await sites.Tick(default)){}
        var jobs=(await db.Rows("select url,status,last_error from website_job order by url",default)).ToDictionary(r=>(string)r["url"]!,r=>(string)r["status"]!);
        Assert.Equal(["https://studio.example/","https://studio.example/artists","https://studio.example/private/team"],jobs.Keys.Order());
        Assert.Equal("Dead",jobs["https://studio.example/private/team"]);
        Assert.DoesNotContain("https://studio.example/private/team",pages.Requested);
        Assert.DoesNotContain(pages.Requested,u=>u.Contains("elsewhere.example")||u.Contains("unlisted.example"));
        var artist=Assert.Single(await db.Rows("select instagram_username,studio_name,business_email from artist_directory where instagram_username is not null",default));
        Assert.Equal("fixture.one",artist["instagram_username"]);
        Assert.Equal("Ink House Tattoo Studio",artist["studio_name"]);
        Assert.Equal("one@studio.example",artist["business_email"]);
        Assert.True(await db.One<long>("select count(*) from studio where name='Ink House Tattoo Studio'",default)>=1);
    }
    [Fact] public async Task MergesReversiblyAndSuppressesRediscoveredIdentity()
    {
        var i=Get<Ingestion>();var a=Get<Administration>();await using var db=await Db();
        var c=new Candidate("https://example.test/one","tattoo artist","Shared Name","@one",BusinessEmail:"shop@example.test");
        var first=await i.Import(c,"Manual",default);
        Assert.False((await i.Import(c with {Instagram="@ONE"},"Manual",default)).NewArtist);
        var second=await i.Import(c with {SourceUrl="https://example.test/two",Instagram="@two"},"Manual",default);
        Assert.NotEqual(first.ArtistId,second.ArtistId);
        var pair=await db.One<long>("select id from duplicate_candidate",default);
        await a.Outreach(second.ArtistId!.Value,new("DoNotContact","Fixture opt-out"),default);
        await a.Duplicate(pair,"merge",default);
        Assert.Equal(0,await db.One<long>("select count(*) from artist_directory where not do_not_contact",default));
        await a.Duplicate(pair,"undo",default);
        Assert.Equal(2,await db.One<long>("select count(*) from artist_directory",default));
        await i.Import(c with {Instagram="@two",SourceUrl="https://example.test/two"},"Manual",default);
        Assert.Equal(1,await db.One<long>("select count(*) from artist_directory where do_not_contact",default));
        Assert.True(await db.One<long>("select count(*) from discovery_evidence",default)>0);
    }
    [Fact] public async Task StreamsMasterAndIncrementalWithSuppression()
    {
        var i=Get<Ingestion>();var exports=Get<Exports>();var a=Get<Administration>();
        var row=await i.Import(new("https://example.test/a","tattoo artist","=formula","@a",AcceptingBookings:true),"Manual",default);
        Assert.NotNull(row.ArtistId);
        var hidden=await i.Import(new("https://example.test/b","tattoo artist","Hidden","@b"),"Manual",default);
        await a.Outreach(hidden.ArtistId!.Value,new("DoNotContact"),default);
        async Task<string[]> Export(bool incremental)
        {
            var id=await exports.Enqueue(new(Incremental:incremental),default);
            Assert.True(await exports.Generate(default,id));
            return await File.ReadAllLinesAsync(exports.PathFor(id,"tattoo_artists_all.csv"));
        }
        var full=await Export(false);Assert.Equal(2,full.Length);Assert.Equal(Exports.Header,full[0]);Assert.Contains("'=formula",full[1]);
        Assert.Single(await Export(true));
        await a.Edit(row.ArtistId!.Value,new(VerificationStatus:"Verified",Evidence:"Reviewed fixture portfolio."),default);
        Assert.Equal(2,(await Export(true)).Length);
        foreach(string kind in Exports.Kinds)
        {
            var id=await exports.Enqueue(new(kind),default);Assert.True(await exports.Generate(default,id));Assert.True(File.Exists(exports.PathFor(id,kind+".csv")));
        }
    }
    [Fact] public async Task ApiProtectsDirectoryAndRequiresIntentForWrites()
    {
        await using var factory=new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(web=>{
            web.UseSetting("ConnectionStrings:Discovery",Get<NpgsqlDataSource>().ConnectionString+";Password="+new NpgsqlConnectionStringBuilder(root).Password);
            web.UseSetting("Admin:Password","test-administrator-secret");
        });
        using var client=factory.CreateClient();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized,(await client.GetAsync("/api/artists")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized,(await client.GetAsync("/openapi/v1.json")).StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:test-administrator-secret")));
        Assert.Equal(System.Net.HttpStatusCode.OK,(await client.GetAsync("/api/artists")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden,(await client.PostAsync("/api/discovery/pause",null)).StatusCode);
        client.DefaultRequestHeaders.Add("X-PlexInk","admin");
        Assert.Equal(System.Net.HttpStatusCode.OK,(await client.PostAsync("/api/discovery/pause",null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK,(await client.GetAsync("/openapi/v1.json")).StatusCode);
    }
    [Fact] public async Task ConcurrentImportsUseOneIdentity()
    {
        await Task.WhenAll(Enumerable.Range(0,12).Select(x=>Get<Ingestion>().Import(new($"https://example.test/{x}","tatuadora","Fixture",Instagram:"@shared"),"Manual",default)));
        await using var db=await Db();
        Assert.Equal(1,await db.One<long>("select count(*) from artist",default));
        Assert.Equal(12,await db.One<long>("select count(*) from discovered_entity",default));
    }
}
