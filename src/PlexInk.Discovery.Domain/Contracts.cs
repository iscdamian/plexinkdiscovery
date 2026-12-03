namespace PlexInk.Discovery.Domain;

public enum EntityType { Unknown, IndividualTattooArtist, TattooStudio, TattooApprentice, TattooConvention, TattooSupplyCompany, TattooEducationProvider, TattooContentCreator, PermanentMakeupArtist, PiercingArtist, UnrelatedBusiness }
public enum OutreachState { NotContacted, ReadyForContact, Contacted, Responded, Interested, NotInterested, FollowUpRequired, Converted, DoNotContact, InvalidContact }
public sealed record Locality(long Id,string CountryCode,string StateCode,string StateName,string CityName,long? Population,double? Latitude=null,double? Longitude=null,string? GeographicSource=null,string? ExternalGeographicId=null,string? MunicipalityOrCounty=null);
public sealed record DiscoveryRequest(Locality City,string Query);
public sealed record DiscoveryResult(IReadOnlyList<Candidate> Candidates);
public interface IDiscoveryProvider
{
    string Name { get; }
    Task<DiscoveryResult> SearchAsync(DiscoveryRequest request,CancellationToken cancellationToken);
}
// Location IDs and contact fields are explicit professional observations supplied by a permitted source.
public sealed record Candidate(string SourceUrl,string? Description=null,string? ArtistName=null,string? Instagram=null,
    string? Website=null,EntityType? EntityType=null,long? CityId=null,string? BusinessEmail=null,string? BusinessPhone=null,
    string? BusinessWhatsapp=null,string? StudioName=null,string? ExternalId=null,bool? IsIndependent=null,bool? AcceptingBookings=null,
    string? BookingMethod=null,string? BookingUrl=null,string? ExistingBookingSoftware=null,string[]? TattooStyles=null,
    string? ProfessionalAlias=null,string? PreferredLanguage=null,string? FacebookUrl=null,string? TiktokUrl=null,
    string? PortfolioUrl=null,string? ContactPage=null,bool? NoBookingSystem=null,bool? RecentlyActive=null,bool? Inactive=null);
public sealed class DiscoveryOptions
{
    public bool EnablePaidRequests {get;set;}
    public bool EnableAdaptiveDiscovery {get;set;}=true;
    public int InitialQueriesPerLocality {get;set;}=2;
    public int MaxQueriesPerLocality {get;set;}=50;
    public int MaxConcurrentJobs {get;set;}=5;
    public int RetryLimit {get;set;}=5;
    public int EmptyThreshold {get;set;}=5;
    public decimal DuplicateThreshold {get;set;}=.9m;
    public int RediscoveryDays {get;set;}=90;
    public int DuplicateBackoffHours {get;set;}=24;
    public long YieldPriorityBoost {get;set;}=100_000;
    public long RegionalGroupMaxPopulation {get;set;}=1_000;
    public int RegionalGroupSize {get;set;}=5;
    public decimal MaxDailyBudgetUsd {get;set;}=5;
    public decimal MaxMonthlyBudgetUsd {get;set;}=100;
    public bool AutoExport {get;set;}=true;
    public int AutoExportIntervalHours {get;set;}=24;
    public string ExportDirectory {get;set;}="exports";
    public string GeographyDirectory {get;set;}="data/geography";
    public Dictionary<string,SearchAccount> Providers {get;set;}=new(StringComparer.OrdinalIgnoreCase);
    public string[] EnglishTerms {get;set;}=[];
    public string[] SpanishTerms {get;set;}=[];
    public Dictionary<string,int> ScoreWeights {get;set;}=new();
}
public sealed class SearchAccount
{
    public bool Enabled {get;set;}
    public bool StorageAndExportAuthorized {get;set;}
    public string ApiKey {get;set;}="";
    public decimal? UnitUsd {get;set;}
    public decimal MonthlyLimit {get;set;}=100;
    public int IntervalSeconds {get;set;}=3;
}
