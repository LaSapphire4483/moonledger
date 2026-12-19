using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;

static partial class LocalData
{
    public static string Definitions => string.Join("\n", new[] {
        "schema.sql","series.sql","analysis.sql","banners.sql","llm.sql","pulls.sql"
    }.Select(Program.Asset));

    // This sequence is also the foreign-key restore order. Never execute SQL supplied by a file.
    static readonly string[] Tables = [
        "scopes","games","game_names","batches","revisions","observations","company_assignments",
        "import_conflicts","series_datasets","series_points","analysis_archive","archive_before32",
        "archive_loads","revenue_audits","banner_games","banner_events","banner_studies",
        "llm_metadata","llm_releases","llm_milestones","llm_annual","pull_entries"
    ];
    const string Format = "MoonLedger/1";
    const int Limit = 64 * 1024 * 1024;
    const string CopyPattern = "^mlcopy_[a-z][a-z0-9_]{0,30}$";
    record Snapshot(string Format, DateTimeOffset CreatedUtc, string Postgres, Dictionary<string,JsonElement> Tables);
    record Opened(string Url,WebApplication Host);

    static NpgsqlCommand Command(NpgsqlConnection db,string sql, params object[] args)
    {
        var command = new NpgsqlCommand(sql,db);
        foreach(var arg in args) command.Parameters.Add(new NpgsqlParameter{Value=arg});
        return command;
    }

    static async Task CheckTables(NpgsqlConnection c)
    {
        await using var q=Command(c,"select array_agg(tablename::text) from pg_tables where schemaname=current_schema()");
        if (await q.ExecuteScalarAsync() is not string[] names || !Tables.ToHashSet().SetEquals(names))
            throw new InputError("当前表结构与备份版本不匹配，已停止以免遗漏数据。",409);
    }

    static async Task<IResult> Export(NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
        await using var readOnly=Command(c,"set transaction read only; set local time zone 'UTC'");
        await readOnly.ExecuteNonQueryAsync(ct);
        await CheckTables(c);
        var snapshot=new Snapshot(Format,DateTimeOffset.UtcNow,c.ServerVersion,new());
        foreach(var table in Tables)
        {
            await using var q=Command(c,$"select coalesce(jsonb_agg(to_jsonb(t)),'[]')::text from {table} t");
            snapshot.Tables.Add(table,JsonSerializer.Deserialize<JsonElement>((string)(await q.ExecuteScalarAsync(ct))!));
        }
        await tx.CommitAsync(ct);
        var data=JsonSerializer.SerializeToUtf8Bytes(snapshot);
        if(data.Length+65>Limit) throw new InputError("快照超过 64 MiB，请使用 PostgreSQL 管理工具备份。",413);
        string hash=Convert.ToHexString(SHA256.HashData(data));
        return Results.File([..Encoding.ASCII.GetBytes(hash+"\n"),..data],"application/octet-stream",
            $"MoonLedger-{snapshot.CreatedUtc:yyyyMMdd-HHmmss}-{hash[..8]}.mlbk");
    }

    static async Task<(Snapshot,string)> Read(HttpContext context)
    {
        var limit=context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if(limit is {IsReadOnly:false}) limit.MaxRequestBodySize=Limit;
        var request=context.Request;
        if(request.ContentLength is null or <66 or >Limit) throw new InputError("文件不完整或超过 64 MiB。");
        byte[] bytes=new byte[request.ContentLength.Value];
        await request.Body.ReadExactlyAsync(bytes,context.RequestAborted);
        string hash=Convert.ToHexString(SHA256.HashData(bytes.AsSpan(65)));
        if(bytes[64]!=10 || Encoding.ASCII.GetString(bytes,0,64)!=hash)
            throw new InputError("SHA-256 校验失败。请重新选择完整备份。");
        try
        {
            var data=JsonSerializer.Deserialize<Snapshot>(bytes.AsSpan(65));
            if(data?.Format==Format && data.Tables!=null && Tables.ToHashSet().SetEquals(data.Tables.Keys)
                && data.Tables.Values.All(e=>e.ValueKind==JsonValueKind.Array)) return (data,hash);
        }
        catch(JsonException) {}
        throw new InputError("无法读取备份，格式或表版本不匹配。");
    }

    static async Task Restore(NpgsqlDataSource db,Snapshot data,string target,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        // CREATE without IF NOT EXISTS is the atomic reservation. No writes to the source schema.
        await using var init=Command(c,$"""
            create schema "{target}";
            comment on schema "{target}" is '{Format}';
            set local search_path to "{target}";
            set local time zone 'UTC';
            {Definitions}
            """);
        await init.ExecuteNonQueryAsync(ct);
        await CheckTables(c);
        foreach(var table in Tables)
        {
            var rows=data.Tables[table].GetRawText();
            await using var insert=Command(c,$"""
                insert into {table} overriding system value
                select * from jsonb_populate_recordset(null::{table},$1::jsonb)
                """,rows);
            int count=await insert.ExecuteNonQueryAsync(ct);
            // Compare the complete row multiset, including nested documents and nulls.
            await using var compare=Command(c,$"""
                select not exists(select value from jsonb_array_elements($1::jsonb)
                                  except all select to_jsonb(t) from {table} t)
                """,rows);
            if(count!=data.Tables[table].GetArrayLength() || await compare.ExecuteScalarAsync(ct) is not true)
                throw new InputError("恢复内容与备份不符，已回滚。");
            if(table is "scopes" or "revisions" or "company_assignments" or "import_conflicts")
            {
                await using var reset=Command(c,$"""
                    select setval(pg_get_serial_sequence('{table}','id'),coalesce(max(id),1),count(*)>0) from {table}
                    """);
                await reset.ExecuteNonQueryAsync(ct);
            }
        }
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
    }

