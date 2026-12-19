using System.Globalization;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using Npgsql;

static partial class LocalData
{
    public record Pull(string Game,string Account,string Kind,string Pool,string DrawId,string Drawn,string Item,bool Hit);
    public record Submission(string? Csv,Pull? Row,bool Commit);
    const string Header="game,account,kind,pool,draw_id,drawn,item,hit";
    static Pull Validate(Pull row,int line)
    {
        string Field(string? value)
        {
            if(string.IsNullOrWhiteSpace(value)||value.Length>80||value.Any(char.IsControl))
                throw new InputError($"第 {line} 行有空字段、控制字符或超过 80 字。");
            return value.Trim().Normalize();
        }
        if(!DateOnly.TryParseExact(row.Drawn,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
            throw new InputError($"第 {line} 行日期应为有效的 YYYY-MM-DD。");
        return new(Field(row.Game),Field(row.Account),Field(row.Kind),Field(row.Pool),
                   Field(row.DrawId),row.Drawn,Field(row.Item),row.Hit);
    }

    static IEnumerable<Pull> Parse(Submission input)
    {
        if(input.Row!=null && input.Csv==null) { yield return Validate(input.Row,1); yield break; }
        if(input.Csv==null || input.Row!=null) throw new InputError("请选择单条或 CSV 录入。");
        using var csv=new TextFieldParser(new StringReader(input.Csv.TrimStart('\uFEFF')));
        csv.SetDelimiters(",");
        if(!(csv.ReadFields()??[]).SequenceEqual(Header.Split(','))) throw new InputError("请按模板填写 CSV 列名。");
        while(!csv.EndOfData)
        {
            int n=(int)csv.LineNumber;
            var f=csv.ReadFields();
            if(f?.Length!=8 || f[7] is not ("0" or "1")) throw new InputError($"第 {n} 行需要 8 列，出货填 0 或 1。");
            yield return Validate(new(f[0],f[1],f[2],f[3],f[4],f[5],f[6],f[7]=="1"),n);
        }
    }

    static async Task<IResult> Record(Submission input,NpgsqlDataSource db,CancellationToken ct)
    {
        Pull[] rows;
        try { rows=Parse(input).Take(5001).ToArray(); }
        catch(MalformedLineException e) { throw new InputError($"CSV 第 {e.LineNumber} 行引号或列格式错误。"); }
        if(rows.Length is 0 or >5000) throw new InputError("每次请提供 1–5000 抽。");
        var unique=rows.Distinct().ToArray();
        const string conflict="同一游戏、账号、类型和池内的编号对应不同内容。请核对，整批未写入。";
        if(unique.DistinctBy(p=>(p.Game,p.Account,p.Kind,p.Pool,p.DrawId)).Count()!=unique.Length)
            throw new InputError(conflict,409);
        string data=JsonSerializer.Serialize(unique,new JsonSerializerOptions {PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower});
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        if(input.Commit)
        {
            await using var gate=Command(c,"select pg_advisory_xact_lock(74310439)");
            await gate.ExecuteNonQueryAsync(ct);
        }
        const string source="jsonb_populate_recordset(null::pull_entries,$1::jsonb)";
        await using var check=Command(c,$"""
            select count(p.draw_id),count(*) filter(where p.draw_id is not null and
                (p.drawn,p.item,p.hit) is distinct from (i.drawn,i.item,i.hit))
            from {source} i left join pull_entries p using(game,account,kind,pool,draw_id)
            """,data);
        long existing;
        await using(var result=await check.ExecuteReaderAsync(ct))
        {
            await result.ReadAsync(ct);
            if(result.GetInt64(1)>0) throw new InputError(conflict,409);
            existing=result.GetInt64(0);
        }
        if(input.Commit)
        {
            await using var save=Command(c,$"""
                insert into pull_entries(game,account,kind,pool,draw_id,drawn,item,hit)
                select game,account,kind,pool,draw_id,drawn,item,hit from {source}
                on conflict do nothing
                """,data);
            if(await save.ExecuteNonQueryAsync(ct)!=unique.Length-existing) throw new InputError(conflict,409);
            await tx.CommitAsync(ct);
        }
        return Results.Ok(new {total=rows.Length,added=unique.Length-existing,
            skipped=rows.Length-unique.Length+existing,preview=unique.Take(5)});
    }

    static void MapPulls(WebApplication app)
    {
        app.MapPost("/local/pulls",Record);
        app.MapGet("/local/pulls",async (NpgsqlDataSource db,string? game,string? account,string? kind,string? pool)=>{
            await using var c=await db.OpenConnectionAsync();
            await using var q=Command(c,"""
                with filtered as (
                    select * from pull_entries where ($1='' or game=$1) and ($2='' or account=$2)
                        and ($3='' or kind=$3) and ($4='' or pool=$4)
                ), recent as (select * from filtered order by drawn desc,game,account,kind,pool,draw_id desc limit 100)
                select jsonb_build_object(
                    'total',count(*),'hits',count(*) filter(where hit),
                    'rows',(select jsonb_agg(r) from recent r),
                    'options',(select jsonb_agg(x) from (select distinct game,account,kind,pool from pull_entries) x)
                )::text from filtered
                """,game??"",account??"",kind??"",pool??"");
            return Results.Text((string)(await q.ExecuteScalarAsync())!,"application/json");
        });
    }
}
