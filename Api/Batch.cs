using Npgsql;

static partial class Ledger
{
    // Each complete sheet is its own checkpoint. Retries need no client-side job state.
    public static async Task<IResult> ImportBatch(Sheet?[] sheets, NpgsqlDataSource db, CancellationToken ct)
    {
        if (sheets.Length is < 1 or > 120)
            throw new InputError("一次提交 1 至 120 份完整月榜。");
        var completed = new List<Receipt>();
        foreach (var sheet in sheets)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (sheet is null) throw new InputError("月榜不能为空。");
                completed.Add(await Import(db,sheet,replayHistory:true));
            }
            catch (InputError ex)
            {
                return Results.Json(new {completed, failedIndex=completed.Count, batchKey=sheet?.BatchKey,
                    error=ex.Message, ex.ConflictId},statusCode:ex.Status);
            }
        }
        return Results.Ok(new {completed});
    }

    public const string Conflict = """
        select json_build_object('id',x.id,'receivedAt',x.received_at,'baselineId',r.id,
            'baseline',r.payload,'incoming',x.incoming,'batchKey',r.batch_key,
            'currentRevision',(select max(rev) from revisions where batch_key=r.batch_key))::text
        from import_conflicts x join revisions r on r.id=x.baseline_id where x.id=$1
        """;

    public const string Changes = """
        select json_build_object('id',r.id,'previousId',p.id,'batchKey',r.batch_key,
            'reason',r.reason,'currency',s.currency,'changes',d.items)::text
        from revisions r join batches b using(batch_key) join scopes s on s.id=b.scope_id
        left join revisions p on p.batch_key=r.batch_key and p.rev=r.rev-1
        cross join lateral (
            select coalesce(json_agg(json_build_object('game',coalesce(a.game,z.game),
                'before',a.amount,'after',z.amount,'beforeState',a.state,'afterState',z.state)
                order by coalesce(a.game,z.game)), '[]') items
            from (select * from reporting_values where revision_id=p.id) a
            full join (select * from reporting_values where revision_id=r.id) z using(game)
            where (a.amount,a.state) is distinct from (z.amount,z.state)
        ) d where r.id=$1
        """;
}
