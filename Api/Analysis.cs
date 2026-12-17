using Npgsql;
using System.Text.Json;
using System.Globalization;

static partial class Ledger
{
    // The demo is opt-in at the API level. It must never overwrite a local archive.
    public static async Task LoadArchive(NpgsqlDataSource db, bool replay)
    {
        await using var c=await db.OpenConnectionAsync();
        await using var tx=await c.BeginTransactionAsync();
        await using var gate=Sql(c,"select pg_advisory_xact_lock(74310432)");
        await gate.ExecuteNonQueryAsync();
        var json=Program.Asset("trends.json");
        await using var seed=Sql(c,"""
            insert into analysis_archive(source,period,title,doc)
            select d->>'source', ((d->>'month')||'-01')::date, d->>'game', d
            from jsonb_array_elements($1::jsonb) d
            on conflict do nothing
            """,json);
        int added=await seed.ExecuteNonQueryAsync();
        await using var check=Sql(c,"""
            select not exists (
                select d from jsonb_array_elements($1::jsonb) d
                except select doc from analysis_archive
            ) and not exists (
                select doc from analysis_archive
                except select d from jsonb_array_elements($1::jsonb) d
            )
            """,json);
        if(await check.ExecuteScalarAsync() is not true)
            throw new InvalidDataException("归档与模拟样例不一致，请用独立数据库或跳过样例导入。");
        await LoadBanners(c);
        await LoadLlm(c,Program.Asset("models.json"));
        await tx.CommitAsync();
        Console.WriteLine($"MoonLedger demo: {added} new simulated observations");
    }

    const string CatalogSql="""
        select json_build_object(
            'games',coalesce(array_agg(distinct title order by title) filter(where doc->>'kind'<>'aggregate'),'{}'),
            'sources',coalesce(array_agg(distinct source order by source),'{}'),
            'from',to_char(min(period),'YYYY-MM'),
            'to',to_char(max(period),'YYYY-MM')
        )::text from analysis_values
        """;

    public static void MapAnalysis(WebApplication app)
    {
        app.MapGet("/api/analysis/catalog",(NpgsqlDataSource db)=>Query(db,CatalogSql));
        app.MapGet("/api/analysis",Analyze);
    }

