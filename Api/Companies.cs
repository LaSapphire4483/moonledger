using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Npgsql;

record CompanyEdit([property: JsonRequired] string? Company, [property: JsonRequired] long ExpectedVersion);

static partial class Ledger
{
    // A single analyst-selected grouping per game. No ownership inference or dated relationships.
    public static async Task<IResult> SetCompany(NpgsqlDataSource db, string game, CompanyEdit edit)
    {
        Input.Key(game);
        if (edit.ExpectedVersion < 0 || edit.Company?.Length > 500 ||
            edit.Company?.Any(ch => char.IsControl(ch) && !char.IsWhiteSpace(ch)) == true)
            throw new InputError("公司名或版本无效。");
        var name = Regex.Replace((edit.Company ?? "").Normalize(NormalizationForm.FormKC).Trim(), @"\s+", " ");
        if (name.Length > 120) throw new InputError("公司名最多 120 字。");
        var key = name.ToUpperInvariant();

        await using var c = await db.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using var gate = Sql(c,"select pg_advisory_xact_lock(74310431)");
        await gate.ExecuteNonQueryAsync();
        await using var current = Sql(c,"""
            select coalesce(a.id,0),coalesce(a.company_key,''),a.company
            from games g left join lateral (
                select * from company_assignments where game=g.code order by id desc limit 1
            ) a on true where g.code=$1
            """,game);
        await using (var r = await current.ExecuteReaderAsync())
        {
            if (!await r.ReadAsync()) return Results.NotFound(new { error="游戏尚未录入。" });
            var version = r.GetInt64(0);
            if (r.GetString(1)==key)
                return Results.Ok(new {game,company=r.IsDBNull(2)?null:r.GetString(2),version,changed=false});
            if (version!=edit.ExpectedVersion)
                throw new InputError("归属已变更，请重新核对 /api/games 的 company_version。",409);
        }
        // Reuse the first spelling of a normalized key. A null row explicitly clears assignment.
        await using var add = Sql(c,"""
            insert into company_assignments(game,company_key,company)
            values($1,nullif($2,''),coalesce(
                (select company from company_assignments where company_key=$2 order by id limit 1),nullif($3,'')))
            returning json_build_object('game',game,'company',company,'version',id,'changed',true)::text
            """,game,key,name);
        var result = (string)(await add.ExecuteScalarAsync())!;
        await tx.CommitAsync();
        return Results.Text(result,"application/json");
    }

    public static Task<IResult> CompanyMonth(NpgsqlDataSource db, int scopeId, string month,
                                             long? asOf, long? companyAsOf)
    {
        if (asOf < 1 || companyAsOf < 0) throw new InputError("asOf 须为正数，companyAsOf 不能为负。");
        return Query(db,CompanySql,scopeId,Input.Month(month),asOf ?? 0L,companyAsOf ?? -1L);
    }

    const string CompanySql = DefinitionSql + """
        , cut as (
            select coalesce(nullif($3::bigint,0),max(id),0) as data_id from revisions
            having $3<=coalesce(max(id),0)
        ), config as (
            select coalesce(nullif($4::bigint,-1),max(id),0) as config_id from company_assignments
            having $4<=coalesce(max(id),0)
        ), assignments as (
            select distinct on (game) game,company from company_assignments,config
            where id<=config_id order by game,id desc
        ), snapshots as (
            select distinct on (b.month) b.month,r.id,coalesce(r.payload->>'partial'='true',false) as is_partial from batches b
            join revisions r using(batch_key) cross join cut
            where b.scope_id=$1 and b.month in ($2::date,$2::date-interval '1 month') and r.id<=data_id
            order by b.month,r.rev desc
        ), versions as (
            select coalesce(bool_or(is_partial) filter(where month=$2),false) as is_partial,
                   max(id) filter(where month=$2 and not is_partial) as current_id,
                   max(id) filter(where month<$2 and not is_partial) as prior_id from snapshots
        ), usable as (
            select o.* from reporting_values o,versions
            where o.revision_id in (current_id,prior_id)
            and not exists (select from analysis_archive a where a.revision_id=o.revision_id
                            and a.code=o.game and a.doc->>'kind'='review')
        ), paired as (
            select coalesce(p.game,q.game) as game,p.amount,p.disclosed_amount,p.cn_ios,p.cn_android_multiplier,p.cn_android_estimate,p.region_basis,p.overseas_ios,p.overseas_android,q.region_basis as prior_region,p.cn_android_printed,q.cn_android_printed as prior_printed,q.cn_android_multiplier as previous_multiplier,coalesce(p.state,'missing') as state,
                   coalesce(q.state,'missing') as previous_state
            from (select o.* from usable o,versions where o.revision_id=current_id) p
            full join (select o.* from usable o,versions where o.revision_id=prior_id) q using(game)
        ), members as (
            select a.company,p.*,g.name,
                   sum(p.amount) over(partition by a.company) as total
            from paired p join games g on g.code=p.game left join assignments a using(game)
        ), grouped as (
            select company,max(total) as listed_sum,sum(disclosed_amount) as disclosed_sum,sum(cn_android_estimate) as estimated_sum,count(amount) as listed_count,
                   case when (select prior_id from versions) is not null
                        then count(*) filter(where previous_state='listed') end as previous_listed_count,
                   case when (select prior_id is not null and current_id is not null from versions)
                        then bool_or((state='listed')<>(previous_state='listed') or region_basis is distinct from prior_region or (cn_android_printed is null)<>(prior_printed is null) or cn_android_multiplier is distinct from previous_multiplier) end as coverage_changed,
                   json_agg(json_build_object('game',game,'name',name,'state',state,
                       'previous_state',previous_state,'amount',amount,
                       'disclosed_amount',disclosed_amount,'cn_ios',cn_ios,'cn_android_multiplier',cn_android_multiplier,
                       'cn_android_estimate',cn_android_estimate,'cn_android_printed',cn_android_printed,'region_basis',region_basis,
                       'overseas_ios',overseas_ios,'overseas_android',overseas_android,
                       'share_pct',round(amount*100/nullif(total,0),4))
                       order by amount desc nulls last,game) as games
            from members where company is not null and not (select is_partial from versions) and (select comparable from definition)
            group by company
        )
        select json_build_object('scope',row_to_json(d),'month',to_char($2,'YYYY-MM'),
           'partial',is_partial,'asOf',data_id,'companyAsOf',config_id,'revision_id',current_id,'previous_revision_id',prior_id,
           'unassigned_listed_count',(select count(amount) from members where company is null),
           'note','合计含有明确倍率的国服安卓估算，仅含本口径当月已收录且有金额的归属游戏，不能代表公司总收入、全部产品或战略变化。已排除归档中待核的游戏金额。不可比口径不计算占比。',
           'companies',coalesce((select json_agg(g order by company) from grouped g),'[]'))::text
        from definition d cross join cut cross join config cross join versions
        """;
}
