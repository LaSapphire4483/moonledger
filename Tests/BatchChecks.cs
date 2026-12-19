using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

partial class ApiTests
{
    static async Task BatchChecks(WebApplication server, HttpClient http)
    {
        var db=server.Services.GetRequiredService<NpgsqlDataSource>();
        async Task Execute(string sql)
        {
            await using var cmd=db.CreateCommand(sql);
            await cmd.ExecuteNonQueryAsync();
        }
        async Task<JsonNode> Get(string path)=>JsonNode.Parse(await http.GetStringAsync("/api/"+path))!;
        async Task<JsonNode> Post(object body, int expected=200, string path="import/batch")
        {
            using var response=await http.PostAsJsonAsync("/api/"+path,body);
            var text=await response.Content.ReadAsStringAsync();
            if((int)response.StatusCode!=expected) throw new Exception($"{response.StatusCode}: {text}");
            return JsonNode.Parse(text)!;
        }
        string Csv(int amount)=>$"game,name,alias,state,amount\nbranch,模拟·折页岛,,listed,{amount}\n";
        var scope=new {series="模拟·观测",region="CN",platform="iOS",currency="CNY",method="模拟",estimate="yes"};
        var sheets=Enumerable.Range(1,3).Select(i=>new {
            batchKey=$"slice-{i}",month=$"2025-0{i}",scope,issue=$"模拟{i}期",
            evidence=$"mock-{i}.png",videoUrl=$"https://a.invalid/{i}",
            expectedRevision=0,reason=(string?)null,csv=Csv(i*10000)
        }).ToArray();
        const string analysis="analysis?games=模拟·折页岛&from=2025-01&to=2025-03";
        async Task<List<JsonNode?>> Plot()=>(await Get(analysis))["rows"]!.AsArray()
            .Where(r=>r!["game"]!.ToString()=="模拟·折页岛").ToList();

        // Fail inside the second transaction, after its revision has been written.
        // Only the test schema has this trigger. No fault switches in production.
        await Execute("""
            create function stop_second() returns trigger language plpgsql as $$
            begin
                if exists(select from revisions where id=new.revision_id and batch_key='slice-2')
                    then raise exception 'simulated interruption'; end if;
                return new;
            end $$;
            create trigger stop_second before insert on observations
                for each row execute function stop_second();
            """);
        using(var stopped=await http.PostAsJsonAsync("/api/import/batch",sheets))
            Check((int)stopped.StatusCode==500,"controlled interruption during month two");
        await Execute("drop trigger stop_second on observations; drop function stop_second()");
        Check((await Plot()).Count==1 && (await Get("history?batchKey=slice-2")).AsArray().Count==0,
            "first month committed, second rolled back, third not started");
        var resumed=(await Post(sheets))["completed"]!.AsArray();
        Check(resumed.Select(r=>r!["changed"]!.GetValue<bool>()).SequenceEqual(new[]{false,true,true}),
            "resubmit original body to resume");
        var third=(await Post(sheets))["completed"]!.AsArray();
        Check(third.All(r=>!r!["changed"]!.GetValue<bool>()) && (await Plot()).Count==3,
            "third run has no additional observations");
        var feb=sheets[1];
        var other=feb with {batchKey="slice-alt",csv=Csv(36000),videoUrl="https://b.invalid/2",evidence="mock-alt.png"};
        var contested=new[]{sheets[0],other,sheets[2]};
        var failed=await Post(contested,409);
        var id=failed["conflictId"]!.GetValue<long>();
        Check(failed["failedIndex"]!.GetValue<int>()==1 && failed["completed"]!.AsArray().Count==1 &&
            (await Post(contested,409))["conflictId"]!.GetValue<long>()==id,"repeat conflict returns same evidence");
        var pair=await Get($"import/conflicts/{id}");
        Check(pair["baseline"]!["videoUrl"]!.ToString()==feb.videoUrl && pair["incoming"]!["videoUrl"]!.ToString()==other.videoUrl &&
            pair["baseline"]!["csv"]!.ToString().TrimEnd()==feb.csv.TrimEnd() &&
            pair["incoming"]!["csv"]!.ToString().TrimEnd()==other.csv.TrimEnd() &&
            (await Plot())[1]!["plotValue"]!.GetValue<decimal>()==2,"both originals retained, no double counting");
        var fix=feb with {expectedRevision=1,csv=other.csv,reason="模拟复核第二份来源",videoUrl=other.videoUrl,evidence=other.evidence};
        var receipt=await Post(fix,200,"import");
        var diff=await Get($"revisions/{receipt["id"]}/changes");
        var line=diff["changes"]![0]!;
        Check(line["before"]!.GetValue<decimal>()==20000 && line["after"]!.GetValue<decimal>()==36000 &&
            diff["reason"]!.ToString()==fix.reason && diff["previousId"]!.ToString()==pair["baselineId"]!.ToString(),
            "revision exposes original-unit delta, reason and baseline");
        await Post(sheets);
        var final=await Plot();
        var history=(await Get("history?batchKey=slice-2")).AsArray();
        Check(final.Count==3 && final[1]!["plotValue"]!.GetValue<decimal>()==3.6m &&
            final[1]!["url"]!.ToString()==other.videoUrl && history.Count==2 &&
            history[1]!["conflict_ids"]!.AsArray().Count==1,"old batch replay cannot undo correction or duplicate conflicts");
        var independent=feb with {batchKey="slice-b",scope=scope with {series="模拟·其他来源"},csv=Csv(70000)};
        await Post(new[]{independent});
        Check((await Plot()).Where(x=>x!["month"]!.ToString()=="2025-02")
            .Select(x=>x!["source"]!.ToString()).Distinct().Count()==2,"different sources stay separate");
    }
}
