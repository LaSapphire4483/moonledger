using System.Net.Http.Json;
using System.Text.Json.Nodes;

partial class ApiTests
{
    static async Task CompanyChecks(HttpClient http,string id)
    {
        async Task<JsonNode> Get(string path) => JsonNode.Parse(await http.GetStringAsync("/api/"+path))!;
        async Task<long> Put(string game,string? company,long expectedVersion=0)
        {
            using var response=await http.PutAsJsonAsync($"/api/games/{game}/company",new {company,expectedVersion});
            response.EnsureSuccessStatusCode();
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["version"]!.GetValue<long>();
        }
        string Report(string month) => $"company-month?scopeId={id}&month=2025-{month}";
        var empty=await Get(Report("01"));
        Check(empty["companies"]!.AsArray().Count==0 && empty["unassigned_listed_count"]!.GetValue<int>()==4,
              "unassigned games never pooled");
        long duck=await Put("duck","  虚构　Ａ  社 ");
        Check(duck==await Put("duck","虚构 a 社"),"NFKC whitespace and case retry");
        var jan=(await Get(Report("01")))["companies"]![0]!;
        Check(jan["listed_sum"]!.GetValue<decimal>()==0 && jan["games"]![0]!["share_pct"]==null &&
              jan["coverage_changed"]==null,"zero denominator and absent prior month");
        await Put("paper","虚构 A 社");
        await Put("orb","虚构 A 社");
        long kite=await Put("kite","虚构 B 社");
        var feb=await Get(Report("02"));
        var a=feb["companies"]!.AsArray().Single(x=>x!["company"]!.ToString()=="虚构 A 社")!;
        var b=feb["companies"]!.AsArray().Single(x=>x!["company"]!.ToString()=="虚构 B 社")!;
        Check(a["listed_sum"]!.GetValue<decimal>()==170.3m &&
              a["games"]![0]!["share_pct"]!.GetValue<decimal>()==70.64m &&
              a["games"]![1]!["share_pct"]!.GetValue<decimal>()==29.36m,"scoped shares use only listed amounts");
        Check(a["coverage_changed"]!.GetValue<bool>() && a["previous_listed_count"]!.GetValue<int>()==3 &&
              a["listed_count"]!.GetValue<int>()==2 && a["games"]![2]!["share_pct"]==null &&
              a["games"]![2]!["state"]!.ToString()=="unlisted","member-level coverage and unlisted");
        Check(b["listed_sum"]==null && b["games"]![0]!["state"]!.ToString()=="missing" &&
              b["games"]![0]!["amount"]==null,"missing-only group has null sum");
        var unknown=(await Get("scopes")).AsArray().Single(x=>x!["estimate"]!.ToString()=="unknown")!;
        Check((await Get($"company-month?scopeId={unknown["id"]}&month=2025-02"))["companies"]!.AsArray().Count==0,
              "no company shares under unknown definition");
        long corrected=await Put("kite","虚构 A 社",kite);
        Check((await Get(Report("02")))["companies"]!.AsArray().Count==1 &&
              (await Get(Report("02")+"&companyAsOf="+kite+"&asOf="+feb["asOf"]))["companies"]!.AsArray().Count==2,
              "corrected assignment and dual snapshot replay");
        using var conflict=await http.PutAsJsonAsync("/api/games/kite/company",new {company="旧稿",expectedVersion=kite});
        Check((int)conflict.StatusCode==409,"stale correction rejected");
        await Put("kite",null,corrected);
        Check((await Get(Report("01")))["unassigned_listed_count"]!.GetValue<int>()==1 &&
              (await Get(Report("02")+"&companyAsOf=0"))["companies"]!.AsArray().Count==0,
              "explicit clear and original assignment snapshot");
    }
}
