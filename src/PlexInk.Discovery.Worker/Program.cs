using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PlexInk.Discovery.Domain;
using PlexInk.Discovery.Infrastructure;

var builder=Host.CreateApplicationBuilder();
Setup.Register(builder.Services,builder.Configuration);
bool server=args.Length==0||args[0]=="work";
if(server) builder.Services.AddHostedService<Runner>();
using var host=builder.Build();
using var shutdown=new CancellationTokenSource();
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;shutdown.Cancel();};
var ct=shutdown.Token;
try
{
    await Setup.Initialize(host.Services,ct);
    if(server){await host.RunAsync(ct);return 0;}
    T Get<T>() where T:notnull=>host.Services.GetRequiredService<T>();
    string? Arg(string key){int i=Array.IndexOf(args,"--"+key);return i>=0&&i+1<args.Length?args[i+1]:null;}
    bool Flag(string key)=>args.Contains("--"+key);
    void Print(object? value)=>Console.WriteLine(JsonSerializer.Serialize(value,JsonData.Options));
    var country=Arg("country")??"US,MX";var scope=new Scope(country,Arg("state"),Arg("city"));
    switch(args[0])
    {
        case "geography" when args.ElementAtOrDefault(1)=="import":
            if(Arg("file") is {} file){using var reader=File.OpenText(file);Print(await Get<Geography>().Import(reader,ct));break;}
            var start=new ProcessStartInfo("python3"){RedirectStandardOutput=true,UseShellExecute=false};
            start.ArgumentList.Add(Path.Combine(Environment.GetEnvironmentVariable("DISCOVERY_SCRIPTS")??"scripts","geography.py"));
            foreach(var arg in new[]{"--country",country,"--cache",Get<IOptions<DiscoveryOptions>>().Value.GeographyDirectory}) start.ArgumentList.Add(arg);
            if(scope.State!=null){start.ArgumentList.Add("--state");start.ArgumentList.Add(scope.State);}
            if(Arg("sepomex") is {} sepomex){start.ArgumentList.Add("--sepomex");start.ArgumentList.Add(Path.GetFullPath(sepomex));}
            foreach(string flag in new[]{"refresh","places-only","neighborhoods"}) if(Flag(flag)) start.ArgumentList.Add("--"+flag);
            using(var p=Process.Start(start)!)
            {
                try
                {
                    var count=await Get<Geography>().Import(p.StandardOutput,ct);await p.WaitForExitAsync(ct);
                    if(p.ExitCode!=0) throw new InvalidOperationException("Geography download interrupted. Rerun to reuse cached files.");
                    Print(new{localities=count});
                }
                finally{if(!p.HasExited)p.Kill(true);}
            }
            break;
        case "validate":
            var areas=await Get<Administration>().Read("""
                select id,city_name,state_code from localities where (geographic_source='Census Gazetteer' and external_geographic_id in('0666000','0644000','4805000','0455000','1608830'))
                or (geographic_source='INEGI' and (external_geographic_id in('020040001','020020001','020030001','140390001') or (state_code='CDMX' and right(external_geographic_id,4)='0001'))) order by id
                """,ct);
            if(areas.Count!=25) throw new ArgumentException("Import the five US places, four Mexican localities and all 16 Ciudad de México borough core localities before validation.");
            foreach(var area in areas) await Get<Campaigns>().Start(new(CityId:(long)area["id"]!),ct);
            Print(new{queuedLocalities=areas.Count,providers=Get<Campaigns>().Providers});break;
        case "estimate":Print(await Get<Campaigns>().Estimate(scope,ct));break;
        case "start":
            if(Flag("dry-run")) Print(await Get<Campaigns>().Estimate(scope,ct));
            else Print(new{queued=await Get<Campaigns>().Start(scope,ct)});
            break;
        case "pause":case "resume":case "cancel":case "retry-failed":
            Print(await Get<Campaigns>().Control(args[0]=="retry-failed"?"retry":args[0],null,ct));break;
        case "status":Print(await Get<Administration>().Stats(ct));break;
        case "coverage":Print(await Get<Administration>().Read("select country_code,state_code,discovery_status,count(*) from localities where country_code=any(@p0) group by 1,2,3 order by 1,2,3",ct,(object)country.Split(',')));break;
        case "import":case "outreach-import":
            var path=Arg("file")??throw new ArgumentException("--file is required.");
            await using(var stream=File.OpenRead(path)) Print(args[0]=="import"?await Get<Imports>().Read(stream,Path.GetExtension(path)[1..].ToLowerInvariant(),ct):await Get<Imports>().Outreach(stream,ct));
            break;
        case "export":
            if(Arg("format") is not(null or "csv")) throw new ArgumentException("CSV is required.");
            var filter=new ArtistFilter(Arg("country"),Arg("state"),Arg("city"),Arg("min-lead-score") is {} score?int.Parse(score):null,Flag("has-email")?"email":Arg("contact-method"),Arg("verification-status"),Arg("tattoo-style"));
            var exports=Get<Exports>();
            foreach(string kind in Flag("all")?Exports.Kinds:[Arg("kind")??"tattoo_artists_all"])
            {
                var id=await exports.Enqueue(new(kind,filter==new ArtistFilter()?null:filter,Flag("since-last-export"),Flag("bom")),ct);
                while(true)
                {
                    if(await exports.Generate(ct,id)) break;
                    var state=(await Get<Administration>().Read("select status from export_job where id=@p0",ct,id)).Single()["status"]?.ToString();
                    if(state=="Completed") break;if(state=="Failed") throw new InvalidOperationException("Export failed.");
                    await Task.Delay(250,ct);
                }
                Print(new{id,file=exports.PathFor(id,kind+".csv")});
            }
            break;
        case "drain":
            while(await Get<Queue>().Tick(ct)){} break;
        default:throw new ArgumentException("Commands: geography import, estimate, start, pause, resume, cancel, retry-failed, status, coverage, import, outreach-import, export, drain, work.");
    }
    return 0;
}
catch(Exception ex) when(!ct.IsCancellationRequested)
{
    Console.Error.WriteLine(ex.Message);return 1;
}

sealed class Runner(Queue queue,Websites sites,Enrichment enrichment,Exports exports,IOptions<DiscoveryOptions> options,ILogger<Runner> log):BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct)=>Task.WhenAll(
        Enumerable.Range(0,options.Value.MaxConcurrentJobs).Select(_=>Loop(queue.Tick,TimeSpan.FromSeconds(3),ct))
        .Append(Loop(enrichment.Classify,TimeSpan.FromMinutes(1),ct)).Append(Loop(sites.Tick,TimeSpan.FromSeconds(5),ct)).Append(Loop(t=>exports.Generate(t),TimeSpan.FromSeconds(3),ct))
        .Append(Loop(async t=>{await File.WriteAllTextAsync("/tmp/discovery-heartbeat",DateTime.UtcNow.ToString("O"),t);await queue.Rediscover(t);await exports.AutoSchedule(t);return false;},TimeSpan.FromMinutes(1),ct)));
    async Task Loop(Func<CancellationToken,Task<bool>> operation,TimeSpan idle,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try {if(await operation(ct)) continue;}
            catch(Exception ex) when(!ct.IsCancellationRequested){log.LogError("Worker operation failed with {Type}: {Message}",ex.GetType().Name,ex.Message);}
            await Task.Delay(idle,ct);
        }
    }
}
