create table if not exists series_datasets (
    dataset text primary key,
    metric text not null,
    unit text not null,
    grain text not null check (grain in ('day','month')),
    source text not null
);
create table if not exists series_points (
    dataset text not null references series_datasets(dataset),
    entity text not null,
    period date not null,
    value numeric not null,
    primary key(dataset,entity,period)
);
