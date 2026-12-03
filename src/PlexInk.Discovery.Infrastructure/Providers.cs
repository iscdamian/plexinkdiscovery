using System.Globalization;
using System.Net;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Options;
using PlexInk.Discovery.Application;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public sealed class ProviderFailure(string message,TimeSpan? wait=null):Exception(message)
{
    public TimeSpan? RetryAfter {get;}=wait;
    public static void Check(HttpResponseMessage response)
    {
        if(response.IsSuccessStatusCode) return;
        var retry=response.Headers.RetryAfter;
        throw new ProviderFailure($"Provider HTTP {(int)response.StatusCode}",retry?.Delta??(retry?.Date-DateTimeOffset.UtcNow));
    }
}
public sealed class WebSearch(string name,HttpClient client,SearchAccount account):IDiscoveryProvider
{
    public string Name=>name;
    public async Task<DiscoveryResult> SearchAsync(DiscoveryRequest request,CancellationToken cancellationToken)
    {
        if(!account.StorageAndExportAuthorized||string.IsNullOrWhiteSpace(account.ApiKey)) throw new InvalidOperationException("Provider account is not authorized.");
        bool brave=name=="Brave";
        string q=Uri.EscapeDataString(request.Query);
        string country=request.City.CountryCode.ToLowerInvariant();
        string url=brave?$"https://api.search.brave.com/res/v1/web/search?q={q}&country={country}&count=20":
            $"https://serpapi.com/search.json?engine=google&q={q}&gl={country}&hl={(country=="mx"?"es":"en")}&api_key={Uri.EscapeDataString(account.ApiKey)}";
        using var message=new HttpRequestMessage(HttpMethod.Get,url);
        if(brave) message.Headers.Add("X-Subscription-Token",account.ApiKey);
        using var response=await client.SendAsync(message,cancellationToken);
        ProviderFailure.Check(response);
        using var data=await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),cancellationToken:cancellationToken);
        var root=data.RootElement;
        if(root.TryGetProperty("error",out _)) throw new ProviderFailure("Provider returned an error envelope.");
        if(!brave&&(!root.TryGetProperty("search_metadata",out var meta)||meta.GetProperty("status").GetString()!="Success")) throw new ProviderFailure("Incomplete SerpApi response.");
        if(brave && !root.TryGetProperty("web",out root))
        {
            if(data.RootElement.TryGetProperty("query",out _)) return new([]);
            throw new ProviderFailure("Unexpected Brave response.");
        }
        var list=new List<Candidate>();
        if(root.TryGetProperty(brave?"results":"organic_results",out var results))
        {
            foreach(var row in results.EnumerateArray())
            {
                string? Field(string key)=>row.TryGetProperty(key,out var x)?x.GetString():null;
                var link=Rules.Url(Field(brave?"url":"link"));
                if(link==null) continue;
                string description=WebUtility.HtmlDecode(new HtmlParser().ParseDocument((Field("title")??"")+" — "+Field(brave?"description":"snippet")).Body?.TextContent??"");
                var ig=Rules.Instagram(link);
                // Website result snippets may describe several people. Keep those as observations for page-level review.
                var kind=Rules.Classify(description);
                if(ig==null && Rules.IsArtist(kind)) kind=EntityType.Unknown;
                list.Add(new(link,description,Instagram:ig==null?null:"@"+ig,EntityType:kind));
            }
        }
        return new(list);
    }
}
// A small CC0 index is cached once per week. Each locality lookup searches that same snapshot.
public sealed class Wikidata(HttpClient http,IOptions<DiscoveryOptions> options):IDiscoveryProvider
{
    public string Name=>"Wikidata";
    readonly SemaphoreSlim gate=new(1);
    JsonElement[]? snapshot;
    DateTime expires;
    const string Query="""
        SELECT DISTINCT ?person ?personLabel ?place ?placeLabel ?country ?ig ?site ?latlon ?fips WHERE {
        ?person wdt:P106 wd:Q1861368; wdt:P937 ?place.
        FILTER NOT EXISTS { ?person wdt:P570 ?death }
        VALUES ?country { wd:Q30 wd:Q96 } ?place wdt:P17 ?country.
        OPTIONAL { ?place wdt:P774 ?fips } OPTIONAL { ?place wdt:P625 ?latlon } OPTIONAL { ?person wdt:P2003 ?ig } OPTIONAL { ?person wdt:P856 ?site }
        SERVICE wikibase:label { bd:serviceParam wikibase:language "en,es". } }
        """;
    public async Task<DiscoveryResult> SearchAsync(DiscoveryRequest request,CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if(snapshot==null||DateTime.UtcNow>=expires)
            {
                string dir=options.Value.GeographyDirectory;
                Directory.CreateDirectory(dir);
                string path=Path.Combine(dir,"wikidata-work-locations-v2.json");
                if(!File.Exists(path)||File.GetLastWriteTimeUtc(path)<DateTime.UtcNow.AddDays(-7))
                {
                    using var response=await http.GetAsync("https://query.wikidata.org/sparql?format=json&query="+Uri.EscapeDataString(Query),cancellationToken);
                    ProviderFailure.Check(response);
                    var bytes=await response.Content.ReadAsByteArrayAsync(cancellationToken);
                    using var validate=JsonDocument.Parse(bytes);
                    _=validate.RootElement.GetProperty("results").GetProperty("bindings").GetArrayLength();
                    var tmp=path+"."+Guid.NewGuid()+".tmp";
                    await File.WriteAllBytesAsync(tmp,bytes,cancellationToken);
                    File.Move(tmp,path,true);
                }
                using var data=JsonDocument.Parse(await File.ReadAllBytesAsync(path,cancellationToken));
                snapshot=data.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray().Select(e=>e.Clone()).ToArray();
                expires=File.GetLastWriteTimeUtc(path).AddDays(7);
            }
        }
        finally {gate.Release();}
        var city=request.City;
        var list=new List<Candidate>();
        foreach(var row in snapshot)
        {
            string? Get(string k)=>row.TryGetProperty(k,out var x)?x.GetProperty("value").GetString():null;
            var place=Get("placeLabel");
            var coords=Get("latlon")?.Replace("Point(","").TrimEnd(')').Split(' ');
            bool exactPlace=city.GeographicSource=="Census Gazetteer" && Get("fips")?.Replace("-","")==city.ExternalGeographicId;
            if(Rules.Fold(city.CityName)!=Rules.Fold(place)||!Get("country")!.EndsWith(city.CountryCode=="US"?"/Q30":"/Q96",StringComparison.Ordinal)||
                !exactPlace && (coords?.Length!=2||!double.TryParse(coords[0],CultureInfo.InvariantCulture,out var lon)||!double.TryParse(coords[1],CultureInfo.InvariantCulture,out var lat)||
                city.Latitude==null||city.Longitude==null||Math.Abs(lat-city.Latitude.Value)>.15||Math.Abs(lon-city.Longitude.Value)>.15)) continue;
            var id=Get("person")!.Split('/')[^1];
            list.Add(new("https://www.wikidata.org/wiki/"+id,"Wikidata occupation P106=Q1861368 and work location P937="+Get("place"),Get("personLabel"),
                Get("ig") is {} ig?"@"+ig:null,Get("site"),EntityType.IndividualTattooArtist,city.Id,ExternalId:id));
        }
        return new(list);
    }
}
