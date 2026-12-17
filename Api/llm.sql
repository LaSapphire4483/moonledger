-- Independent local snapshot. Never join catalogue totals to individual model rows.
create table if not exists llm_metadata (
    snapshot date primary key,
    broad_through date not null check (broad_through <= snapshot),
    digest text not null, filename text not null, broad_url text not null,
    directory_url text not null, example_url text not null, notes text[] not null
);
create table if not exists llm_releases (
    ordinal int primary key check (ordinal>0),
    released date not null,
    name text not null, vendor text not null, directory text not null check (directory like 'https://%'),
    unique (released, vendor, name)
);
create table if not exists llm_milestones (
    ordinal int primary key check (ordinal>0),
    period text not null, yr int not null,
    first_month int not null check (first_month between 1 and 12),
    last_month int not null check (last_month between first_month and 12),
    title text not null, models text not null, note text not null,
    vendors text[] not null check (cardinality(vendors)>0),
    links text[] not null check (cardinality(links)>0)
);
create table if not exists llm_annual (
    yr int primary key, broad int, open_weights int,
    selected int not null check (selected>=0), milestones int not null check (milestones>=0),
    check ((broad is null) = (open_weights is null) and open_weights between 0 and broad)
);