    static string Target(string value)
    {
        string target="mlcopy_"+value;
        if(value.Contains('\n') || !Regex.IsMatch(target,CopyPattern)) throw new InputError("名称请用小写字母开头，限 1–31 位小写字母、数字或下划线。");
        return target;
    }

    static async Task<string[]> Copies(NpgsqlDataSource db)
    {
        await using var cmd=db.CreateCommand("""
            select coalesce(array_agg(nspname::text order by nspname),'{}') from pg_namespace n
            where nspname ~ $1 and nspowner=current_user::regrole
              and obj_description(n.oid,'pg_namespace')=$2
              and exists (select from pg_class where relnamespace=n.oid and relname='pull_entries' and relkind='r')
            """);
        cmd.Parameters.AddWithValue(CopyPattern);
        cmd.Parameters.AddWithValue(Format);
        return (string[])(await cmd.ExecuteScalarAsync())!;
    }

    public static void Map(WebApplication app,string? copy,Func<string,Task<WebApplication>> build)
    {
        app.Use(async (ctx,next)=>{
            if(ctx.Request.Path.StartsWithSegments("/local"))
            {
                if(ctx.Request.Headers["X-MoonLedger"]!="local-v1" ||
                   (ctx.Request.Headers.TryGetValue("Sec-Fetch-Site",out var site) && site!="same-origin" && site!="none") ||
                   (ctx.Request.Headers.TryGetValue("Origin",out var origin) && origin!=$"{ctx.Request.Scheme}://{ctx.Request.Host}"))
                { ctx.Response.StatusCode=403; return; }
            }
            await next();
        });
        foreach(string path in new[]{"/pulls","/backups"})
            app.MapGet(path,()=>Results.Content(Program.Asset("local.html"),"text/html; charset=utf-8"));
        app.MapGet("/profile.js",()=>Results.Text(copy==null ? "" :
            $"document.querySelector('[data-profile]').textContent='副本 · {copy[7..]}';document.title='[副本 {copy[7..]}] '+document.title",
            "application/javascript"));
        MapPulls(app);
        app.MapPost("/local/export",Export);
        app.MapPost("/local/check",async (HttpContext ctx)=>{
            var (s,hash)=await Read(ctx);
            return new {hash,s.Format,s.CreatedUtc,s.Postgres,counts=s.Tables.ToDictionary(t=>t.Key,t=>t.Value.GetArrayLength())};
        });
        app.MapGet("/local/copies",async (NpgsqlDataSource db)=>new {copy,names=copy==null?await Copies(db):Array.Empty<string>()});
        if(copy!=null) return;
        app.MapPost("/local/restore/{name}",async (string name,HttpContext ctx,NpgsqlDataSource db)=>{
            string target=Target(name);
            var (s,hash)=await Read(ctx);
            if(ctx.Request.Headers["X-Checked"]!=hash) throw new InputError("请选择并重新校验文件。");
            try { await Restore(db,s,target,ctx.RequestAborted); }
            catch(PostgresException e) when(e.SqlState is "42P06" or "23505")
            { throw new InputError("目标已占用或文件有重复键，未写入。",409); }
            catch(NpgsqlException) { throw new InputError("数据库未能恢复，请检查内容、权限与空间并刷新副本列表。"); }
            return new {target};
        });

        // A separate loopback host binds every endpoint (including old exports) to the chosen copy.
        var gate=new SemaphoreSlim(1);
        var opened=new Dictionary<string,Opened>();
        app.Lifetime.ApplicationStopping.Register(()=>{
            lock(opened) foreach(var item in opened.Values) item.Host.Lifetime.StopApplication();
        });
        app.MapPost("/local/open/{name}",async (string name,NpgsqlDataSource db)=>{
            string target=Target(name);
            await gate.WaitAsync();
            try
            {
                if(!opened.TryGetValue(target,out var item))
                {
                    if(!(await Copies(db)).Contains(target)) throw new InputError("没有这个副本。",404);
                    if(opened.Count>=4) throw new InputError("已打开 4 个副本，请重启后再打开其他副本。");
                    var host=await build(target);
                    try { await host.StartAsync(); }
                    catch { await host.DisposeAsync(); throw; }
                    item=new Opened(host.Urls.Single(),host);
                    lock(opened) opened.Add(target,item);
                }
                return new {item.Url};
            }
            finally { gate.Release(); }
        });
    }
}
