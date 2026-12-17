-- A row linked to an existing ledger revision is evidence only.
-- Its numeric value is always taken from the active reporting_values view.
create table if not exists analysis_archive (
    source text not null, period date not null, title text not null,
    revision_id bigint references revisions(id),
    code text references games(code),
    doc jsonb not null,
    primary key(source, period, title),
    unique(revision_id,code),
    check((revision_id is null) = (code is null)),
    check(doc->>'kind' in ('point','upper','range','review','aggregate'))
);
-- Keep the pre-migration document once per chart identity, including any old numeric conversion.
create table if not exists archive_before32 (
    source text not null, period date not null, title text not null,
    old_doc jsonb not null, saved_at timestamptz not null default now(),
    primary key(source,period,title)
);
create table if not exists archive_loads (
    package text primary key, loaded_at timestamptz not null default now()
);
create or replace view analysis_values as
select source,period,title,doc
from analysis_archive where revision_id is null
union all
select coalesce(a.source,'自录 · '||s.series||' #'||s.id), b.month, g.name,
 case when a.doc is not null then a.doc || jsonb_build_object(
   'low',case when a.doc->>'kind'='point' then v.amount/10000 end,
   'company',coalesce(co.company,''))
 else jsonb_build_object(
   'month',to_char(b.month,'YYYY-MM'),'source','自录 · '||s.series||' #'||s.id,
   'game',g.name,'company',coalesce(co.company,''),'rank','',
   'kind',case when ok then 'point' else 'review' end,
   'low',case when ok then v.amount/10000 end,'high',null,
   'scope',concat_ws(' · ',s.region,s.platform,s.method,'估算 '||s.estimate,v.region_basis,
      case when v.cn_android_printed is not null then '原印' else '原表或直算' end,
      '倍率 '||v.cn_android_multiplier,
      case when (r.payload->'excludePrevious') ? v.game or (r.payload->'excludeNext') ? v.game
           or r.payload->>'partial'='true' then '独立月份 '||to_char(b.month,'YYYY-MM') end),
   'raw',concat_ws(' ',v.amount,s.currency,v.state),
   'reason',case when not ok then '币种、口径或金额不符合人民币同口径分析要求'
           when r.payload->>'partial'='true' then '部分覆盖，仅作当月参考' else '本地月榜最新修订' end,
   'evidence',jsonb_build_array(to_jsonb(v),jsonb_build_object('批次',b.batch_key,'版本',r.rev,'引用',r.evidence)),
   'url',coalesce(r.video_url,''),'stamp',r.issue) end
from batches b join scopes s on b.scope_id=s.id
cross join lateral (select * from revisions where batch_key=b.batch_key order by rev desc limit 1) r
join reporting_values v on v.revision_id=r.id
join games g on g.code=v.game
left join analysis_archive a on a.revision_id=r.id and a.code=v.game
left join lateral (select company from company_assignments where game=v.game order by id desc limit 1) co on true
cross join lateral (select s.currency='CNY' and v.amount is not null and s.estimate<>'unknown'
 and not (array[lower(s.region),lower(s.method),lower(s.platform),lower(s.series)] && array['unknown','未知']) as ok) usable;


-- Audits add provenance, never replace an amount. Append a revision for later evidence.
create table if not exists revenue_audits (
    source text not null, period date not null, title text not null,
    revision integer not null, body jsonb not null, recorded_at timestamptz not null default now(),
    primary key(source,period,title,revision),
    foreign key(source,period,title) references analysis_archive(source,period,title),
    check (revision=(body->>'revision')::integer and jsonb_typeof(body->'ids')='array')
);
