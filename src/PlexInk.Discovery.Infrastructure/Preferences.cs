using System.Text.Json;
using Npgsql;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public sealed record TermSettings(string[] English,string[] Spanish);
public sealed record ProviderToggle(bool Enabled);
public sealed class Preferences(NpgsqlDataSource data)
{
    public async Task SetTerms(TermSettings terms,CancellationToken ct)
    {
        if(terms.English==null||terms.Spanish==null||new[]{terms.English,terms.Spanish}.Any(l=>l.Length is <1 or >150||l.Any(t=>string.IsNullOrWhiteSpace(t)||t.Length>100)))
            throw new ArgumentException("Supply 1–150 terms in each language, with up to 100 characters per term.");
        await using var db=await data.OpenConnectionAsync(ct);
        await db.Run("insert into system_configuration values('terms',@p0::jsonb) on conflict(key) do update set value=excluded.value",ct,JsonData.Write(terms));
    }
    public async Task<TermSettings?> Terms(CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        string? json=await db.One<string?>("select value::text from system_configuration where key='terms'",ct);
        return json==null?null:JsonSerializer.Deserialize<TermSettings>(json,JsonData.Options);
    }
    public async Task Enable(string name,bool enabled,CancellationToken ct)
    {
        await using var db=await data.OpenConnectionAsync(ct);
        if(await db.Run("update discovery_provider set enabled=@p1 where name=@p0 and name in('Brave','SerpApi','Wikidata','Meta')",ct,name,enabled)==0)throw new ArgumentException("Unknown configurable provider.");
    }
}
