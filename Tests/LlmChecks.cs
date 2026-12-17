using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

partial class ApiTests
{
    static async Task LlmChecks(WebApplication server, HttpClient http)
    {
        var original=JsonNode.Parse(Program.Asset("models.json"));
        async Task<JsonNode> Read() => JsonNode.Parse(await http.GetStringAsync("/api/llm"))!;
        var snapshot=await Read();
        Check(JsonNode.DeepEquals(snapshot,original), "llm snapshot matches all archived fields");
        var releases=snapshot["releases"]!.AsArray();
        Check(releases.Count==5 && snapshot["milestones"]!.AsArray().Count==2 &&
              snapshot["milestones"]![1]!["period"]!.ToString()=="2025.02–04",
              "simulated model data and month precision");
        Check(snapshot["annual"]![0]!["broad"]==null,"missing annual figure preserved");

        // This server uses an isolated temporary schema. A conflicting local edit must not be overwritten.
        var db=server.Services.GetRequiredService<NpgsqlDataSource>();
        await using var change=db.CreateCommand("update llm_releases set name='changed' where ordinal=1");
        await change.ExecuteNonQueryAsync();
        bool rejected=false;
        try { await Program.ImportHistory(server,false); }
        catch (InvalidDataException e) when (e.Message.Contains("LLM")) { rejected=true; }
        Check(rejected && (await Read())["releases"]![0]!["name"]!.ToString()=="changed","llm rejects changed rows");
        await using var remove=db.CreateCommand("delete from llm_releases where ordinal=1");
        await remove.ExecuteNonQueryAsync();
        await Program.ImportHistory(server,false);
        Check(JsonNode.DeepEquals(await Read(),original),"llm missing row restored without duplicates");
    }
}
