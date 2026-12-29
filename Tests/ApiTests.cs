using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;

partial class ApiTests
{
    static int checks;
    static void Check(bool ok,string label)
    {
        if (!ok) throw new Exception("FAIL " + label);
        Console.WriteLine($"ok {++checks} - {label}");
    }
    static async Task Main()
    {
        var schema = "test_" + Guid.NewGuid().ToString("N");
        var cs = Environment.GetEnvironmentVariable("LEDGER_DB") ?? throw new Exception("Set LEDGER_DB.");
        try
        {
            await using var server = await Program.Build(schema,0);
            await server.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
            await Run(client);
            await AnalysisChecks(server,client);
            await LlmChecks(server,client);
            await BatchChecks(server,client);
            await SeriesChecks(server,client);
            await server.StopAsync();
        }
        finally
        {
            // Only the unique schema generated above. No command targets the user's actual ledger.
            await using var c = new NpgsqlConnection(cs);
            await c.OpenAsync();
            await using var cleanup = new NpgsqlCommand($"drop schema if exists \"{schema}\" cascade", c);
            await cleanup.ExecuteNonQueryAsync();
        }
        Console.WriteLine($"PASS {checks} checks; isolated test schema removed.");
    }

    static async Task Run(HttpClient http)
    {
        async Task<JsonNode> Get(string path) => JsonNode.Parse(await http.GetStringAsync("/api/"+path))!;
        async Task<JsonNode> Post(object value,int expected=200)
        {
            using var r = await http.PostAsJsonAsync("/api/import",value);
            var body = await r.Content.ReadAsStringAsync();
            if ((int)r.StatusCode!=expected) throw new Exception($"{r.StatusCode}, expected {expected} {body}");
            return JsonNode.Parse(body)!;
        }
        Check((await http.GetStringAsync("/")).Contains("MoonLedger"),"interactive entry");
        var csv = new[] {"",await http.GetStringAsync("/samples/01"),await http.GetStringAsync("/samples/02"),
                         await http.GetStringAsync("/samples/03")};
        var scope = new { series="虚构月榜", region="CN", platform="iOS", currency="CNY", method="虚构原值", estimate="no" };
        var jan = new { batchKey="test-01", month="2025-01", scope, issue="虚构第一期", csv=csv[1],
            expectedRevision=0, videoUrl="https://video.invalid/demo",evidence="demo.png#t=15", reason=(string?)null };
        var feb = jan with { batchKey="test-02", month="2025-02", issue="虚构第二期",csv=csv[2] };
        var mar = jan with { batchKey="test-03", month="2025-03", issue="虚构第三期",csv=csv[3] };
        var attempts = await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Post(jan)));
        Check(attempts.Count(n=>n["changed"]!.GetValue<bool>())==1 && attempts.All(n=>n["id"]!.ToString()=="1"),
            "eight concurrent identical requests commit once");
        Check(!(await Post(jan with {csv="\uFEFF"+csv[1].ReplaceLineEndings("\r\n")}))["changed"]!.GetValue<bool>(),"BOM and CRLF are idempotent");
        string id=attempts[0]["scopeId"]!.ToString();
        string ranking=$"ranking?scopeId={id}&month=2025-02";
        string trend=$"trend?scopeId={id}&from=2025-01&to=2025-03&game=";
        await Post(mar);
        var gap=(await Get(trend+"paper"))["rows"]!;
        Check(gap[1]!["state"]!.ToString()=="missing" && gap[2]!["mom_pct"]==null,"calendar gap never skipped");
        var watermark=(await Post(feb))["id"]!;
        var rows=(await Get(ranking))["rows"]!.AsArray();
        JsonNode Row(string game) => rows.Single(x=>x!["game"]!.ToString()==game)!;
        Check(rows.Count==4 && Row("paper")["listed_sum"]!.GetValue<decimal>()==170.30m &&
              Row("paper")["listed_count"]!.GetValue<int>()==2,"listed sum & count");
        Check(Row("paper")["mom_pct"]!.GetValue<decimal>()==20 && Row("duck")["mom_pct"]==null,"20% growth vs zero base");
        Check(Row("orb")["state"]!.ToString()=="unlisted" && Row("kite")["state"]!.ToString()=="missing" &&
              Row("orb")["rank"]==null && Row("kite")["amount"]==null,"missing distinct from unlisted");
        var march=(await Get(ranking.Replace("2025-02","2025-03")))["rows"]!;
        Check(march[0]!["rank"]!.ToString()=="1" && march[1]!["rank"]!.ToString()=="1" &&
              march[2]!["rank"]!.ToString()=="3","competition ranking");
        Check(march[3]!["amount"]!.GetValue<decimal>()==0 && march[3]!["mom_pct"]!.GetValue<decimal>()==-100,
              "explicit zero remains ranked");
        Check((await Get(trend+"orb"))["rows"]![2]!["mom_pct"]==null,"unlisted base not zero");
        Check((await Get("revisions/1"))["evidence"]!.ToString()=="demo.png#t=15" &&
              (await Get("games")).ToJsonString().Length>0,"raw snapshot and evidence");
        var variants = new[] { scope with { currency="USD" },scope with { method="other" },
            scope with { platform="Android" },scope with { region="global" },scope with { estimate="yes" },
            scope with { series="other" },scope with { estimate="unknown" } };
        int i=0;
        foreach(var v in variants)
        {
            var imported = await Post(feb with {scope=v,batchKey="other-"+ ++i});
            string variantRank = $"ranking?scopeId={imported["scopeId"]}&month=2025-02";
            if (v.estimate=="unknown") await Post(jan with {scope=v,batchKey="unknown-jan"});
            Check((await Get(variantRank))["rows"]![0]!["mom_pct"]==null,"separate or unknown comparison "+i);
        }
        Check((await Get("scopes")).AsArray().Count==8,"eight distinct definitions");
        await Post(feb with {batchKey="duplicate"},409);
        await Post(feb with {csv=csv[2]+csv[2].Split('\n')[1]},400);
        await Post(feb with {csv=csv[2].Replace("120.30","0.12345")},400);
        await Post(feb with {csv=csv[2].Replace("unlisted,","unlisted,0")},400);
        await Post(feb with {csv=csv[2].Replace("120.30","-2")},400);
        var invalid = jan with { batchKey="invalid",scope=scope with { region="rollback" },
            csv="game,name,alias,state,amount\nnew,虚构新游戏,,listed,1\nbad,虚构冲突,纸月,listed,2" };
        await Post(invalid,409);
        Check(!(await Get("games")).AsArray().Any(n=>n!["code"]!.ToString()=="new") &&
              (await Get("scopes")).AsArray().Count==8,"failed catalog update rolls back all tables");
        await CompanyChecks(http,id);
        Check(!(await Post(jan))["changed"]!.GetValue<bool>() &&
              (await Get("games")).AsArray().Single(x=>x!["code"]!.ToString()=="paper")!["company"]!=null,
              "v1 CSV replay preserves company");
        var second=feb with {batchKey="source-b",scope=scope with {series="虚构后期榜"},
                             csv=csv[2].Replace("120.30","1.25")};
        var sid=(await Post(second))["scopeId"]!.ToString();
        await Post(second with {batchKey="source-b-04",month="2025-04"});
        var other=(await Get($"ranking?scopeId={sid}&month=2025-02"))["rows"]!;
        var otherCo=(await Get($"company-month?scopeId={sid}&month=2025-02"))["companies"]![0]!;
        Check(other[0]!["mom_pct"]==null && other[1]!["mom_pct"]==null &&
              otherCo["listed_sum"]!.GetValue<decimal>()==51.25m &&
              (await Get($"company-month?scopeId={id}&month=2025-02"))["companies"]![0]!["listed_sum"]!.GetValue<decimal>()==170.30m,
              "overlapping series stay separate, new source never borrows earlier base");
        var segments=(await Get("scopes")).AsArray().Single(x=>x!["id"]!.ToString()==sid)!["segments"]!;
        Check(segments.AsArray().Count==2 && segments[0]!["to"]!.ToString()=="2025-02" &&
              segments[1]!["from"]!.ToString()=="2025-04","actual source spans split on gaps");
        var fix=feb with { expectedRevision=1,csv=csv[2].Replace("120.30","200.50"),reason="虚构金额校正" };
        await Post(fix with {reason=null},400);
        var win=await Post(fix);
        Check(!(await Post(fix))["changed"]!.GetValue<bool>(),"revision retry is a no-op");
        await Post(feb,409);
        Check((await Get(ranking))["rows"]![0]!["listed_sum"]!.GetValue<decimal>()==250.50m &&
              (await Get(ranking+"&asOf="+watermark))["rows"]![0]!["listed_sum"]!.GetValue<decimal>()==170.30m,
              "one effective revision, historical replay");
        var conflicts=await Task.WhenAll(new[]{"3","4"}.Select(amt=>http.PostAsJsonAsync("/api/import",
            fix with {expectedRevision=2,csv=csv[2].Replace("120.30",amt)})));
        Check(conflicts.Select(r=>(int)r.StatusCode).Order().SequenceEqual(new[]{200,409}) &&
            (await Get("history?batchKey=test-02")).AsArray().Count==3,"optimistic conflict under concurrent edits");
        var exported=await http.GetStringAsync("/api/"+ranking+"&format=csv&asOf="+win["id"]);
        Check(exported.Contains("200.5000") && exported.Contains("250.5000") && exported.Contains("纸月"),
              "UTF-8 historical CSV");
        var special=jan with {month="2025-04",batchKey="special",
            csv="game,name,alias,state,amount\nedge,\"=虚构,引号's\",,listed,9999999999999999.1234" };
        await Post(special);
        var edge=await http.GetStringAsync("/api/"+ranking.Replace("2025-02","2025-04")+"&format=csv");
        Check(edge.Contains("\"'=虚构,引号's\"") && edge.Contains("9999999999999999.1234"),
              "quoted commas, formula guard, numeric precision");
        var est = jan with {batchKey="est-01",scope=scope with {estimate="yes",series="虚构估算校验"},
            csv="game,name,alias,state,amount,cn_ios,cn_android_multiplier\npaper,虚构·纸月牧场,,listed,100,25,2"};
        await Post(est with {csv=est.csv.Replace("25,2","25,3")},400);
        await Post(est with {csv=est.csv.Replace("25,2","101,2")},400);
        await Post(est with {evidence=null},400);
        var first=await Post(est);
        string estId=first["scopeId"]!.ToString();
        string reportPath=$"ranking?scopeId={estId}&month=2025-01";
        var point=(await Get(reportPath))["rows"]![0]!;
        Check(point["amount"]!.GetValue<decimal>()==150 && point["cn_android_estimate"]!.GetValue<decimal>()==50 &&
              point["disclosed_amount"]!.GetValue<decimal>()==100,"estimate is separate and included once");
        Check(!(await Post(est))["changed"]!.GetValue<bool>(),"estimate replay");
        var secondEst=est with {month="2025-02",batchKey="est-02",csv=est.csv.Replace("25,2","25,")};
        await Post(secondEst);
        var result=(await Get($"ranking?scopeId={estId}&month=2025-02"))["rows"]![0]!;
        Check(result["mom_pct"]==null && result["cn_android_estimate"]==null &&
              result["disclosed_mom_pct"]!.GetValue<decimal>()==0,"missing factor is not zero, default MoM gated");
        var co=(await Get($"company-month?scopeId={estId}&month=2025-01"))["companies"]![0]!;
        Check(co["listed_sum"]!.GetValue<decimal>()==150 && co["disclosed_sum"]!.GetValue<decimal>()==100,
              "company aggregation uses estimate");
        var fraction = est with {month="2025-03",batchKey="est-03",csv=est.csv.Replace("25,2","25,2.7")};
        await Post(fraction);
        var partial = new {month="2025-04",batchKey="est-04",est.scope,est.csv,est.issue,est.evidence,
            expectedRevision=0,partial=true};
        await Post(partial);
        await Post(est with {month="2025-05",batchKey="est-05",csv=est.csv.Replace("25,2","25,3.5")});
        var series=(await Get($"trend?scopeId={estId}&from=2025-03&to=2025-05&game=paper"))!;
        var pts=series["rows"]!;
        Check(pts[0]!["amount"]!.GetValue<decimal>()==167.5m && pts[2]!["amount"]!.GetValue<decimal>()==187.5m,
            "fractional 2.7 and 3.5 multipliers remain exact");
        Check(pts[1]!["amount"]!.GetValue<decimal>()==150m && pts[1]!["rank"]==null &&
            pts[1]!["listed_sum"]==null && series["partialMonths"]![0]!.ToString()=="2025-04",
            "partial observations visible without monthly rank or sum");
        Check(pts[1]!["disclosed_mom_pct"]==null && pts[2]!["disclosed_mom_pct"]==null &&
            pts[1]!["mom_pct"]==null && pts[2]!["mom_pct"]==null,"partial blocks both adjacent comparisons");
        var partialCompany=await Get($"company-month?scopeId={estId}&month=2025-04");
        Check(partialCompany["partial"]!.GetValue<bool>() && partialCompany["companies"]!.AsArray().Count==0,
            "partial cannot become company statistics");
        var excluded = new {month="2025-06",batchKey="est-06",est.scope,est.issue,est.evidence,expectedRevision=0,
            csv=est.csv.Replace("25,2","25,3.5"),excludePrevious=new[]{"paper"}};
        await Post(excluded);
        var blocked=(await Get($"ranking?scopeId={estId}&month=2025-06"))["rows"]![0]!;
        Check(blocked["mom_pct"]==null && blocked["disclosed_mom_pct"]==null,"coverage exclusions respected");
        var printed = est with {month="2025-07",batchKey="est-07",
            csv=est.csv.Replace("multiplier\n","multiplier,cn_android_printed\n").Replace("25,2","25,3.5,85")};
        await Post(printed with {csv=printed.csv.Replace(",85",",-1")},400);
        await Post(printed with {csv=printed.csv.Replace("3.5,85",",85")},400);
        await Post(printed with {evidence=null},400);
        await Post(printed);
        var seven=(await Get($"ranking?scopeId={estId}&month=2025-07"))["rows"]![0]!;
        Check(seven["amount"]!.GetValue<decimal>()==185m && seven["cn_android_printed"]!.GetValue<decimal>()==85m &&
              seven["cn_android_multiplier"]!.GetValue<decimal>()==3.5m,"printed estimate wins once, original factor retained");
        Check(seven["mom_pct"]==null && seven["disclosed_mom_pct"]!.GetValue<decimal>()==0,"source switch stops estimated comparison");
        Check(!(await Post(printed))["changed"]!.GetValue<bool>(),"printed CSV replay");
        await Post(printed with {month="2025-08",batchKey="est-08",csv=printed.csv.Replace(",85",",0")});
        var eight=(await Get($"ranking?scopeId={estId}&month=2025-08"))["rows"]![0]!;
        Check(eight["amount"]!.GetValue<decimal>()==100 && eight["cn_android_estimate"]!.GetValue<decimal>()==0 &&
              eight["mom_pct"]!=null,"explicit printed zero overrides formula, matching basis remains comparable");
        var agg = printed with {month="2025-09",batchKey="est-09",
            csv=printed.csv.Replace("printed\n","printed,region_basis,overseas_ios,overseas_android\n")+",overseas_aggregate,40,35"};
        await Post(agg with {csv=agg.csv.Replace(",40,35",",40,36")},400);
        await Post(agg with {csv=agg.csv.Replace("overseas_aggregate","listed_regions")},400);
        await Post(agg with {csv=agg.csv.Replace(",40,35",",40,")},400);
        await Post(agg);
        var overseas=(await Get($"ranking?scopeId={estId}&month=2025-09"))["rows"]![0]!;
        Check(overseas["amount"]!.GetValue<decimal>()==185m && overseas["overseas_ios"]!.GetValue<decimal>()==40m &&
              overseas["overseas_android"]!.GetValue<decimal>()==35m,"overseas mobile subtotal counted once");
        Check(overseas["mom_pct"]==null && overseas["disclosed_mom_pct"]==null,"incompatible regional coverage");
        var download=await http.GetStringAsync($"/api/ranking?scopeId={estId}&month=2025-09&format=csv");
        Check(download.Contains("overseas_aggregate") && download.Contains("全部外服手机汇总"),"regional export label");
        Check(!(await Post(agg))["changed"]!.GetValue<bool>(),"aggregate replay idempotent");
    }
}
