using System.Globalization;
using System.Text.Json.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

record Definition(string Series, string Region, string Platform, string Currency, string Method, string Estimate);
record Sheet(string BatchKey, int ExpectedRevision, string Month, Definition Scope, string Issue,
             string? VideoUrl, string? Evidence, string? Reason, string Csv,
             [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Partial=false,
             [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string[]? ExcludePrevious=null,
             [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string[]? ExcludeNext=null);
record Entry(string Game, string Name, string? Alias, string State, decimal? Amount, decimal? CnIos, decimal? Multiplier, decimal? Printed,
             string? RegionBasis, decimal? OverseasIos, decimal? OverseasAndroid);
record Receipt(long Id, int ScopeId, int Revision, bool Changed, int Rows);
class InputError(string message, int status = 400, long? conflictId = null) : Exception(message)
{
    public int Status => status;
    public long? ConflictId => conflictId;
}

static class Input
{
    const string Header = "game,name,alias,state,amount";
    public static string Key(string? value)
    {
        if (value is null || !Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9_-]{0,63}\z"))
            throw new InputError("游戏与批次 ID 仅限小写字母、数字、下划线和连字符，首位须为字母或数字，最多 64 位。");
        return value;
    }

    public static DateOnly Month(string? value)
    {
        if (!DateOnly.TryParseExact(value + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                   DateTimeStyles.None, out var d) || d.Year is < 1900 or > 2199)
            throw new InputError("月份格式为 yyyy-MM，年份 1900 至 2199。");
        return d;
    }

    static void CheckText(string? text, int max = 120)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim() != text ||
            text.Length > max || text.Any(char.IsControl))
            throw new InputError($"文本必填、最多 {max} 字，不能有控制符或首尾空格。未知口径填 unknown。");
    }

    public static List<Entry> Parse(Sheet input)
    {
        Key(input.BatchKey);
        Month(input.Month);
        var s = input.Scope ?? throw new InputError("缺少 scope。");
        foreach (var field in new[] { s.Series, s.Region, s.Platform, s.Method, s.Currency, input.Issue })
            CheckText(field);
        if (s.Estimate is not ("yes" or "no" or "unknown") || !Regex.IsMatch(s.Currency, @"\A[A-Z]{3}\z"))
            throw new InputError("estimate 取 yes、no 或 unknown，原币种使用三位大写代码，未知用 XXX。");
        if (input.ExpectedRevision < 0) throw new InputError("版本不可为负。");
        if (input.Evidence != null) CheckText(input.Evidence, 500);
        if (input.Reason != null) CheckText(input.Reason, 500);
        if (input.VideoUrl != null)
        {
            CheckText(input.VideoUrl, 1000);
            if (!Uri.TryCreate(input.VideoUrl, UriKind.Absolute, out var u) || u.Scheme != "https" || u.UserInfo != "")
                throw new InputError("视频链接须是 HTTPS 地址或 null。");
        }

        if (string.IsNullOrWhiteSpace(input.Csv) || input.Csv.Length > 500_000 || input.Csv.Contains('\0'))
            throw new InputError("需要 UTF-8 CSV，最多 50 万字符。");
        using var csv = new TextFieldParser(new StringReader(input.Csv.TrimStart('\uFEFF')));
        csv.SetDelimiters(",");
        csv.TrimWhiteSpace = true;
        var rows = new List<Entry>();
        var seen = new HashSet<string>();
        try
        {
            var header = csv.ReadFields();
            const string extended = Header + ",cn_ios,cn_android_multiplier";
            const string full = extended + ",cn_android_printed";
            const string regions = full + ",region_basis,overseas_ios,overseas_android";
            bool regional = header?.SequenceEqual(regions.Split(',')) == true;
            bool printedColumn = regional || header?.SequenceEqual(full.Split(',')) == true;
            bool extra = printedColumn || header?.SequenceEqual(extended.Split(',')) == true;
            if (!extra && header?.SequenceEqual(Header.Split(',')) != true)
                throw new InputError("CSV 表头必须是 " + Header + "、" + extended + "、" + full + " 或 " + regions);
            while (!csv.EndOfData)
            {
                var line = csv.LineNumber;
                var f = csv.ReadFields();
                if (f == null || f.Length != header!.Length) throw new InputError($"第 {line} 行列数与表头不一致。");
                var game = Key(f[0]);
                if (!seen.Add(game)) throw new InputError($"第 {line} 行重复游戏 {game}。");
                CheckText(f[1]);
                if (f[2] != "") CheckText(f[2]);
                decimal? amount = null;
                if (f[3] == "listed")
                {
                    if (!Regex.IsMatch(f[4], @"\A[0-9]{1,16}(\.[0-9]{1,4})?\z"))
                        throw new InputError($"第 {line} 行须填原币基本单位金额，最多 16 位整数和 4 位小数。");
                    amount = decimal.Parse(f[4], CultureInfo.InvariantCulture);
                }
                else if (f[3] is not ("unlisted" or "missing") || f[4] != "")
                    throw new InputError($"第 {line} 行 state 仅接受 listed、unlisted 或 missing，后两种必须留空金额。");
                decimal? ios = null;
                decimal? multiplier = null;
                if (extra && f[5] != "")
                {
                    if (amount == null || !Regex.IsMatch(f[5], @"\A[0-9]{1,16}(\.[0-9]{1,4})?\z"))
                        throw new InputError($"第 {line} 行国服 iOS 金额无效。");
                    ios = decimal.Parse(f[5], CultureInfo.InvariantCulture);
                    if (ios > amount) throw new InputError($"第 {line} 行国服 iOS 超过画面小计。");
                }
                if (extra && f[6] != "")
                {
                    if (ios == null || f[6] is not ("0.9" or "1.1" or "1.3" or "1.4" or "1.5" or "1.6" or "1.7" or "1.75" or "1.8" or "1.85" or "1.9" or "1.95" or "2" or "2.3" or "2.4" or "2.5" or "2.7" or "3.1" or "3.3" or "3.5" or "3.6" or "3.94" or "4" or "4.1" or "4.2" or "4.3" or "4.9" or "7" or "7.2" or "7.7") || s.Estimate != "yes" || input.Evidence == null)
                        throw new InputError($"第 {line} 行请提供已支持的倍率、国服 iOS 基数及估算证据。");
                    multiplier = decimal.Parse(f[6],CultureInfo.InvariantCulture);
                }
                decimal? printed = null;
                if (printedColumn && f[7] != "")
                {
                    if (multiplier == null || !Regex.IsMatch(f[7], @"\A[0-9]{1,16}(\.[0-9]{1,4})?\z"))
                        throw new InputError($"第 {line} 行原表安卓估算要求非负金额、原倍率和来源证据。");
                    printed = decimal.Parse(f[7], CultureInfo.InvariantCulture);
                }
                string? regionBasis = null;
                decimal? overseasIos = null, overseasAndroid = null;
                if (regional)
                {
                    regionBasis = f[8];
                    if (regionBasis == "overseas_aggregate")
                    {
                        if (input.Evidence == null || ios == null ||
                            !Regex.IsMatch(f[9], @"\A[0-9]{1,16}(\.[0-9]{1,4})?\z") ||
                            !Regex.IsMatch(f[10], @"\A[0-9]{1,16}(\.[0-9]{1,4})?\z"))
                            throw new InputError($"第 {line} 行须有大陆 iOS、外服双端汇总和证据。");
                        overseasIos = decimal.Parse(f[9], CultureInfo.InvariantCulture);
                        overseasAndroid = decimal.Parse(f[10], CultureInfo.InvariantCulture);
                        if (amount != ios + overseasIos + overseasAndroid)
                            throw new InputError($"第 {line} 行小计应仅含大陆 iOS 和外服双端，不可叠加分区。");
                    }
                    else if (regionBasis is not ("listed_regions" or "international" or "overseas_column") ||
                             f[9] != "" || f[10] != "")
                        throw new InputError($"第 {line} 行地区类型无效或重复填入外服合计。");
                }
                rows.Add(new(game,f[1],f[2] == "" ? null : f[2],f[3],amount,ios,multiplier,printed,regionBasis,overseasIos,overseasAndroid));
                if (rows.Count > 2000) throw new InputError("每批最多 2000 行。");
            }
        }
        catch (MalformedLineException e) { throw new InputError($"CSV 第 {e.LineNumber} 行引号格式错误。"); }
        if (rows.Count == 0) throw new InputError("空批次不可导入。");
        foreach (var key in (input.ExcludePrevious ?? []).Concat(input.ExcludeNext ?? []))
            if (!seen.Contains(key)) throw new InputError("环比排除项必须属于本批游戏。");
        return rows;
    }
}
