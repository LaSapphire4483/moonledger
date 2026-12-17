using System.Text.Encodings.Web;
using System.Text;
using System.Text.Json;
using Npgsql;

static partial class Ledger
{
    // Select a complete snapshot before ranking. Join the immediately preceding calendar
    // month, never the last non-null observation. Range reports synthesize missing months.
    const string DefinitionSql = """
        with definition as (
            select s.*, (currency <> 'XXX' and estimate <> 'unknown'
                and lower(region) not in ('unknown','未知') and lower(platform) not in ('unknown','未知')
                and lower(method) not in ('unknown','未知') and lower(series) not in ('unknown','未知'))
                as comparable
            from scopes s where id=$1
        )
        """;
    const string ReportSql = DefinitionSql + """
        , cutoff as (
            select case when $5::bigint=0 then coalesce(max(id),0) else $5 end as watermark
            from revisions having $5 <= coalesce(max(id),0)
        ), snapshots as (
            select b.month,b.batch_key,r.id,r.rev,
                   coalesce(r.payload->>'partial'='true',false) as is_partial,
                   r.payload->'excludePrevious' as exclude_previous,r.payload->'excludeNext' as exclude_next
            from batches b cross join cutoff c
            cross join lateral (
                select id,rev,payload from revisions where batch_key=b.batch_key and id<=c.watermark
                order by rev desc limit 1
            ) r
            where b.scope_id=$1 and b.month between ($2::date - interval '1 month') and $3::date
        ), points as (
            select s.month,o.game,o.alias,o.state,o.amount,o.disclosed_amount,o.cn_ios,o.cn_android_multiplier,o.cn_android_estimate,o.cn_android_printed,o.region_basis,o.overseas_ios,o.overseas_android,
                   case when o.amount is not null then
                     rank() over(partition by s.month order by o.amount desc nulls last) end as rank,
                   count(o.amount) over(partition by s.month) as listed_count,
                   sum(o.disclosed_amount) over(partition by s.month) as disclosed_sum,
                   sum(o.cn_android_estimate) over(partition by s.month) as estimated_sum,
                   sum(o.amount) over(partition by s.month) as listed_sum
            from snapshots s join reporting_values o on o.revision_id=s.id
        ), wanted as (
            select month,game from points where $4='' and month=$2
            union all
            select m::date,$4 from generate_series($2::date::timestamp,$3::date::timestamp,interval '1 month') m
            where $4<>''
        ), report as (
            select to_char(w.month,'YYYY-MM') as month,w.game,g.name,p.alias,
                   coalesce(p.state,'missing') state,p.amount,case when not s.is_partial then p.rank end as rank,
                   case when s.is_partial then '原月报缺档，仅部分回顾' when s.id is null then '缺档' else '月报已收录' end as coverage,
                   p.disclosed_amount,p.cn_ios,p.cn_android_multiplier,p.cn_android_estimate,p.cn_android_printed,p.region_basis,p.overseas_ios,p.overseas_android,
                   case p.region_basis when 'overseas_aggregate' then '大陆 + 全部外服手机汇总'
                     when 'international' then '已列地区（含国际服标签）'
                     when 'overseas_column' then '已列地区（含外服末列）'
                     when 'listed_regions' then '原片已列地区' else d.region end as row_region,
                   case when p.cn_android_printed is not null then '含原表印刷的国服安卓估算' when p.cn_android_multiplier is not null then '含国服安卓估算' when p.amount is not null then '原表数值' end as basis,
                   case when not s.is_partial then p.disclosed_sum end as disclosed_sum,
                   case when not s.is_partial then p.estimated_sum end as estimated_sum,q.cn_android_multiplier as previous_multiplier,
                   case when d.comparable and not s.is_partial and not prev.is_partial
                        and (p.region_basis=q.region_basis or
                             ((p.region_basis is null or q.region_basis is null)
                               and coalesce(p.region_basis,q.region_basis,'')<>'overseas_aggregate'))
                        and not coalesce(jsonb_exists(s.exclude_previous,w.game),false)
                        and not coalesce(jsonb_exists(prev.exclude_next,w.game),false) and q.disclosed_amount>0 and p.disclosed_amount is not null
                        then round((p.disclosed_amount-q.disclosed_amount)*100/q.disclosed_amount,4) end disclosed_mom_pct,
                   coalesce(q.state,'missing') previous_state,q.amount previous_amount,
                   case when d.comparable and not s.is_partial and not prev.is_partial
                        and (p.region_basis=q.region_basis or
                             ((p.region_basis is null or q.region_basis is null)
                               and coalesce(p.region_basis,q.region_basis,'')<>'overseas_aggregate'))
                        and not coalesce(jsonb_exists(s.exclude_previous,w.game),false)
                        and not coalesce(jsonb_exists(prev.exclude_next,w.game),false) and (p.cn_android_printed is null)=(q.cn_android_printed is null)
                        and p.cn_android_multiplier is not distinct from q.cn_android_multiplier and q.amount>0 and p.amount is not null
                        then round((p.amount-q.amount)*100/q.amount,4) end mom_pct,
                   p.listed_count,case when not s.is_partial then p.listed_sum end as listed_sum,s.batch_key,s.id revision_id,s.rev,prev.id previous_revision_id
            from wanted w join games g on g.code=w.game cross join definition d
            left join snapshots s on s.month=w.month
            left join snapshots prev on prev.month=w.month - interval '1 month'
            left join points p on p.month=w.month and p.game=w.game
            left join points q on q.month=prev.month and q.game=w.game
        )
        select json_build_object('scope',row_to_json(d),'asOf',c.watermark,
              'partialMonths',coalesce((select json_agg(to_char(month,'YYYY-MM')) from snapshots
                                      where is_partial and month>=$2),'[]'),
              'rows',coalesce((select json_agg(r order by month,rank nulls last,game) from report r),'[]'))::text
        from definition d cross join cutoff c
        where $4='' or exists(select from games where code=$4)
        """;

