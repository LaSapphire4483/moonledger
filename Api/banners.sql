-- A calendar is independent of the reporting ledger. Dates are server-local, inclusive.
create table if not exists banner_games (
    game_id text primary key, title text unique not null,
    unique(game_id,title)
);
create table if not exists banner_events (
    game_id text references banner_games, banner_id text not null,
    version text not null, phase text not null, category text not null
        check(category in ('活动角色','自选角色','常驻角色','联动角色','武器')),
    featured jsonb not null check(jsonb_typeof(featured)='array' and jsonb_array_length(featured)>0),
    starts date not null, ends date, server text not null, zone text not null,
    notice text not null check(notice like 'https://%'), supporting text,
    timing text not null, note text not null,
    primary key(game_id,banner_id),
    check(ends>=starts or (category in ('常驻角色','联动角色') and ends is null)),
    check(category in ('常驻角色','联动角色') or ends is not null)
);
create table if not exists banner_studies (
    game_id text not null, period date not null, title text not null, source text not null,
    baseline date, facts text not null, observation text not null, limitation text not null,
    peer text, contrast text, context_url text, context_text text,
    foreign key(source,period,peer) references analysis_archive,
    check((peer is null)=(contrast is null) and peer<>title),
    check((context_text is null)=(context_url is null) and context_url like 'https://%'),
    primary key(game_id,period), foreign key(game_id,title) references banner_games(game_id,title),
    foreign key(source,period,title) references analysis_archive,
    foreign key(source,baseline,title) references analysis_archive,
    check(baseline is null or baseline=period-interval '1 month')
);
-- No division of a monthly total among simultaneous events.
create or replace view banner_months as
select s.*,a.doc as reading, p.doc as prior, other.doc as peer_reading,
    coalesce((select jsonb_agg(to_jsonb(e)-'game_id' order by e.starts,e.banner_id)
              from banner_events e where e.game_id=s.game_id
               and e.starts < s.period+interval '1 month' and (e.ends is null or e.ends>=s.period)),'[]'::jsonb) as events
from banner_studies s join analysis_archive a using(source,period,title)
left join analysis_archive p on (p.source,p.period,p.title)=(s.source,s.baseline,s.title)
left join analysis_archive other on (other.source,other.period,other.title)=(s.source,s.period,s.peer);
