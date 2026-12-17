using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

partial class ApiTests
{
    static async Task AnalysisChecks(WebApplication server,HttpClient http)
    {
        var db=server.Services.GetRequiredService<NpgsqlDataSource>();
        async Task<long> Count(string sql)
        {
            await using var cmd=db.CreateCommand(sql);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        async Task<JsonNode> Get(string path)=>JsonNode.Parse(await http.GetStringAsync("/api/"+path))!;
        async Task<JsonNode> Read(string name,string month) =>
            (await Get($"analysis?games={Uri.EscapeDataString(name)}&from={month}&to={month}"))["rows"]!
                  .AsArray().Single(r=>r!["game"]!.ToString()==name)!;
        await Program.ImportHistory(server,false);
        await Program.ImportHistory(server,true);
        Check(await Count("select count(*) from analysis_archive")==14,"demo replay stable");
        var june=await Read("模拟·灯塔农场","2025-06");
        Check(june["low"]!.ToString()=="46" && june["high"]!.ToString()=="52" &&
              june["representative"]!.GetValue<decimal>()==49,"demo range midpoint");
        var upper=await Read("模拟·云间乐园","2025-06");
        Check(upper["low"]==null && upper["representative"]==null && upper["plotValue"]!.ToString()=="42","upper only");
        var calendar=await Get("analysis?games=模拟·灯塔农场&from=2025-05&to=2025-06");
        Check(calendar["calendar"]![1]!["events"]!.AsArray().Count==1,"simulated event and study");
        Check(await Count("select count(*) from analysis_archive where title='模拟·月光航邮' and period='2025-03-01'")==0,"missing month stays absent");
        var payload=JsonNode.Parse(Program.Asset("samples.weather.json"))!;
        async Task<JsonNode> Push(int expected)
        {
            using var resp=await http.PostAsJsonAsync("/api/series/import",payload);
            Check((int)resp.StatusCode==expected,"series response "+expected);
            return JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        }
        Check((await Push(200))["inserted"]!.GetValue<int>()==3 && (await Push(200))["inserted"]!.GetValue<int>()==0,"non-game idempotence");
        payload["unit"]="F";await Push(409);payload["unit"]="℃";
        payload["points"]![0]!["value"]=999;
        payload["points"]!.AsArray().Add(new {entity="station-a",period="2025-03",value=20});
        await Push(409);
        var result=await Get("series?dataset=weather-demo&entity=station-a&from=2025-01&to=2025-04");
        var points=result["points"]!.AsArray();
        Check(points.Count==4 && points[0]!["value"]!.GetValue<decimal>()==10 &&
            points[1]!["change"]!.GetValue<decimal>()==2.5m && points[2]!["value"]==null &&
            points[3]!["change"]==null,"rollback and explicit gaps");
    }
}
