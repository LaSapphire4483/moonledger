using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

partial class ApiTests
{
    static async Task SeriesChecks(WebApplication server, HttpClient http)
    {
        const string url = "/api/series/";
        const string edit = url+"weather-demo/revisions";
        const string read = "/api/series?dataset=weather-demo&entity=station-a&from=2025-01&to=2025-04";
        var db = server.Services.GetRequiredService<NpgsqlDataSource>();
        async Task Execute(string sql)
        {
            await using var cmd = db.CreateCommand(sql);
            await cmd.ExecuteNonQueryAsync();
        }
        async Task<bool> Counts(int current, int rows)
        {
            await using var cmd = db.CreateCommand("""
                select current_revision = $1
                  and (select count(*) from series_revisions where dataset=d.dataset)=$1
                  and (select count(*) from series_points where dataset=d.dataset)=3
                  and (select count(*) from series_point_versions where dataset=d.dataset)=$2
                from series_datasets d where dataset='weather-demo'
                """);
            cmd.Parameters.AddWithValue(current);
            cmd.Parameters.AddWithValue(rows);
            return await cmd.ExecuteScalarAsync() is true;
        }
        async Task<JsonNode> Get(string path) => JsonNode.Parse(await http.GetStringAsync(path))!;
        async Task<JsonNode> Send(string path, object payload, int expected=200)
        {
            using var res = await http.PostAsJsonAsync(path, payload);
            if ((int)res.StatusCode != expected) throw new Exception($"{path} expected {expected}, got {res.StatusCode}");
            return expected == 200 ? JsonNode.Parse(await res.Content.ReadAsStringAsync())! : new JsonObject();
        }
        var weather = JsonNode.Parse(Program.Asset("samples.weather.json"))!;
        // AnalysisChecks already imported twice and rejected a conflicting mixed batch.
        var third = await Send(url+"import",weather);
        Check(third["unchanged"]!.ToString()=="3" && await Counts(1,3), "three imports and mixed conflict leave one baseline");
        var original = await Get(read);
        var change = new { requestId="weather-demo-fix-001", expectedRevision=1, reason="模拟复核：二月原始录入多记 1 ℃",
            evidence="demo:weather-check-02",points=new[] { new { entity="station-a", period="2025-02", value=11.5m } } };
        await Send(edit,change with { reason="" },400);
        await Send(edit,change with { points=[change.points[0] with {value=12.5m}] },400);
        using var cross = new HttpRequestMessage(HttpMethod.Post,edit){ Content=JsonContent.Create(change) };
        cross.Headers.Add("Origin","https://outside.invalid");
        Check((int)(await http.SendAsync(cross)).StatusCode==403 && await Counts(1,3), "cross-site, blank reason and no-op do not write");

        // Simulate a database failure between header and first point. Test schema only.
        await Execute("""
            create function stop_delta() returns trigger language plpgsql as $$
            begin
              if exists (select from series_revisions where dataset=new.dataset and revision=new.revision)
              then raise exception 'synthetic interruption'; end if;
              return new;
            end $$;
            create trigger interrupt before insert on series_point_versions for each row execute function stop_delta();
            """);
        try { await Send(edit,change,500); }
        finally { await Execute("drop trigger interrupt on series_point_versions; drop function stop_delta()"); }
        Check(await Counts(1,3) && JsonNode.DeepEquals(original,await Get(read)), "interrupted write leaves no header or points");

        await Send(edit,change); // Ignore response and retry.
        var receipt=await Send(edit,change);
        Check(JsonNode.DeepEquals(await Send(edit,change),receipt) && receipt["revision"]!.ToString()=="2" &&
              receipt["changed"]!.ToString()=="1" && await Counts(2,4), "lost receipt, three submissions, one delta");
        var history=await Get(receipt["href"]!.ToString());
        var delta=history["changes"]![0]!;
        Check(delta["oldValue"]!.GetValue<decimal>()==12.5m && delta["newValue"]!.GetValue<decimal>()==11.5m &&
              history["reason"]!.ToString()==change.reason && history["evidence"]!.ToString()==change.evidence &&
              history["previousRevision"]!.ToString()=="1", "before, after, reason and evidence");
        await Send(edit,change with { reason="不同内容" },409);
        await Send(edit,change with { requestId="stale" },409);
        await Send(url+"import",weather,409);
        var next=await Get(read);
        var pts=next["points"]!;
        Check(await Counts(2,4) && JsonNode.DeepEquals(original,await Get(read+"&asOf=1")) &&
            JsonNode.DeepEquals(next,await Get(read+"&asOf=2")) && original["digest"]!.ToString()!=next["digest"]!.ToString()
            && pts[1]!["changeText"]!.ToString()=="1.5" && pts[2]!["value"]==null && pts[3]!["change"]==null
            && next["insights"]![1]!.ToString().Contains("2025-04"), "fixed revision reproduces calendar, digest and peak");
        Check((int)(await http.GetAsync(read+"&asOf=3")).StatusCode==404 &&
              (int)(await http.GetAsync(edit+"/0")).StatusCode==404,"unknown revision never falls back");

        weather["dataset"]="concurrent";
        var initial=await Task.WhenAll(Enumerable.Range(0,5).Select(_=>Send(url+"import",weather)));
        Check(initial.Count(x=>x["inserted"]!.ToString()=="3")==1,"concurrent dataset registration");
        const string other=url+"concurrent/revisions";
        var competing=await Task.WhenAll(Enumerable.Range(0,2).Select(i=>http.PostAsJsonAsync(other,
            change with {requestId="competing-"+i, points=[change.points[0] with {value=7+i}]})));
        Check(competing.Select(r=>(int)r.StatusCode).Order().SequenceEqual(new[]{200,409}),"one writer per base version");
        var many=change with { requestId="parallel",expectedRevision=2,points=[
            change.points[0] with {value=0},change.points[0] with {entity="later",value=10.50m}] };
        var retries=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Send(other,many)));
        var reordered=await Send(other,many with {points=[many.points[1] with {value=10.5m},many.points[0]]});
        Check(reordered["revision"]!.ToString()=="3" && retries.All(x=>JsonNode.DeepEquals(x,reordered)),
            "same request serialized, order and trailing zeros canonicalized");
        var query=read.Replace("weather-demo","concurrent");
        Check((await Get(query))["points"]![1]!["valueText"]!.ToString()=="0" &&
            (int)(await http.GetAsync(query.Replace("station-a","later")+"&asOf=2")).StatusCode==404,
            "zero retained and later entity hidden from earlier versions");
        weather["points"]=JsonNode.Parse("""[{"entity":"station-a","period":"2025-05","value":-2.75}]""");
        Check((await Send(url+"import",weather))["revision"]!.ToString()=="4" &&
            JsonNode.DeepEquals(await Send(other,many),reordered), "old import appends, old receipt survives later versions");
    }
}
