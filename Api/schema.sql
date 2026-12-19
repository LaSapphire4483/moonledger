-- One source series and one complete comparison definition per scope.
create table if not exists scopes (
    id int generated always as identity primary key,
    series text not null, region text not null, platform text not null,
    currency text not null check (currency ~ '^[A-Z]{3}$'),
    method text not null,
    estimate text not null check (estimate in ('yes','no','unknown')),
    unique(series,region,platform,currency,method,estimate)
);
create table if not exists games (
    code text primary key, name text not null unique
);
create table if not exists game_names (
    label text primary key, game text not null references games
);
create table if not exists batches (
    batch_key text primary key,
    scope_id int not null references scopes,
    month date not null check (extract(day from month) = 1),
    unique(scope_id,month)
);
create table if not exists revisions (
    id bigint generated always as identity primary key,
    batch_key text not null references batches, rev int not null check (rev > 0),
    issue text not null, video_url text, evidence text, reason text,
    created_at timestamptz not null default clock_timestamp(),
    payload jsonb not null, unique(batch_key,rev)
);
create table if not exists observations (
    revision_id bigint not null references revisions, game text not null references games,
    alias text, state text not null check (state in ('listed','unlisted','missing')),
    amount numeric(20,4),
    check ((state = 'listed') = (amount is not null) and (amount is null or amount >= 0)),
    primary key(revision_id,game)
);

-- v2 is additive: an absent row means unassigned. No rewrite of v1 games, payloads or facts.
create table if not exists company_assignments (
    id bigint generated always as identity primary key,
    game text not null references games,
    company_key text, company text,
    created_at timestamptz not null default clock_timestamp(),
    check ((company_key is null) = (company is null)),
    check (length(company) between 1 and 120)
);
create index if not exists company_game_version on company_assignments(game,id desc);

-- The original amount remains the published subtotal. A missing multiplier never implies zero.
alter table observations add column if not exists cn_ios numeric(20,4)
    check (cn_ios is null or (amount is not null and cn_ios between 0 and amount));
alter table observations add column if not exists cn_android_multiplier smallint
    check (cn_android_multiplier is null or (cn_ios is not null and cn_android_multiplier=2));
-- v2.2: normalize only the old smallint column and its multiplier check.
do $migration$
declare ck text;
begin
    if exists(select from pg_attribute where attrelid='observations'::regclass
              and attname='cn_android_multiplier' and atttypid='smallint'::regtype) then
        drop view if exists reporting_values;
        for ck in select conname from pg_constraint
            where conrelid='observations'::regclass and contype='c'
              and pg_get_constraintdef(oid) like '%cn_android_multiplier = 2%' loop
            execute format('alter table observations drop constraint %I',ck);
        end loop;
        alter table observations alter column cn_android_multiplier type numeric(4,2);
        alter table observations add constraint valid_cn_android_factor
            check(cn_android_multiplier is null or
                  (cn_ios is not null and cn_android_multiplier in (2,2.7,3.5)));
    end if;
end $migration$;
-- v2.3 adds an independent source amount, without replacing old records.
do $printed$
begin
    if not exists(select from pg_attribute where attrelid='observations'::regclass
                  and attname='cn_android_printed' and not attisdropped) then
        alter table observations drop constraint if exists valid_cn_android_factor;
        alter table observations add constraint valid_cn_android_factor
            check(cn_android_multiplier is null or (cn_ios is not null and
                  cn_android_multiplier in (0.9,1.1,1.6,1.7,1.75,1.8,1.9,2,2.4,2.5,2.7,3.1,3.3,3.5)));
        alter table observations add column cn_android_printed numeric(20,4)
            check(cn_android_printed is null or
                  (cn_android_multiplier is not null and cn_android_printed>=0));
    end if;
end $printed$;
-- v2.4. The overseas pair is part of the disclosed subtotal. It must never
-- be added again by the reporting view. Null basis preserves older snapshots.
do $regions$
begin
    if not exists(select from pg_attribute where attrelid='observations'::regclass
                  and attname='region_basis' and not attisdropped) then
        alter table observations drop constraint if exists valid_cn_android_factor;
        alter table observations add constraint valid_cn_android_factor
            check(cn_android_multiplier is null or (cn_ios is not null and
                  cn_android_multiplier in (0.9,1.1,1.3,1.4,1.5,1.6,1.7,1.75,1.8,1.85,1.9,1.95,2,2.3,2.4,2.5,2.7,3.1,3.3,3.5,3.6,3.94,4,4.1,4.2,4.3,4.9,7,7.2,7.7)));
        alter table observations add column region_basis text,
            add column overseas_ios numeric(20,4), add column overseas_android numeric(20,4);
        alter table observations add constraint regional_subtotal check (
            case when region_basis='overseas_aggregate' then
                cn_ios is not null and overseas_ios is not null and overseas_android is not null
                and overseas_ios>=0 and overseas_android>=0 and amount=cn_ios+overseas_ios+overseas_android
            else (region_basis is null or region_basis in ('listed_regions','international','overseas_column'))
                and overseas_ios is null and overseas_android is null end);
    end if;
end $regions$;
create or replace view reporting_values as
select revision_id,game,alias,state,amount as disclosed_amount,cn_ios,cn_android_multiplier,
       coalesce(cn_android_printed,cn_ios*cn_android_multiplier) as cn_android_estimate,
       case when cn_android_multiplier is null then amount
            else amount+coalesce(cn_android_printed,cn_ios*cn_android_multiplier) end as amount,
       cn_android_printed,region_basis,overseas_ios,overseas_android
from observations;

-- Competing sheets are source evidence only. Never union these into reporting_values.
create table if not exists import_conflicts (
    id bigint generated always as identity primary key,
    baseline_id bigint not null references revisions(id),
    incoming jsonb not null,
    received_at timestamptz not null default clock_timestamp()
);
create index if not exists import_conflicts_baseline on import_conflicts(baseline_id);
