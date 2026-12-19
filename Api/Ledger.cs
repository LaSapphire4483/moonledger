using Npgsql;
using System.Text.Json;

static partial class Ledger
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static NpgsqlCommand Sql(NpgsqlConnection c, string query, params object[] args)
    {
        var cmd = new NpgsqlCommand(query, c);
        foreach (var value in args) cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        return cmd;
    }

    public static async Task Initialize(NpgsqlDataSource db, string schema)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        // The caller validates the private schema identifier. Transaction covers bootstrap DDL.
        await using var cmd = Sql(connection, $"""
            select pg_advisory_xact_lock(74310431);
            create schema if not exists "{schema}";
            {Program.Asset("schema.sql")}
            {Program.Asset("series.sql")}
            {Program.Asset("analysis.sql")}
            {Program.Asset("banners.sql")}
            {Program.Asset("llm.sql")}
            """);
        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    public static async Task<Receipt> Import(NpgsqlDataSource db, Sheet sheet, bool replayHistory = false)
    {
        var rows = Input.Parse(sheet);
        sheet = sheet with { Csv = sheet.Csv.TrimStart('\uFEFF').ReplaceLineEndings("\n").TrimEnd('\n') };
        var s = sheet.Scope;
        var data = JsonSerializer.Serialize(rows, Json);
        var payload = JsonSerializer.Serialize(sheet, Json);
        await using var c = await db.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        // One writer for this small local ledger. IDs allocated after this lock order committed snapshots.
        await using var gate = Sql(c,"select pg_advisory_xact_lock(74310431)");
        await gate.ExecuteNonQueryAsync();
        await using var insertScope = Sql(c,"""
            insert into scopes(series,region,platform,currency,method,estimate)
            values($1,$2,$3,$4,$5,$6) on conflict do nothing
            """,s.Series,s.Region,s.Platform,s.Currency,s.Method,s.Estimate);
        await insertScope.ExecuteNonQueryAsync();
        await using var scope = Sql(c,"""
            select id from scopes where (series,region,platform,currency,method,estimate)=($1,$2,$3,$4,$5,$6)
            """,s.Series,s.Region,s.Platform,s.Currency,s.Method,s.Estimate);
        var scopeId = (int)(await scope.ExecuteScalarAsync())!;
        var month = Input.Month(sheet.Month);
        // Read the occupied slot under the existing writer lock, before changing any games.
        await using var slot = Sql(c,"""
            select b.batch_key,r.id,r.rev,(r.payload-'expectedRevision')=($3::jsonb-'expectedRevision')
            from batches b join revisions r using(batch_key)
            where b.scope_id=$1 and b.month=$2 order by r.rev desc limit 1
            """,scopeId,month,payload);
        int revision = 0;
        long activeId = 0;
        string? owner = null;
        await using (var r = await slot.ExecuteReaderAsync())
        {
            if (await r.ReadAsync())
            {
                owner = r.GetString(0);
                activeId = r.GetInt64(1);
                revision = r.GetInt32(2);
                if (r.GetBoolean(3)) return new(activeId,scopeId,revision,false,rows.Count);
            }
        }
        if (owner != null && (owner != sheet.BatchKey || sheet.ExpectedRevision != revision))
        {
            // A historical retry must never restore a superseded version.
            await using var old = Sql(c,"""
                select id,rev from revisions where batch_key=$1 and payload=$2::jsonb
                order by rev desc limit 1
                """,owner,payload);
            await using (var previous = await old.ExecuteReaderAsync())
            {
                if (await previous.ReadAsync())
                {
                    if (replayHistory)
                        return new(previous.GetInt64(0),scopeId,previous.GetInt32(1),false,rows.Count);
                    throw new InputError($"版本冲突，当前版本为 {revision}。请先核对历史。",409);
                }
            }
            // Keep the competing source without promoting it to a reporting revision.
            // The writer lock also serializes deduplication of large CSV payloads.
            await using var conflict = Sql(c,"""
                with existing as (
                    select x.id from import_conflicts x join revisions r on r.id=x.baseline_id
                    where r.batch_key=$1 and x.incoming=$2::jsonb
                ), added as (
                    insert into import_conflicts(baseline_id,incoming)
                    select $3,$2::jsonb where not exists(select from existing) returning id
                )
                select id from existing union all select id from added
                """,owner,payload,activeId);
            var conflictId = (long)(await conflict.ExecuteScalarAsync())!;
            await tx.CommitAsync();
            throw new InputError($"来源或版本冲突，保留批次 {owner} 的第 {revision} 版。来稿见冲突 #{conflictId}。",409,conflictId);
        }
        await using var insertBatch = Sql(c,"""
            insert into batches(batch_key,scope_id,month) values($1,$2,$3) on conflict do nothing
            """,sheet.BatchKey,scopeId,month);
        await insertBatch.ExecuteNonQueryAsync();
        await using var batch = Sql(c,"""
            select exists(select from batches where batch_key=$1 and scope_id=$2 and month=$3)
            """,sheet.BatchKey,scopeId,month);
        if (!(bool)(await batch.ExecuteScalarAsync())!)
            throw new InputError("批次已绑定其他口径或月份，或本口径该月已有其他批次。请查看批次历史。",409);

        if (sheet.ExpectedRevision != revision)
            throw new InputError($"版本冲突，当前版本为 {revision}。请先核对历史。",409);
        if (revision > 0 && sheet.Reason == null) throw new InputError("修订必须填写 reason。");

        // All names, including canonical ones, occupy the same namespace.
        await using var insertGames = Sql(c,"""
            insert into games(code,name)
                select game,name from jsonb_to_recordset($1::jsonb) as t(game text,name text)
                on conflict do nothing
            """,data);
        await insertGames.ExecuteNonQueryAsync();
        await using var insertNames = Sql(c,"""
            insert into game_names(label,game)
                select label,game from jsonb_to_recordset($1::jsonb) as t(game text,name text,alias text)
                cross join lateral unnest(array[name,alias]) label where label is not null
                on conflict do nothing
            """,data);
        await insertNames.ExecuteNonQueryAsync();
        await using var catalog = Sql(c,"""
            select exists(
                select from jsonb_to_recordset($1::jsonb) as t(game text,name text,alias text)
                left join games g on g.code=t.game and g.name=t.name
                left join game_names n on n.label=t.name and n.game=t.game
                left join game_names a on a.label=t.alias and a.game=t.game
                where g.code is null or n.game is null or (t.alias is not null and a.game is null))
            """,data);
        if ((bool)(await catalog.ExecuteScalarAsync())!)
            throw new InputError("游戏 ID 与标准名不匹配，或同一名称/别名指向多个游戏。",409);
        await using var add = Sql(c,"""
            insert into revisions(batch_key,rev,issue,video_url,evidence,reason,payload)
            values($1,$2,$3,$4::jsonb->>'videoUrl',$4::jsonb->>'evidence',$4::jsonb->>'reason',$4::jsonb)
            returning id
            """,sheet.BatchKey,revision+1,sheet.Issue,payload);
        var id = (long)(await add.ExecuteScalarAsync())!;
        await using var insert = Sql(c,"""
            insert into observations(revision_id,game,alias,state,amount,cn_ios,cn_android_multiplier,cn_android_printed,region_basis,overseas_ios,overseas_android)
                select $1,game,alias,state,amount,"cnIos",multiplier,printed,"regionBasis","overseasIos","overseasAndroid" from jsonb_to_recordset($2::jsonb)
                as t(game text,alias text,state text,amount numeric,"cnIos" numeric,multiplier numeric,printed numeric,
                     "regionBasis" text,"overseasIos" numeric,"overseasAndroid" numeric)
            """,id,data);
        await insert.ExecuteNonQueryAsync();
        await tx.CommitAsync();
        return new(id,scopeId,revision+1,true,rows.Count);
    }

    public static async Task<IResult> Query(NpgsqlDataSource db, string sql, params object[] args)
    {
        await using var c = await db.OpenConnectionAsync();
        await using var cmd = Sql(c,sql,args);
        var json = await cmd.ExecuteScalarAsync() as string;
        return json == null ? Results.NotFound() : Results.Text(json,"application/json");
    }

    public const string Scopes = """
        with numbered as (
            select scope_id,month,
              extract(year from month)*12 + extract(month from month)
              - row_number() over(partition by scope_id order by month) as part
            from batches b where not exists (
              select from revisions r where r.batch_key=b.batch_key and r.payload->>'partial'='true'
                and r.rev=(select max(z.rev) from revisions z where z.batch_key=b.batch_key))
        ), spans as (
            select scope_id,min(month) as first_month,max(month) as last_month
            from numbered group by scope_id,part
        )
        select coalesce(json_agg(x order by id),'[]')::text from (
            select s.*,coalesce((select json_agg(json_build_object(
                'from',to_char(first_month,'YYYY-MM'),'to',to_char(last_month,'YYYY-MM')) order by first_month)
                from spans where scope_id=s.id),'[]') as segments,
                coalesce((select json_agg(to_char(b.month,'YYYY-MM') order by b.month) from batches b
                          where b.scope_id=s.id and (select r.payload->>'partial' from revisions r
                          where r.batch_key=b.batch_key order by r.rev desc limit 1)='true'),'[]') as partial_months
            from scopes s
        ) x
        """;
    public const string Games = """
        select coalesce(json_agg(x order by code),'[]')::text from (
          select g.code,g.name,a.company,coalesce(a.id,0) as company_version,array_agg(n.label order by n.label) filter(where n.label<>g.name) aliases
          from games g join game_names n on n.game=g.code
          left join lateral (select id,company from company_assignments where game=g.code order by id desc limit 1) a on true
          group by g.code,a.company,a.id
        ) x
        """;
    public const string History = """
        select coalesce(json_agg(x order by id desc),'[]')::text from (
          select r.id,r.batch_key,b.scope_id,to_char(b.month,'YYYY-MM') as month,r.rev,r.issue,
                 r.video_url,r.evidence,r.reason,r.created_at,
                 array(select x.id from import_conflicts x where x.baseline_id=r.id order by x.id) conflict_ids
          from revisions r join batches b using(batch_key) where $1='' or r.batch_key=$1
        ) x
        """;
}
