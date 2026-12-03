using System.Net;
using System.Text;
using PlexInk.Discovery.Domain;
using PlexInk.Discovery.Application;
using PlexInk.Discovery.Infrastructure;
using Xunit;

namespace PlexInk.Discovery.UnitTests;
public sealed class RulesTests
{
    [Theory]
    [InlineData("@Example.INK","example.ink")]
    [InlineData("instagram.com/example.ink/?igsh=x","example.ink")]
    [InlineData("http://instagram.com/example.ink/","example.ink")]
    [InlineData("https://www.instagram.com/example.ink","example.ink")]
    [InlineData("https://www.instagram.com@outside.test/example",null)]
    [InlineData("https://instagram.com.evil.test/user",null)]
    [InlineData("instagram.com/p/abc",null)]
    [InlineData("instagram.com/reel/",null)]
    [InlineData("instagram.com/explore/",null)]
    [InlineData("instagram.com/accounts/",null)]
    [InlineData("instagram.com/direct/",null)]
    [InlineData("instagram.com/stories/who",null)]
    public void NormalizesOnlyProfileUrls(string input,string? expected)=>Assert.Equal(expected,Rules.Instagram(input));
    [Fact] public void AccentsAreSearchable()=>Assert.Equal("ciudad de mexico",Rules.Fold("Ciudad de México"));
    [Theory]
    [InlineData("Estudio de tatuajes",EntityType.TattooStudio)]
    [InlineData("Custom tattoo artist",EntityType.IndividualTattooArtist)]
    [InlineData("Tatuadora independiente",EntityType.IndividualTattooArtist)]
    [InlineData("Resident tattoo apprentice",EntityType.TattooApprentice)]
    [InlineData("Tattoo convention artists",EntityType.TattooConvention)]
    [InlineData("Tattoo shop, find a tattoo artist",EntityType.TattooStudio)]
    [InlineData("Portfolio",EntityType.Unknown)]
    public void ClassifiesSubjects(string input,EntityType expected)=>Assert.Equal(expected,Rules.Classify(input));
    [Theory]
    [InlineData("=sum(A2)","'=sum(A2)")]
    [InlineData("  +1","'  +1")]
    [InlineData("@ink","'@ink")]
    [InlineData("Alma, Ink","Alma, Ink")]
    [InlineData(null,"")]
    public void ProtectsCsv(string? input,string expected)=>Assert.Equal(expected,Rules.CsvSafe(input));
    [Fact] public void UnknownSignalsContributeNothing()
    {
        var c=new Candidate("https://example.test");
        Assert.Empty(Rules.Score(c));
        Assert.Equal(90,Rules.Score(c with {IsIndependent=true,AcceptingBookings=true,BookingMethod="InstagramDM",NoBookingSystem=true}).Values.Sum());
    }
    [Fact] public void GeneratesBilingualScopedQueries()
    {
        var c=new Locality(1,"MX","BC","Baja California","Tecate",null);
        Assert.Contains("tatuador",Queries.Build(c,0,new()));
        Assert.Contains("tattoo artist",Queries.Build(c,2,new()));
        Assert.Contains("Baja California",Queries.Build(c,0,new()));
    }
    [Fact] public void RegionalQueriesNameEveryGroupedLocality()
    {
        var a=new Locality(1,"US","TX","Texas","Tiny One",20,MunicipalityOrCounty:"Alpha County");
        Assert.Equal("site:instagram.com \"tattoo artist\" (\"Tiny One\" OR \"Tiny Two\") \"Texas\" \"Alpha County\"",
            Queries.Build([a,a with {Id=2,CityName="Tiny Two"},a with {Id=3,CityName="TINY ONE"}],0,new()));
        Assert.Equal(Queries.Build(a,1,new()),Queries.Build([a],1,new()));
    }
    [Fact] public void ArtistCardContactsStayScoped()
    {
        const string page="""<h1>Tattoo convention</h1><a href="mailto:owner@example.test">Event bookings</a><article class="artist"><h2>Fixture One</h2><b class="role">tatuadora</b><div><a href="mailto:artist@example.test">Bookings</a></div><a href="https://instagram.com/fixture.one/">Portfolio</a></article>""";
        var artist=Assert.Single(PublicHtml.Extract(page,new("https://example.test/expo")).Candidates,c=>c.EntityType==EntityType.IndividualTattooArtist);
        Assert.Equal("artist@example.test",artist.BusinessEmail);Assert.Null(artist.CityId);Assert.Null(artist.StudioName);
    }
    [Fact] public void RobotsRestrictionsAreEnforced()
    {
        Assert.False(PublicHtml.Robots("User-agent: *\nDisallow: /private*","/private/team").Allowed);
        Assert.Equal((true,8),PublicHtml.Robots("User-agent: PlexInkDiscovery\nCrawl-delay: 8","/artists"));
    }
    sealed class FixtureHandler(string json,HttpStatusCode status):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)=>Task.FromResult(new HttpResponseMessage(status){Content=new StringContent(json,Encoding.UTF8,"application/json")});
    }
    [Theory]
    [InlineData("Brave","{\"web\":{\"results\":[{\"url\":\"https://instagram.com/fixture.ink/\",\"title\":\"Tattoo artist\"}]}}")]
    [InlineData("SerpApi","{\"search_metadata\":{\"status\":\"Success\"},\"organic_results\":[{\"link\":\"https://instagram.com/fixture.ink/\",\"title\":\"Tattoo artist\"}]}")]
    public async Task UsesDocumentedSearchEnvelopes(string name,string json)
    {
        using var http=new HttpClient(new FixtureHandler(json,HttpStatusCode.OK));
        var provider=new WebSearch(name,http,new(){ApiKey="fixture",StorageAndExportAuthorized=true});
        var candidate=Assert.Single((await provider.SearchAsync(new(new(1,"US","CA","California","Fixture",null),"query"),default)).Candidates);
        Assert.Equal("@fixture.ink",candidate.Instagram);Assert.Null(candidate.CityId);Assert.Equal(EntityType.IndividualTattooArtist,candidate.EntityType);
    }
}