    record Reading(string Month,string Source,string Game,string Kind,decimal? Low,decimal? High,
        string Scope,string Reason,string Raw,JsonElement Evidence,string Url,string Stamp,string Rank,string Company,
        decimal? Reference=null,string? Correction=null,string? PriorReason=null,string? OriginalHeader=null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] JsonElement? Audit=null)
    {
        [System.Text.Json.Serialization.JsonIgnore] public int Index=>Input.Month(Month).Year*12+Input.Month(Month).Month;
        public decimal? Representative=>Kind switch { "point"=>Low, "range"=>(Low+High)/2m, _=>null };
        public decimal? PlotValue=>Kind=="upper"?High:Representative;
        public string Basis=>Kind is "range" or "point" ? "estimate" : Kind;
        public bool Follows(Reading p)=>Index==p.Index+1 && Basis==p.Basis && Scope==p.Scope && Source==p.Source && Game==p.Game;
        [System.Text.Json.Serialization.JsonIgnore] public decimal Value => PlotValue!.Value;
        public string Label=>Kind switch { "point"=>"单值估算", "upper"=>"仅最高值", "range"=>"区间中点估算",
            "aggregate"=>"聚合小计", _=>Reference!=null?"原读性质待核":"待核" };
    }

    static string Show(Reading r)=>r.Kind switch {
        "range"=>$"中点估算 {Num(r.Value)} 万（原区间 {Num(r.Low!.Value)}–{Num(r.High!.Value)} 万）",
        "upper"=>$"上限 {Num(r.Value)} 万",
        _=>$"估算 {Num(r.Value)} 万"
    };

    static async Task<IResult> Analyze(NpgsqlDataSource db,string games,string from,string to,string? source,CancellationToken ct)
    {
        var names=games.Split(',',StringSplitOptions.TrimEntries).Distinct().ToArray();
        var start=Input.Month(from);var end=Input.Month(to);
        if(names.Length is <1 or >4 || names.Any(n=>n.Length is 0 or >120) ||
           start>end || end>=start.AddMonths(360) || source?.Length>200)
            throw new InputError("请选择 1 至 4 款游戏，月份按先后排列，最多 360 个月。");
        await using var c=await db.OpenConnectionAsync(ct);
        await using var cmd=Sql(c,"""
            select (v.doc || case when audit.body is null then '{}'::jsonb
                        else jsonb_build_object('audit',audit.body) end)::text
            from analysis_values v
            left join lateral (
                select body from revenue_audits r
                where r.source=v.source and r.period=v.period and r.title=v.title
                order by revision desc limit 1
            ) audit on true
            where period between $1 and $2 and ($3='' or source=$3)
              and (title=any($4) or doc->>'kind'='aggregate')
            order by period, source, title
            """, start,end,source??"",names);
        var rows=new List<Reading>();
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            rows.Add(JsonSerializer.Deserialize<Reading>(reader.GetString(0),Json)!);
        var total=12*(end.Year-start.Year)+end.Month-start.Month+1;
        var insights=names.SelectMany(name=>Explain(name,rows.Where(r=>r.Game==name && r.Kind!="aggregate").ToArray(),total)).ToList();
        if(names.Length>1) {
            // Only compare games when every selection has the same measurement basis.
            var common=rows.Where(r=>r.Kind is "point" or "upper" or "range")
                .GroupBy(r=>(r.Month,r.Source,r.Basis,r.Scope))
                .Where(g=>g.Select(r=>r.Game).Distinct().Count()==names.Length).ToArray();
            if(common.Length==0)
                insights.Insert(0,"所选游戏没有同时满足来源、口径和比较方式一致的月份。图中仅分别展示各自走势。");
            else {
                var latest=common[^1];
                var items=string.Join("，",latest.Select(r=>$"{r.Game} {Show(r)}"));
                insights.Insert(0,$"可同口径对照 {common.Select(g=>g.Key.Month).Distinct().Count()} 个月。最近一次为 {latest.Key.Month}（{latest.Key.Source}），{items}。");
            }
        }
        await reader.DisposeAsync();
        var calendar=await Calendar(c,start,end,names,source,ct);
        return Results.Ok(new {rows,insights,calendar});
    }

    static string Num(decimal n)=>n.ToString("#,0.########",CultureInfo.InvariantCulture);
    static string Change(decimal prev,decimal next)=>next==prev?"持平":(next>prev?"增加":"减少")+Num(Math.Abs(next-prev))+" 万";
    static IEnumerable<string> Explain(string name,Reading[] all,int total)
    {
        var good=all.Where(r=>r.Kind!="review").ToArray();
        int hold=all.Count(r=>r.Kind=="review");
        int missing=total-all.Select(r=>r.Month).Distinct().Count();
        if(good.Length==0) {
            yield return $"{name}在所选范围内无可绘制值。{hold} 条待核，{missing} 个月未收录。";
            yield break;
        }
        var runs=new List<List<Reading>>();
        foreach(var source in good.GroupBy(r=>r.Source))
        foreach(var r in source) {
            if(runs.Count==0 || !r.Follows(runs[^1][^1]))runs.Add([]);
            runs[^1].Add(r);
        }
        var longest=runs.Where(g=>g.Count>=2).OrderByDescending(g=>g.Count).ThenByDescending(g=>g[^1].Month).ToList();
        foreach(var series in longest.DistinctBy(g=>(g[0].Source,g[0].Basis)).Take(4)) {
            var a=series[0];var b=series[^1];var prev=series[^2];var peak=series.MaxBy(r=>r.Value)!;
            var basis=a.Source;
            var label=a.Kind=="upper"?"仅最高值":series.Any(r=>r.Kind=="range")?"估算值 · 区间取中点":"单值估算";
            var prefix=$"{name} · {basis} · {label}（{a.Month} 至 {b.Month}）";
            string pct=prev.Value==0?"":$"（{((b.Value-prev.Value)/prev.Value).ToString("+0.0%;-0.0%;0%",CultureInfo.InvariantCulture)}）";
            yield return $"{prefix}，段内峰值在 {peak.Month}，{Show(peak)}。{b.Month} {Show(b)}，较 {prev.Month} {Change(prev.Value,b.Value)}{pct}。";
        }
        if(good.Length>0 && longest.Count==0){
            var only=good[^1];
            yield return $"{name} · {only.Source} · {only.Month} {Show(only)}。";
        }
        var last=all.LastOrDefault(r=>r.Kind=="review");
        string why=last==null?"":$" {last.Month} 待核，{(last.Reason.Length>65?last.Reason[..65]+"…":last.Reason)}";
        var gaps=longest.Count==0?"没有连续同口径月份，未计算变化。":runs.Count>1?"同口径单值与中点连续比较，上限单独比较。各取最长连续段。":"";
        if(hold+missing>0 || gaps!="")
            yield return $"{name}有 {good.Length} 条可绘制记录，{hold} 条待核，{missing} 个月未收录。{gaps}{why}";
    }
}
