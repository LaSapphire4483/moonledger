alter table series_datasets add column if not exists current_revision int not null default 0
    check (current_revision >= 0);

create table if not exists series_revisions (
    dataset text not null references series_datasets(dataset),
    revision int not null check (revision > 0),
    previous_revision int not null check (previous_revision = revision - 1),
    request_id text not null,
    request_hash text check (request_hash ~ '^[0-9A-F]{64}$'),
    reason text not null check (btrim(reason) <> ''),
    evidence text not null,
    actor text not null,
    received_at timestamptz not null default clock_timestamp(),
    rule_version text not null,
    changed int not null check (changed > 0),
    primary key (dataset,revision),
    unique (dataset,request_id),
    check ((request_id = 'system:baseline' and revision = 1) = (request_hash is null))
);

create table if not exists series_point_versions (
    dataset text not null,
    entity text not null,
    period date not null,
    revision int not null,
    value numeric not null check (abs(value) <= 1e20 and round(value,8) = value),
    primary key (dataset,entity,period,revision),
    foreign key (dataset,revision) references series_revisions(dataset,revision)
);
create index if not exists series_by_revision on series_point_versions(dataset,revision);
create index if not exists series_replay on series_point_versions(dataset,entity,period,revision desc);

-- The timestamp records this migration. No request or earlier edit time can be reconstructed.
with migrated as (
    update series_datasets d set current_revision=1
    where d.current_revision=0 and exists(select from series_points p where p.dataset=d.dataset)
    returning dataset,source
), headers as (
    insert into series_revisions(dataset,revision,previous_revision,request_id,reason,evidence,actor,rule_version,changed)
    select dataset,1,0,'system:baseline','旧数据迁入，早期修改历史未知',source,'migration','calendar-delta-v1',count(*)
    from migrated join series_points using(dataset) group by dataset,source
    returning dataset
)
insert into series_point_versions(dataset,entity,period,revision,value)
select dataset,entity,period,1,value from headers join series_points using(dataset);
