using Npgsql;

static partial class Ledger
{
    // Serve the entire small snapshot once. All filters run locally without repeated DB round trips.
    const string CalendarJson = """
        jsonb_build_object(
            'meta', (select to_jsonb(m) from llm_metadata m),
            'releases', (select jsonb_agg(r order by ordinal) from llm_releases r),
            'milestones', (select jsonb_agg(n order by ordinal) from llm_milestones n),
            'annual', (select jsonb_agg(a order by yr) from llm_annual a)
        )
        """;

    public static void MapLlm(WebApplication app)
    {
        app.MapGet("/llm", () => Results.Content(Program.Asset("llm.html"),"text/html; charset=utf-8"));
        app.MapGet("/api/llm", (NpgsqlDataSource db) => Query(db,"select " + CalendarJson + "::text"));
    }

    // The command-line importer accepts an explicit local file, never an upload or a remote URL.
    public static async Task ImportLlm(NpgsqlDataSource db, string path)
    {
        var json=await File.ReadAllTextAsync(path);
        await using var c=await db.OpenConnectionAsync();
        await using var tx=await c.BeginTransactionAsync();
        await using var gate=Sql(c,"select pg_advisory_xact_lock(74310432)");
        await gate.ExecuteNonQueryAsync();
        await LoadLlm(c,json);
        await tx.CommitAsync();
    }

    static async Task LoadLlm(NpgsqlConnection c, string json)
    {
        await using var verify = Sql(c, "select " + CalendarJson + " = $1::jsonb", json);
        if ((bool)(await verify.ExecuteScalarAsync())!) return;
        string[] statements = [
            "insert into llm_metadata select * from jsonb_populate_record(null::llm_metadata, $1::jsonb->'meta')",
            "insert into llm_releases select * from jsonb_populate_recordset(null::llm_releases, $1::jsonb->'releases')",
            "insert into llm_milestones select * from jsonb_populate_recordset(null::llm_milestones, $1::jsonb->'milestones')",
            "insert into llm_annual select * from jsonb_populate_recordset(null::llm_annual, $1::jsonb->'annual')"
        ];
        foreach (var statement in statements)
        {
            await using var insert = Sql(c, statement + " on conflict do nothing", json);
            await insert.ExecuteNonQueryAsync();
        }
        // Check every column including links, NULLs, the month ranges and the raw spelling.
        if (!(bool)(await verify.ExecuteScalarAsync())!)
            throw new InvalidDataException("LLM 年表与所选快照不一致，导入已回滚。请核对原有数据。");
    }
}