    public static async Task<IResult> Report(NpgsqlDataSource db, int scopeId, string from, string to,
                                              string game, long? asOf, string? format)
    {
        var start = Input.Month(from);
        var end = Input.Month(to);
        if (end < start || end >= start.AddYears(10) || asOf < 1 || format is not (null or "csv" or "json"))
            throw new InputError("时间范围为 1 至 120 个月，asOf 须为正数，format 取 json 或 csv。");
        await using var c = await db.OpenConnectionAsync();
        await using var cmd = Sql(c,ReportSql,scopeId,start,end,game,asOf ?? 0L);
        if (await cmd.ExecuteScalarAsync() is not string json)
            return Results.NotFound(new { error = "口径、游戏或快照不存在。" });
        if (format != "csv")
        {
            using var pretty = JsonDocument.Parse(json);
            return Results.Json(pretty.RootElement.Clone(),new JsonSerializerOptions { WriteIndented=true, Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var scope = root.GetProperty("scope");
        string[] dimensions = ["id","series","region","platform","currency","method","estimate","comparable"];
        string[] columns = ["month","game","name","alias","state","amount","rank","previous_state",
            "previous_amount","mom_pct","listed_count","listed_sum","batch_key","revision_id","rev","previous_revision_id",
            "coverage","basis","disclosed_amount","cn_ios","cn_android_multiplier","cn_android_estimate",
            "previous_multiplier","disclosed_mom_pct","disclosed_sum","estimated_sum","cn_android_printed","region_basis","row_region","overseas_ios","overseas_android"];
        var csv = new StringBuilder("\uFEFFas_of,scope_id,");
        csv.AppendJoin(',',dimensions.Skip(1)).Append(',').AppendJoin(',',columns).Append("\r\n");
        foreach (var row in root.GetProperty("rows").EnumerateArray())
        {
            csv.Append(root.GetProperty("asOf").GetRawText()).Append(',');
            csv.AppendJoin(',',dimensions.Select(k=>Cell(k=="region" ? row.GetProperty("row_region") : scope.GetProperty(k)))).Append(',');
            csv.AppendJoin(',',columns.Select(k=>Cell(row.GetProperty(k)))).Append("\r\n");
        }
        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()),"text/csv; charset=utf-8","moon-report.csv");
    }

    static string Cell(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return "";
        if (value.ValueKind != JsonValueKind.String) return value.GetRawText();
        var s = value.GetString()!;
        if (s.Length > 0 && "=+-@＝＋－＠".Contains(s[0])) s = "'" + s;
        return "\"" + s.Replace("\"","\"\"") + "\"";
    }
}
