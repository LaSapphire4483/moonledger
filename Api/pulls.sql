-- v1. One row per draw. An account is a local nickname only.
create table if not exists pull_entries (
    game text not null, account text not null, kind text not null, pool text not null,
    draw_id text not null, drawn date not null, item text not null, hit boolean not null,
    version smallint not null default 1 check(version=1),
    primary key(game, account, kind, pool, draw_id),
    check (length(game) between 1 and 80 and length(account) between 1 and 80
       and length(kind) between 1 and 80 and length(pool) between 1 and 80
       and length(draw_id) between 1 and 80 and length(item) between 1 and 80)
);
