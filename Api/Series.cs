using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;

static class Series
{
    public record Observation(string Entity, string Period, decimal? Value);
    public record Batch(string Dataset, string Metric, string Unit, string Grain, string Source, Observation[] Points);
    public record Point(string Period, decimal? Value, decimal? Change);

    public static void Map(WebApplication app)
    {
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
            throw new InputError("指标、单位、来源及实体须为不含首尾空白和控制符的文本，最长 160 字。");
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

    static async Task<IResult> Import(Batch batch, NpgsqlDataSource db, CancellationToken ct)
    {
        CheckKey(batch.Dataset);
        CheckText(batch.Metric);
        CheckText(batch.Unit);
        CheckText(batch.Source);
        if (batch.Grain is not ("day" or "month")) throw new InputError("grain 仅支持 day 或 month。");
        if (batch.Points is not { Length: >= 1 and <= 5000 })
            throw new InputError("每批须有 1 至 5000 个数值。");
        var keys = new HashSet<(string, DateOnly)>();
        var dates = new DateOnly[batch.Points.Length];
        var values = new decimal[dates.Length];
        for (int i = 0; i < dates.Length; i++)
        {
            var p = batch.Points[i];
            if (p?.Value is not decimal value || value < -1e20m || value > 1e20m || decimal.Round(value, 8) != value)
                throw new InputError("数值绝对值最多 10 的 20 次方，最多 8 位小数。缺失期请省略整行。");
            CheckText(p.Entity);
            dates[i] = ParseDate(p.Period, batch.Grain);
            values[i] = value;
            if (!keys.Add((p.Entity, dates[i]))) throw new InputError("同批内实体和日期不能重复。");
        }
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        object[] definition = [batch.Dataset, batch.Metric, batch.Unit, batch.Grain, batch.Source];
        await using var define = Command(conn, tx, """
            insert into series_datasets(dataset, metric, unit, grain, source)
            values ($1, $2, $3, $4, $5) on conflict do nothing
            """, definition);
        await define.ExecuteNonQueryAsync(ct);
        // Serialize writers to a dataset, then check conflicts against a fresh snapshot.
        await using var gate = Command(conn, tx, """
            select 1 from series_datasets
            where (dataset,metric,unit,grain,source)=($1,$2,$3,$4,$5) for update
            """, definition);
        if (await gate.ExecuteScalarAsync(ct) is null)
            throw new InputError("该数据集的指标、单位、粒度或来源已固定，请使用新 ID。", 409);
        await using var write = Command(conn, tx, """
            with incoming as (
                select * from unnest($2::text[], $3::date[], $4::numeric[]) as u(entity,period,value)
            ), added as (
                insert into series_points(dataset,entity,period,value)
                select $1,entity,period,value from incoming
                on conflict do nothing returning 1
            )
            select (select count(*)::int from added),
                   exists(select from incoming i join series_points p using(entity,period)
                          where p.dataset=$1 and p.value<>i.value)
            """, batch.Dataset, batch.Points.Select(p => p.Entity).ToArray(), dates, values);
        int inserted;
        await using (var reader = await write.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            if (reader.GetBoolean(1)) throw new InputError("已有同实体、同日期的不同值，整批未写入。", 409);
            inserted = reader.GetInt32(0);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { batch.Dataset, inserted, unchanged = dates.Length - inserted });
    }

    static async Task<IResult> Query(string dataset, string entity, string from, string to,
                                     NpgsqlDataSource db, CancellationToken ct)
    {
        CheckKey(dataset);
        CheckText(entity);
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var meta = Command(conn, null, """
            select metric,unit,grain,source from series_datasets d
            where dataset=$1 and exists(select from series_points p where p.dataset=d.dataset and p.entity=$2)
            """, dataset, entity);
        string metric, unit, grain, source;
        await using (var r = await meta.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) throw new InputError("未找到该数据集或实体。", 404);
            metric = r.GetString(0);
            unit = r.GetString(1);
            grain = r.GetString(2);
            source = r.GetString(3);
        }
        var start = ParseDate(from, grain);
        var end = ParseDate(to, grain);
        if (end < start || (grain == "day" && end.DayNumber - start.DayNumber >= 5000))
            throw new InputError("结束期须不早于开始期，单次最多查询 5000 期。");
        await using var query = Command(conn, null, """
            with axis as (
              select t::date as period from generate_series($3::date::timestamp, $4::date::timestamp,
                   case when $5='month' then interval '1 month' else interval '1 day' end) t
            )
            select a.period, p.value, p.value-lag(p.value) over(order by a.period)
            from axis a left join series_points p on p.dataset=$1 and p.entity=$2 and p.period=a.period
            order by a.period
            """, dataset, entity, start, end, grain);
        var points = new List<Point>();
        await using (var r = await query.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                points.Add(new Point(r.GetFieldValue<DateOnly>(0).ToString(
                    grain == "month" ? "yyyy-MM" : "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    r.IsDBNull(1) ? null : r.GetDecimal(1), r.IsDBNull(2) ? null : r.GetDecimal(2)));
        var missing = points.Count(p => p.Value is null);
        var insights = new List<string> { $"{source}记录的{entity}（{metric}）共 {points.Count} 期，缺 {missing} 期。缺失期及其下一期不计算变化。" };
        var peak = points.Where(p => p.Value.HasValue).MaxBy(p => p.Value);
        if (peak != null) insights.Add($"已收录最高值出现在 {peak.Period}，为 {peak.Value:0.########} {unit}。");
        var latest = points.LastOrDefault(p => p.Change.HasValue);
        if (latest != null)
            insights.Add($"最近可比较的 {latest.Period} 较上一期变化 {latest.Change:+0.########;-0.########;0} {unit}。");
        else insights.Add("查询范围内没有连续两期的观测。");
        return Results.Ok(new { dataset, metric, unit, grain, source, entity, points, insights });
    }
}
