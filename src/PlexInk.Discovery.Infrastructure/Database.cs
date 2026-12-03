using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using PlexInk.Discovery.Domain;

namespace PlexInk.Discovery.Infrastructure;

public sealed class DiscoveryDb(DbContextOptions<DiscoveryDb> options):DbContext(options)
{
    public DbSet<Locality> Localities => Set<Locality>();
    protected override void OnModelCreating(ModelBuilder builder)
    {
        var e=builder.Entity<Locality>().HasNoKey().ToView("localities");
        e.Property(x=>x.Id).HasColumnName("id");
        e.Property(x=>x.CountryCode).HasColumnName("country_code");
        e.Property(x=>x.StateCode).HasColumnName("state_code");
        e.Property(x=>x.StateName).HasColumnName("state_name");
        e.Property(x=>x.CityName).HasColumnName("city_name");
        e.Property(x=>x.Population).HasColumnName("population");
        e.Property(x=>x.GeographicSource).HasColumnName("geographic_source");
        e.Property(x=>x.ExternalGeographicId).HasColumnName("external_geographic_id");
        e.Property(x=>x.MunicipalityOrCounty).HasColumnName("municipality_or_county");
        e.Property(x=>x.Latitude).HasColumnName("latitude");
        e.Property(x=>x.Longitude).HasColumnName("longitude");
    }
}
[DbContext(typeof(DiscoveryDb)),Migration("202612030001_Initial")]
public sealed class Initial:Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        foreach(var file in new[]{"Initial","Directory"})
        {
            using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream($"PlexInk.Discovery.Infrastructure.Migrations.{file}.sql")!;
            using var reader=new StreamReader(stream);
            builder.Sql(reader.ReadToEnd());
        }
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Restore a pre-migration backup to roll back.");
}
public static class Sql
{
    public static NpgsqlCommand Command(this NpgsqlConnection db,string sql,params object?[] args)
    {
        var cmd=new NpgsqlCommand(sql,db);
        for(int i=0;i<args.Length;i++) cmd.Parameters.AddWithValue("p"+i,args[i]??DBNull.Value);
        return cmd;
    }
    public static async Task<int> Run(this NpgsqlConnection db,string sql,CancellationToken ct,params object?[] args)
    {
        await using var cmd=db.Command(sql,args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
    public static async Task<T> One<T>(this NpgsqlConnection db,string sql,CancellationToken ct,params object?[] args)
    {
        await using var cmd=db.Command(sql,args);
        var v=await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? default! : (T)v;
    }
    public static async Task<List<Dictionary<string,object?>>> Rows(this NpgsqlConnection db,string sql,CancellationToken ct,params object?[] args)
    {
        await using var cmd=db.Command(sql,args);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        var rows=new List<Dictionary<string,object?>>();
        while(await r.ReadAsync(ct))
        {
            var row=new Dictionary<string,object?>();
            for(int i=0;i<r.FieldCount;i++) row[r.GetName(i)]=await r.IsDBNullAsync(i,ct)?null:r.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }
}

[DbContext(typeof(DiscoveryDb)),Migration("202612030002_Operations")]
public sealed class Operations:Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("PlexInk.Discovery.Infrastructure.Migrations.Operations.sql")!;
        using var reader=new StreamReader(stream);builder.Sql(reader.ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Restore a pre-migration backup.");
}

[DbContext(typeof(DiscoveryDb)),Migration("202612030003_Quality")]
public sealed class Quality:Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("PlexInk.Discovery.Infrastructure.Migrations.Quality.sql")!;
        using var reader=new StreamReader(stream);builder.Sql(reader.ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Restore a pre-migration backup.");
}
[DbContext(typeof(DiscoveryDb)),Migration("202612030004_Locations")]
public sealed class Locations:Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("PlexInk.Discovery.Infrastructure.Migrations.Locations.sql")!;
        using var reader=new StreamReader(stream);builder.Sql(reader.ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Restore a pre-migration backup.");
}
[DbContext(typeof(DiscoveryDb)),Migration("202612030005_Coverage")]
public sealed class Coverage:Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("PlexInk.Discovery.Infrastructure.Migrations.Coverage.sql")!;
        using var reader=new StreamReader(stream);builder.Sql(reader.ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Restore a pre-migration backup.");
}
