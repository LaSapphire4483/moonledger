using Npgsql;
using System.Text.Json;

static partial class Ledger
{
    // Called under the demo archive transaction lock.
    static async Task LoadBanners(NpgsqlConnection c)
    {
        const string statements="""
            insert into banner_games select * from jsonb_populate_recordset(null::banner_games,$1::jsonb->'games')
                on conflict do nothing;
            insert into banner_events select * from jsonb_populate_recordset(null::banner_events,$1::jsonb->'events')
                on conflict do nothing;
            insert into banner_studies select * from jsonb_populate_recordset(null::banner_studies,$1::jsonb->'studies')
                on conflict do nothing;
            select
              not exists(select * from jsonb_populate_recordset(null::banner_games,$1::jsonb->'games') except select * from banner_games)
              and not exists(select * from jsonb_populate_recordset(null::banner_events,$1::jsonb->'events') except select * from banner_events)
              and not exists(select * from jsonb_populate_recordset(null::banner_studies,$1::jsonb->'studies') except select * from banner_studies)
              and not exists(
                select from jsonb_array_elements($1::jsonb->'evidence') v
                left join banner_months s on s.game_id=v->>'id' and s.period=(v->>'month'||'-01')::date
                where s.reading is null or v->'value' is distinct from
                  jsonb_build_array(s.reading->'kind',s.reading->'low',s.reading->'high',s.reading->'raw',s.reading->'scope',s.reading->'url')
                or s.peer is not null and (
                   s.peer_reading->>'scope'<>s.reading->>'scope' or s.peer_reading->>'kind'<>'upper' or s.reading->>'kind'<>'upper')
                or s.baseline is not null and (
                   s.prior->>'scope'<>s.reading->>'scope' or s.prior->>'kind'<>'range' or s.reading->>'kind'<>'range')
              )
            """;
        var seed=Program.Asset("pools.json");
        var parts=statements.Split(';',StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach(var statement in parts[..^1]) {
            await using var insert=Sql(c,statement,seed);
            await insert.ExecuteNonQueryAsync();
        }
        await using var load=Sql(c,parts[^1],seed);
        if(await load.ExecuteScalarAsync() is not true)
            throw new InvalidDataException("卡池资料或引用的流水与归档不一致，已撤销本次卡池导入。");
    }

    static async Task<JsonElement> Calendar(NpgsqlConnection c,DateOnly start,DateOnly end,
        string[] names,string? source,CancellationToken ct)
    {
        await using var cmd=Sql(c,"""
            select coalesce(jsonb_agg(jsonb_build_object(
               'gameId',game_id,'game',title,'month',to_char(period,'YYYY-MM'),
               'source',source,'scope',reading->>'scope','kind',reading->>'kind',
               'url',reading->>'url','stamp',reading->>'stamp',
               'baseline',to_char(baseline,'YYYY-MM'),'priorUrl',prior->>'url','priorStamp',prior->>'stamp',
               'peer',peer,'contrast',contrast,'peerUrl',peer_reading->>'url','peerStamp',peer_reading->>'stamp',
               'contextUrl',context_url,'contextText',context_text,
               'facts',facts,'observation',observation,'limitation',limitation,'events',events)
               order by period,title),'[]'::jsonb)::text from banner_months
            where period between $1 and $2 and title=any($3) and ($4='' or source=$4)
            """,start,end,names,source??"");
        return JsonSerializer.Deserialize<JsonElement>((string)(await cmd.ExecuteScalarAsync(ct))!);
    }
}
