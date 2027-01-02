using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Npgsql;

static class Series
{
    public record Observation(string Entity, string Period,
        [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal? Value);
    public record Batch(string Dataset, string Metric, string Unit, string Grain, string Source, Observation[] Points);
    public record Point(string Period, decimal? Value, decimal? Change)
    {
        public string? ValueText => Number(Value);
        public string? ChangeText => Number(Change);
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/console/series", () => Results.Content(Program.Asset("series.html"), "text/html; charset=utf-8"));
        app.MapGet("/samples/weather.json", () => Results.Text(Program.Asset("samples.weather.json"), "application/json"));
        app.MapGet("/api/datasets", Catalog);
        app.MapPost("/api/series/{dataset}/revisions", Correct);
        app.MapGet("/api/series/{dataset}/revisions/{revision:int}", Detail);
        app.MapPost("/api/series/import", Import);
        app.MapGet("/api/series", Query);
    }

    static void CheckKey(string? key)
    {
        if (key is null || !Regex.IsMatch(key, @"\A[a-z0-9][a-z0-9_-]{0,63}\z"))
            throw new InputError("数据集 ID 须用小写字母或数字开头，限 64 位，可含 - 和 _。");
    }

    static void CheckText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length > 160 || s != s.Trim() || s.Any(char.IsControl))
            throw new InputError("指标、单位、来源、实体、理由和证据须为不含首尾空白和控制符的文本，最长 160 字。");
    }

    static DateOnly ParseDate(string? s, string grain)
    {
        if (grain == "month") return Input.Month(s);
        if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var d) || d.Year is < 1900 or > 2199)
            throw new InputError("日粒度使用 yyyy-MM-dd，年份 1900 至 2199。");
        return d;
    }

    static NpgsqlCommand Command(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, params object[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var arg in args) cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
        return cmd;
    }

    public record Correction(string RequestId, int ExpectedRevision, string Reason, string Evidence, Observation[] Points);
    const string Rule = "calendar-delta-v1";
    static string Digest(object payload) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload)));

    static string? Number(decimal? x) => x?.ToString("0.########", CultureInfo.InvariantCulture);
    static string Period(DateOnly d, string grain) =>
        d.ToString(grain == "month" ? "yyyy-MM" : "yyyy-MM-dd", CultureInfo.InvariantCulture);

    static Task<IResult> Import(Batch batch, NpgsqlDataSource db, CancellationToken ct)
    {
        CheckText(batch.Metric);
        CheckText(batch.Unit);
        CheckText(batch.Source);
        if (batch.Grain is not ("day" or "month")) throw new InputError("grain 仅支持 day 或 month。");
        return Write(batch.Dataset, batch.Points, batch, null, db, ct);
    }

    static Task<IResult> Correct(string dataset, Correction edit, NpgsqlDataSource db, CancellationToken ct)
    {
        if (edit.ExpectedRevision < 1 || !Regex.IsMatch(edit.RequestId ?? "", @"\A[A-Za-z0-9_-]{1,100}\z"))
            throw new InputError("请指定正整数基准版本和请求号（1 至 100 位字母、数字、短横线或下划线）。");
        CheckText(edit.Reason);
        CheckText(edit.Evidence);
        return Write(dataset, edit.Points, null, edit, db, ct);
    }

    static IResult Receipt(string dataset, int revision, int changed) =>
        Results.Ok(new { dataset, revision, changed, href = $"/api/series/{dataset}/revisions/{revision}" });

    static async Task<IResult> Write(string dataset, Observation[] points, Batch? batch, Correction? edit,
                                    NpgsqlDataSource db, CancellationToken ct)
    {
        CheckKey(dataset);
        if (points is not { Length: >= 1 and <= 5000 })
            throw new InputError("每批须有 1 至 5000 个数值。");
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        if (batch != null)
        {
            await using var define = Command(conn, tx, """
                insert into series_datasets(dataset,metric,unit,grain,source) values ($1,$2,$3,$4,$5)
                on conflict do nothing
                """, dataset, batch.Metric, batch.Unit, batch.Grain, batch.Source);
            await define.ExecuteNonQueryAsync(ct);
        }
        // All writers acquire this row before reading receipts or comparing values.
        await using var gate = Command(conn, tx, """
            select metric,unit,grain,source,current_revision from series_datasets where dataset=$1 for update
            """, dataset);
        string grain;
        int current;
        await using (var r = await gate.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) throw new InputError("未找到数据集。", 404);
            grain = r.GetString(2);
            current = r.GetInt32(4);
            if (batch != null && (batch.Metric != r.GetString(0) || batch.Unit != r.GetString(1) ||
                                  batch.Grain != grain || batch.Source != r.GetString(3)))
                throw new InputError("该数据集的指标、单位、粒度或来源已固定，请使用新 ID。", 409);
        }
        var keys = new HashSet<(string, DateOnly)>();
        var dates = new DateOnly[points.Length];
        var values = new decimal[dates.Length];
        for (int i = 0; i < dates.Length; i++)
        {
            var p = points[i];
            if (p?.Value is not decimal value || value < -1e20m || value > 1e20m || decimal.Round(value, 8) != value)
                throw new InputError("数值绝对值最多 10 的 20 次方，最多 8 位小数。缺失期请省略整行。");
            CheckText(p.Entity);
            dates[i] = ParseDate(p.Period, grain);
            values[i] = value;
            if (!keys.Add((p.Entity, dates[i]))) throw new InputError("同批内实体和日期不能重复。");
        }

        string hash = Digest(new {
            dataset, batch?.Metric, batch?.Unit, grain, batch?.Source, edit?.ExpectedRevision, edit?.Reason, edit?.Evidence,
            rows = points.OrderBy(p => p.Entity, StringComparer.Ordinal).ThenBy(p => p.Period, StringComparer.Ordinal)
                         .Select(p => new { p.Entity, p.Period, value = Number(p.Value) })
        });
        if (edit != null)
        {
            await using var prior = Command(conn, tx, """
                select revision,request_hash,changed from series_revisions where dataset=$1 and request_id=$2
                """, dataset, edit.RequestId);
            await using var r = await prior.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                if (r.GetString(1) != hash) throw new InputError("此请求号已用于其他内容。", 409);
                return Receipt(dataset, r.GetInt32(0), r.GetInt32(2));
            }
            if (current != edit.ExpectedRevision)
                throw new InputError($"数据已更新到 v{current}，请重新加载并核对。", 409);
        }

        object[] args = [dataset, points.Select(p => p.Entity).ToArray(), dates, values];
        const string delta = """
            select i.*,p.value as previous from unnest($2::text[],$3::date[],$4::numeric[]) i(entity,period,value)
            left join series_points p on p.dataset=$1 and p.entity=i.entity and p.period=i.period
            where p.value is distinct from i.value
            """;
        await using var compare = Command(conn, tx,
            $"select count(*)::int,count(previous)::int from ({delta}) d", args);
        int changed;
        await using (var r = await compare.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            changed = r.GetInt32(0);
            if (batch != null && r.GetInt32(1) > 0)
                throw new InputError("已有同实体、同日期的不同值，整批未写入。", 409);
        }
        if (changed == 0 && edit != null) throw new InputError("全部数值与当前版本相同，未创建修订。");
        int revision = current;
        if (changed > 0)
        {
            revision++;
            await using var header = Command(conn, tx, """
                insert into series_revisions(dataset,revision,previous_revision,request_id,request_hash,
                    reason,evidence,actor,rule_version,changed)
                values ($1,$2,$2-1,$3,$4,$5,$6,$7,$8,$9)
                """, dataset, revision, edit?.RequestId ?? $"system:import:{Guid.NewGuid():N}", hash,
                edit?.Reason ?? "首次导入或追加", edit?.Evidence ?? batch!.Source,
                edit == null ? "local-import" : "local-editor", Rule, changed);
            await header.ExecuteNonQueryAsync(ct);
            await using var write = Command(conn, tx, $"""
                with appended as (
                    insert into series_point_versions(dataset,entity,period,revision,value)
                    select $1,entity,period,$5,value from ({delta}) d returning dataset,entity,period,value
                )
                insert into series_points(dataset,entity,period,value) select * from appended
                on conflict (dataset,entity,period) do update set value=excluded.value
                """, [..args,revision]);
            if (await write.ExecuteNonQueryAsync(ct) != changed) throw new InvalidOperationException();
            await using var advance = Command(conn, tx,
                "update series_datasets set current_revision=$2 where dataset=$1", dataset, revision);
            await advance.ExecuteNonQueryAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
        return edit != null ? Receipt(dataset, revision, changed)
            : Results.Ok(new { dataset, inserted = changed, unchanged = dates.Length - changed, revision });
    }

    static async Task<IResult> Catalog(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var q = db.CreateCommand("""
            select d.dataset, metric, unit, grain, source, current_revision, entity, min(period), max(period),count(*)
            from series_datasets d left join series_points using(dataset)
            group by d.dataset,entity order by d.dataset,entity
            """);
        var list = new List<object>();
        List<object> entities = [];
        string? last = null;
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var dataset = r.GetString(0);
            var grain = r.GetString(3);
            if (last != dataset)
            {
                last = dataset;
                entities = [];
                list.Add(new { dataset, metric = r.GetString(1), unit = r.GetString(2), grain,
                    source = r.GetString(4), revision = r.GetInt32(5), entities });
            }
            if (!r.IsDBNull(6)) entities.Add(new { entity = r.GetString(6), count = r.GetInt64(9),
                from = Period(r.GetFieldValue<DateOnly>(7), grain), to = Period(r.GetFieldValue<DateOnly>(8), grain) });
        }
        return Results.Ok(list);
    }

    static async Task<IResult> Detail(string dataset, int revision, NpgsqlDataSource db, CancellationToken ct)
    {
        CheckKey(dataset);
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var q = new NpgsqlCommand("""
            select previous_revision,request_id,request_hash,reason,evidence,actor,received_at,rule_version,changed,grain
            from series_revisions join series_datasets using(dataset) where dataset=@dataset and revision=@revision;
            select entity,period,(select value from series_point_versions p
                where (p.dataset,p.entity,p.period)=(v.dataset,v.entity,v.period)
                and p.revision < @revision order by revision desc limit 1),value
            from series_point_versions v where dataset=@dataset and revision=@revision order by entity,period
            """, conn);
        q.Parameters.AddWithValue("dataset", dataset);
        q.Parameters.AddWithValue("revision", revision);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InputError("未找到该版本。", 404);
        var changes = new List<object>();
        string grain = r.GetString(9);
        var result = new { dataset, revision, previousRevision = r.GetInt32(0), requestId = r.GetString(1),
            requestHash = r.IsDBNull(2) ? null : r.GetString(2), reason = r.GetString(3), evidence = r.GetString(4),
            actor = r.GetString(5), receivedAt = r.GetDateTime(6), ruleVersion = r.GetString(7),
            changed = r.GetInt32(8), changes };
        await r.NextResultAsync(ct);
        while (await r.ReadAsync(ct))
        {
            decimal? oldValue = r.IsDBNull(2) ? null : r.GetDecimal(2);
            decimal newValue = r.GetDecimal(3);
            changes.Add(new { entity = r.GetString(0), period = Period(r.GetFieldValue<DateOnly>(1), grain),
                oldValue, newValue, oldText = Number(oldValue), newText = Number(newValue) });
        }
        return Results.Ok(result);
    }

    static async Task<IResult> Query(string dataset, string entity, string from, string to, int? asOf,
                                     NpgsqlDataSource db, CancellationToken ct)
    {
        CheckKey(dataset);
        CheckText(entity);
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using var meta = Command(conn, tx, """
            select metric,unit,grain,source,current_revision from series_datasets d
            where dataset=$1 and exists(select from series_point_versions p where p.dataset=d.dataset
              and p.entity=$2 and p.revision<=least($3,d.current_revision))
            """, dataset, entity, asOf ?? int.MaxValue);
        string metric, unit, grain, source;
        int revision;
        await using (var r = await meta.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) throw new InputError("该版本没有此数据集或实体。", 404);
            metric = r.GetString(0);
            unit = r.GetString(1);
            grain = r.GetString(2);
            source = r.GetString(3);
            revision = asOf ?? r.GetInt32(4);
            if (revision > r.GetInt32(4)) throw new InputError("未找到该版本。", 404);
        }
        var start = ParseDate(from, grain);
        var end = ParseDate(to, grain);
        if (end < start || (grain == "day" && end.DayNumber - start.DayNumber >= 5000))
            throw new InputError("结束期须不早于开始期，单次最多查询 5000 期。");
        // Use the projection for current queries, under the same snapshot as the version read.
        const string currentJoin = "series_points p on p.dataset=$1 and p.entity=$2 and p.period=a.period";
        const string replayJoin = """
            lateral (
                select value from series_point_versions v where dataset=$1 and entity=$2
                    and v.period=a.period and revision<=$6 order by revision desc limit 1
            ) p on true
            """;
        await using var query = Command(conn, tx, $"""
            with axis as (
              select t::date as period from generate_series($3::date::timestamp, $4::date::timestamp,
                   case when $5='month' then interval '1 month' else interval '1 day' end) t
            )
            select a.period, p.value, p.value-lag(p.value) over(order by a.period)
            from axis a left join {(asOf == null ? currentJoin : replayJoin)}
            order by a.period
            """, dataset, entity, start, end, grain);
        if (asOf != null) query.Parameters.AddWithValue(revision);
        var points = new List<Point>();
        await using (var r = await query.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                points.Add(new Point(r.GetFieldValue<DateOnly>(0).ToString(
                    grain == "month" ? "yyyy-MM" : "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    r.IsDBNull(1) ? null : r.GetDecimal(1), r.IsDBNull(2) ? null : r.GetDecimal(2)));
        await tx.CommitAsync(ct);
        var missing = points.Count(p => p.Value is null);
        var insights = new List<string> { $"{source}记录的{entity}（{metric}）共 {points.Count} 期，缺 {missing} 期。缺失期及其下一期不计算变化。" };
        var peak = points.Where(p => p.Value.HasValue).MaxBy(p => p.Value);
        if (peak != null) insights.Add($"已收录最高值出现在 {peak.Period}，为 {peak.Value:0.########} {unit}。");
        var latest = points.LastOrDefault(p => p.Change.HasValue);
        if (latest != null)
            insights.Add($"最近可比较的 {latest.Period} 较上一期变化 {latest.Change:+0.########;-0.########;0} {unit}。");
        else insights.Add("查询范围内没有连续两期的观测。");
        var digest = Digest(new { dataset, metric, unit, grain, source, entity, from, to, revision, ruleVersion = Rule,
            rows = points.Select(p => new { p.Period, p.ValueText, p.ChangeText }) });
        return Results.Ok(new { dataset, metric, unit, grain, source, entity, from, to, revision,
            ruleVersion = Rule, digest, points, insights });
    }
}
