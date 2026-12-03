using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Application;

public static partial class Rules
{
    static readonly HashSet<string> Reserved=new("p reel reels stories explore accounts direct tv about developer developers legal privacy terms share challenge oauth web directory tags locations popular static api".Split());
    [GeneratedRegex("^[a-z0-9_](?:[a-z0-9_.]{0,28}[a-z0-9_])?$",RegexOptions.CultureInvariant)]
    private static partial Regex HandlePattern();
    public static string? Instagram(string? input)
    {
        var s=input?.Trim().ToLowerInvariant();
        if(string.IsNullOrEmpty(s)) return null;
        if(s.StartsWith('@')) s=s[1..];
        else
        {
            if(!s.Contains("://")) s="https://"+s;
            if(!Uri.TryCreate(s,UriKind.Absolute,out var u)||u.Scheme is not ("http" or "https")||
                u.Host is not ("instagram.com" or "www.instagram.com" or "m.instagram.com")||!u.IsDefaultPort||u.UserInfo.Length>0) return null;
            s=u.AbsolutePath.Trim('/');
        }
        return HandlePattern().IsMatch(s)&&!Reserved.Contains(s)&&!s.Contains("..")?s:null;
    }
    public static string? Url(string? text)
    {
        if(!Uri.TryCreate(text,UriKind.Absolute,out var uri)||uri.Scheme is not ("https" or "http")||uri.UserInfo.Length>0||!uri.IsDefaultPort||uri.AbsoluteUri.Length>1800) return null;
        return new UriBuilder(uri){Fragment=""}.Uri.AbsoluteUri;
    }
    public static string Fold(string? value)=>string.Concat((value??"").Normalize(NormalizationForm.FormD)
        .Where(c=>CharUnicodeInfo.GetUnicodeCategory(c)!=UnicodeCategory.NonSpacingMark)).Normalize().ToLowerInvariant().Trim();
    static readonly (EntityType Type,string Pattern)[] Types=[
        (EntityType.TattooConvention,@"\b(convention|convencion|expo|festival)\b"),
        (EntityType.TattooSupplyCompany,@"\b(supplies|supply|insumos)\b"),
        (EntityType.TattooEducationProvider,@"\b(academy|academia|tattoo school)\b"),
        (EntityType.PermanentMakeupArtist,@"\b(permanent makeup|micropigmentacion|microblading)\b"),
        (EntityType.TattooStudio,@"\b(tattoo (studio|shop|parlor)|estudio de (tatuajes|tattoo)|our artists|nuestros artistas)\b"),
        (EntityType.TattooApprentice,@"\b(tattoo apprentice|aprendiz de tatuaje[s]?)\b"),
        (EntityType.IndividualTattooArtist,@"\b(tattoo artist|tattooer|tattooist|tatuador[ao]?|artista del tatuaje|artista tatuador[ao]?)\b"),
        (EntityType.PiercingArtist,@"\b(piercer|piercing artist|perforador)\b"),
        (EntityType.TattooContentCreator,@"\b(tattoo blogger|tattoo content creator)\b")];
    public static EntityType Classify(string? description)
    {
        var text=Fold(description);
        return Types.FirstOrDefault(x=>Regex.IsMatch(text,x.Pattern,RegexOptions.CultureInvariant)).Type;
    }
    public static bool IsArtist(EntityType t)=>t is EntityType.IndividualTattooArtist or EntityType.TattooApprentice;
    public static Dictionary<string,int> Score(Candidate c,Dictionary<string,int>? weights=null)
    {
        var points=new Dictionary<string,int>();
        void Add(string key,bool applies,int value){if(applies) points[key]=weights?.GetValueOrDefault(key,value)??value;}
        Add("InstagramDM",string.Equals(c.BookingMethod,"InstagramDM",StringComparison.OrdinalIgnoreCase),30);
        Add("NoBookingSystem",c.NoBookingSystem==true,25);
        Add("AcceptingBookings",c.AcceptingBookings==true,20);
        Add("Independent",c.IsIndependent==true,15);
        Add("RecentActivity",c.RecentlyActive==true,10);
        Add("BusinessEmail",!string.IsNullOrEmpty(c.BusinessEmail),10);
        Add("ContactChannel",new[]{c.Instagram,c.BusinessEmail,c.BusinessPhone,c.BusinessWhatsapp,c.ContactPage}.Any(x=>!string.IsNullOrWhiteSpace(x)),5);
        Add("CompetingSoftware",!string.IsNullOrWhiteSpace(c.ExistingBookingSoftware),-30);
        Add("Inactive",c.Inactive==true,-50);
        return points;
    }
    public static string CsvSafe(string? value)
    {
        if(string.IsNullOrEmpty(value)) return value??"";
        var trimmed=value.TrimStart();
        return value[0] is '\t' or '\r' or '\n'||trimmed.Length>0&&"=+-@＝＋－＠".Contains(trimmed[0])?"'"+value:value;
    }
}
public static class Queries
{
    static readonly string[] English="tattoo artist|tattoo studio|tattooer|tattooist|tattoo shop|tattoo parlor|independent tattoo artist|private tattoo studio|custom tattoo artist|tattoo bookings|tattoo appointments|tattoo portfolio|tattoo apprentice|resident tattoo artist|guest tattoo artist".Split('|');
    static readonly string[] Spanish="tatuador|estudio de tatuajes|tatuadora|tatuadores|tatuajes|artista del tatuaje|artista tatuador|estudio de tattoo|local de tatuajes|tatuajes profesionales|tatuajes personalizados|agenda de tatuajes|citas para tatuajes|tatuador independiente|tatuadora independiente".Split('|');
    public static readonly string[] Styles="Fine Line|Blackwork|Black and Grey|Traditional|American Traditional|Neo Traditional|Japanese|Realism|Micro Realism|Portrait|Watercolor|Geometric|Ornamental|Minimalist|Lettering|Chicano|Tribal|Dotwork|Anime|New School|Surrealism|Illustrative|Abstract|Handpoke|Stick and Poke|Cover Up".Split('|');
    public static readonly string[] SpanishStyles="línea fina|blackwork|negro y gris|tradicional|tradicional americano|neotradicional|japonés|realismo|microrrealismo|retrato|acuarela|geométrico|ornamental|minimalista|letras|chicano|tribal|puntillismo|anime|nueva escuela|surrealismo|ilustrativo|abstracto|handpoke|stick and poke|cobertura".Split('|');
    static bool FoldDifferent(string left,string right)=>Rules.Fold(left)!=Rules.Fold(right);
    public static string Build(Locality city,int step,DiscoveryOptions options)=>Build([city],step,options);
    // Small neighbouring localities share one documented regional query: ("A" OR "B") "County" "State".
    public static string Build(IReadOnlyList<Locality> region,int step,DiscoveryOptions options)
    {
        var city=region[0];
        bool spanish=(city.CountryCode=="MX")^(step%4>=2);
        var terms=spanish?(options.SpanishTerms.Length>0?options.SpanishTerms:Spanish):(options.EnglishTerms.Length>0?options.EnglishTerms:English);
        var styles=spanish?SpanishStyles:Styles;
        var index=step/4*2+step%2;
        string term=index<terms.Length?terms[index]:styles[(index-terms.Length)%styles.Length]+(spanish?" tatuajes":" tattoo");
        static string Quote(string value)=>"\""+value.Replace("\"","")+"\"";
        var names=region.Select(x=>x.CityName).DistinctBy(Rules.Fold).Select(Quote).ToArray();
        string location=(names.Length==1?names[0]:"("+string.Join(" OR ",names)+")")+" "+Quote(city.StateName);
        if(city.MunicipalityOrCounty is {} district && region.All(x=>FoldDifferent(district,x.CityName)))
            location+=" "+Quote(district);
        return step%2==0?$"site:instagram.com \"{term}\" {location}":$"\"{term}\" {location} "+(spanish?"artistas instagram":"artists instagram");
    }
}
