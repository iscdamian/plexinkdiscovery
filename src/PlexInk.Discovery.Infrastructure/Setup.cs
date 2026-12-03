using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using PlexInk.Discovery.Domain;
using Serilog;
using Serilog.Formatting.Compact;

namespace PlexInk.Discovery.Infrastructure;

public static class Setup
{
    public static void Register(IServiceCollection services,IConfiguration cfg)
    {
        var connection=cfg.GetConnectionString("Discovery")??throw new InvalidOperationException("ConnectionStrings__Discovery is required.");
        services.AddSingleton(NpgsqlDataSource.Create(connection));
        services.AddDbContext<DiscoveryDb>(o=>o.UseNpgsql(connection));
        services.AddOptions<DiscoveryOptions>().Bind(cfg.GetSection("Discovery"))
            .Validate(o=>o.MaxConcurrentJobs is >=1 and <=40 && o.InitialQueriesPerLocality>=1&&o.MaxQueriesPerLocality>=o.InitialQueriesPerLocality&&o.MaxQueriesPerLocality<=500
            &&o.RetryLimit>=1&&o.EmptyThreshold>=1&&o.DuplicateThreshold is >=0 and <=1&&o.RediscoveryDays>0&&o.AutoExportIntervalHours>0,"Invalid discovery limits.").ValidateOnStart();
        services.AddOptions<WebsiteOptions>().Bind(cfg.GetSection("Websites")).Validate(o=>o.IntervalSeconds>=1&&o.DailyRequestsPerHost>0);
        services.AddSerilog((_,log)=>log.MinimumLevel.Information().MinimumLevel.Override("Microsoft",Serilog.Events.LogEventLevel.Warning)
            .MinimumLevel.Override("System.Net.Http",Serilog.Events.LogEventLevel.Warning).WriteTo.Console(new CompactJsonFormatter())
            .WriteTo.File(new CompactJsonFormatter(),cfg["LogFile"]??"logs/discovery-.log",rollingInterval:RollingInterval.Day,retainedFileCountLimit:7,shared:true));
        HttpClient Client(HttpMessageHandler handler)
        {
            var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(40),MaxResponseContentBufferSize=4*1024*1024};
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PlexInkDiscovery/1.0");
            return http;
        }
        services.AddSingleton(_=>Client(new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All,UseCookies=false}));
        services.AddSingleton(sp=>new Websites(sp.GetRequiredService<NpgsqlDataSource>(),sp.GetRequiredService<Ingestion>(),sp.GetRequiredService<IOptions<WebsiteOptions>>(),Client(Websites.Handler())));
        if(cfg.GetValue("Discovery:WikidataEnabled",true)) services.AddSingleton<IDiscoveryProvider,Wikidata>();
        foreach(var name in new[]{"Brave","SerpApi"})
        {
            var account=cfg.GetSection("Discovery:Providers:"+name).Get<SearchAccount>();
            if(account?.Enabled!=true) continue;
            if(!account.StorageAndExportAuthorized||string.IsNullOrWhiteSpace(account.ApiKey)||account.UnitUsd is null or <0||account.MonthlyLimit<0)
                throw new InvalidOperationException($"Configure {name} credentials, reservation price and storage/export rights before enabling.");
            services.AddSingleton<IDiscoveryProvider>(sp=>new WebSearch(name,sp.GetRequiredService<HttpClient>(),account));
        }
        services.AddOptions<AiOptions>().Bind(cfg.GetSection("AI")).Validate(o=>!o.Enabled||o.MaxRequestUsd is >0 && o.ApiKey!=""&&o.Model!=""&&o.MaxDaily>0&&o.AuthorizedSources.Length>0,"Set AI account, model, price ceiling and authorized sources.").ValidateOnStart();
        services.AddOptions<MetaOptions>().Bind(cfg.GetSection("Meta"));
        services.AddSingleton<Preferences>();services.AddSingleton<Enrichment>();services.AddSingleton<Ingestion>();services.AddSingleton<Campaigns>();services.AddSingleton<Queue>();services.AddSingleton<Geography>();
        services.AddSingleton<Exports>();services.AddSingleton<Administration>();services.AddSingleton<Imports>();
    }
    public static async Task Initialize(IServiceProvider provider,CancellationToken ct)
    {
        using var scope=provider.CreateScope();
        var data=provider.GetRequiredService<NpgsqlDataSource>();
        await using var db=await data.OpenConnectionAsync(ct);
        await db.Run("select pg_advisory_lock(849205)",ct);
        try
        {
            await scope.ServiceProvider.GetRequiredService<DiscoveryDb>().Database.MigrateAsync(ct);
            var options=provider.GetRequiredService<IOptions<DiscoveryOptions>>().Value;
            await db.Run("insert into budget_configuration values(1,@p0,@p1) on conflict do nothing",ct,options.MaxDailyBudgetUsd,options.MaxMonthlyBudgetUsd);
            foreach(var (name,p) in options.Providers.Where(k=>k.Value.Enabled&&k.Value.UnitUsd.HasValue))
                await db.Run("insert into provider_cost values(@p0,@p1,@p2) on conflict(provider) do update set unit_usd=excluded.unit_usd,monthly_limit=excluded.monthly_limit",ct,name,p.UnitUsd,p.MonthlyLimit);
        }
        finally {await db.Run("select pg_advisory_unlock(849205)",CancellationToken.None);}
    }
}
