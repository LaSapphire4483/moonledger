using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Npgsql;

public class Program
{
    public static string Asset(string name)
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("Api." + name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static Task ImportHistory(WebApplication app,bool replay) => Ledger.LoadArchive(app.Services.GetRequiredService<NpgsqlDataSource>(),replay);

    public static async Task Main(string[] args)
    {
        await using var app = await Build();
        if (args is ["--llm-file", var path])
        {
            await Ledger.ImportLlm(app.Services.GetRequiredService<NpgsqlDataSource>(), path);
            return;
        }
        if (args.Contains("--llm-file")) throw new ArgumentException("Usage: --llm-file <snapshot.json>");
        if (args.Contains("--archive") || args.Contains("--replay"))
            await Ledger.LoadArchive(app.Services.GetRequiredService<NpgsqlDataSource>(),args.Contains("--replay"));
        if (!args.Contains("--replay")) await app.RunAsync();
    }

    public static Task<WebApplication> Build(string schema = "moonledger", int port = 5187)
    {
        if (!Regex.IsMatch(schema, @"\A(moonledger|test_[a-f0-9]{32})\z"))
            throw new ArgumentException("Invalid schema.");
        var connection = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("LEDGER_DB")
            ?? throw new InvalidOperationException("请先设置 LEDGER_DB 数据库连接。"))
            { SearchPath = schema };
        return BuildLocal(connection, port, false);
    }

    static async Task<WebApplication> BuildLocal(NpgsqlConnectionStringBuilder connection, int port, bool copy)
    {
        string schema = connection.SearchPath!;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o => {
            o.Listen(System.Net.IPAddress.Loopback, port);
            o.Limits.MaxRequestBodySize = 4_000_000;
        });
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection.ConnectionString));
        var app = builder.Build();
        // A restored copy was initialized atomically. Reopening it must not rerun migrations.
        if (!copy) await Ledger.Initialize(app.Services.GetRequiredService<NpgsqlDataSource>(),schema);
        app.Use(async (ctx,next) =>
        {
            if (ctx.Request.Host.Host is not ("127.0.0.1" or "localhost"))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            try { await next(); }
            catch (InputError ex)
            {
                ctx.Response.StatusCode = ex.Status;
                if (ex.ConflictId is long id)
                    await ctx.Response.WriteAsJsonAsync(new {error=ex.Message, conflictId=id});
                else await ctx.Response.WriteAsJsonAsync(new {error=ex.Message});
            }
        });
        LocalData.Map(app, copy ? schema : null, target =>
            BuildLocal(new NpgsqlConnectionStringBuilder(connection.ConnectionString) { SearchPath = target, MinPoolSize = 0, MaxPoolSize = 4 }, 0, true));
        Series.Map(app);
        Ledger.MapAnalysis(app);
        Ledger.MapLlm(app);
        app.MapGet("/",()=>Results.Content(Asset("analysis.html"),"text/html; charset=utf-8"));
        app.MapGet("/console",()=>Results.Content(Asset("console.html"),"text/html; charset=utf-8"));
        app.MapGet("/samples/{name}",IResult (string name) =>
            name is "01" or "02" or "03" or "template"
            ? Results.Text(Asset($"samples.{name}.csv"),"text/csv") : Results.NotFound());
        app.MapPost("/api/import",(Sheet sheet,NpgsqlDataSource db)=>Ledger.Import(db,sheet));
        app.MapPost("/api/import/batch", Ledger.ImportBatch);
        app.MapGet("/api/import/conflicts/{id:long}", (NpgsqlDataSource db,long id)=>
            Ledger.Query(db,Ledger.Conflict,id));
        app.MapGet("/api/revisions/{id:long}/changes", (NpgsqlDataSource db,long id)=>
            Ledger.Query(db,Ledger.Changes,id));
        app.MapGet("/api/scopes",(NpgsqlDataSource db)=>Ledger.Query(db,Ledger.Scopes));
        app.MapGet("/api/games",(NpgsqlDataSource db)=>Ledger.Query(db,Ledger.Games));
        app.MapPut("/api/games/{game}/company",(NpgsqlDataSource db,string game,CompanyEdit edit)=>
            Ledger.SetCompany(db,game,edit));
        app.MapGet("/api/company-month",(NpgsqlDataSource db,int scopeId,string month,long? asOf,long? companyAsOf)=>
            Ledger.CompanyMonth(db,scopeId,month,asOf,companyAsOf));
        app.MapGet("/api/history",(NpgsqlDataSource db,string? batchKey)=>
            Ledger.Query(db,Ledger.History,batchKey == null ? "" : Input.Key(batchKey)));
        app.MapGet("/api/revisions/{id:long}",(NpgsqlDataSource db,long id)=>
            Ledger.Query(db,"select payload::text from revisions where id=$1",id));
        app.MapGet("/api/ranking",(NpgsqlDataSource db,int scopeId,string month,long? asOf,string? format)=>
            Ledger.Report(db,scopeId,month,month,"",asOf,format));
        app.MapGet("/api/trend",(NpgsqlDataSource db,int scopeId,string game,string from,string to,long? asOf,string? format)=>
            Ledger.Report(db,scopeId,from,to,Input.Key(game),asOf,format));
        return app;
    }
}
