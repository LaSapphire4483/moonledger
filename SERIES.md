# 通用时间序列接口

在 API 启动后，打开另一个 PowerShell 窗口，进入与 `start.ps1` 同级的目录。下面的虚构气温数据单独保存到通用序列的定义、当前值和两张历史表，不会出现在游戏榜单或公司汇总中。

```powershell
$api = 'http://127.0.0.1:5187/api/series'
$sample = (Resolve-Path '.\samples\weather.json').Path
Invoke-RestMethod -Method Post -Uri "$api/import" -ContentType 'application/json; charset=utf-8' -InFile $sample
Invoke-RestMethod -Method Post -Uri "$api/import" -ContentType 'application/json; charset=utf-8' -InFile $sample
$view = Invoke-RestMethod -Uri "$($api)?dataset=weather-demo&entity=station-a&from=2025-01&to=2025-04"
$view.points | Format-Table
$view.insights
```

空库首次导入新增 3 条。第二次返回 `inserted=0`、`unchanged=3`。2 月比 1 月升高 2.5 ℃。3 月没有数据，因此 4 月只展示 13 ℃，不与 2 月计算变化。

## 新指标接入

复制 [weather.json](samples/weather.json) 后替换数据集定义和观测数组，发送至 `POST /api/series/import`。每个数据集记录一个指标，可有多个实体。例如两栋楼的日用电量可共用同一个数据集，以楼名区分实体。

- `dataset` 是 1 至 64 位小写字母、数字、短横线或下划线组成的标识，须以字母或数字开头。
- `metric`、`unit`、`source` 分别为指标、单位、来源。`grain` 可选 `month`（yyyy-MM）或 `day`（yyyy-MM-dd），年份限 1900 至 2199。首次成功提交自动注册定义。更换指标、单位、来源或粒度时使用新的数据集 ID。
- `points` 每批 1 至 5000 项，每项含 `entity`、`period`、`value`。实体和上述三个文本字段长度为 1 至 160 字，不能有首尾空白、控制符。数值绝对值不超过 10 的 20 次方，最多 8 位小数。支持负值和明确的零。缺失期省略整行。
- 同批重复实体和日期返回 400。已存在的同键同值跳过，已有值冲突或定义不一致返回 409 并整批回滚。若要更正已有观测，请在原数据集使用下方修订入口。

## 查询契约

`GET /api/series?dataset=weather-demo&entity=station-a&from=2025-01&to=2025-04` 按一个数据集、一个实体、含首尾的日期范围查询，最多 5000 期。参数值如含中文或特殊字符请做 URL 编码。未注册的数据集或实体返回 404。

返回定义字段、实体、按日历升序的 `points` 和中文解读 `insights`。每个点有 `period`、`value`、`change`。变化量按当期值减去紧邻上一期的值计算，沿用指标单位。范围首期、缺失期及缺失后的首期变化均为 `null`。解读只基于本次范围内有值的记录，指出缺失数量、最高值首次出现的时间和最近一次可比较的变化。

## 从工作台回放

请在全新的模拟演示库试用。首页 → 数据工作台 → 序列回放。可以点「导入虚构气温样例」，也可沿用上面的命令。切换数据集、实体、版本和日期，点击「查看」。指定版本只读，切回「最新」可更正一个值或在查询范围内补录一个缺失期。变更记录覆盖该版本的所有实体，浅绿色仅标记当前表中的变动。证据引用以纯文本保存，不上传附件。

在最新版本选择 2025-02，输入 11.5，填写复核理由和来源后保存。也可以用下列命令完成同一次更正。两种方式任选一种，初版数据需仍为 v1。

```powershell
$edit = @{
    requestId = 'weather-demo-fix-001'
    expectedRevision = 1
    reason = '模拟复核，二月原始录入多记 1 ℃'
    evidence = 'demo:weather-check-02'
    points = @(@{entity='station-a'; period='2025-02'; value=11.5})
} | ConvertTo-Json -Depth 5
Invoke-RestMethod -Method Post -Uri "$api/weather-demo/revisions" -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($edit))
Invoke-RestMethod "$api/weather-demo/revisions/2"
$range = "$($api)?dataset=weather-demo&entity=station-a&from=2025-01&to=2025-04"
foreach ($v in 1,2) {
    $result = Invoke-RestMethod "$range&asOf=$v"
    $result.points | Format-Table period,value,change
    $result.digest
}
```

| 版本 | 1 月 | 2 月 | 2 月较前月 | 3 月 | 4 月 | 4 月较前月 |
|---|---:|---:|---:|---|---:|---|
| v1 | 10 | 12.5 | +2.5 | 缺失 | 13 | 不计算 |
| v2 | 10 | 11.5 | +1.5 | 缺失 | 13 | 不计算 |

## 接口和冲突

- `GET /api/datasets` 返回本账本的通用序列定义、当前版本以及每个实体的起止期和点数。数据集按整体递增版本，同一个版本可改多个实体。
- `POST /api/series/import` 保留原有约束。只在确有新增时产生一版，额外返回 revision。更正后的值与样例冲突时，重新导入旧文件会得到 409。
- `POST /api/series/{dataset}/revisions` 要求正整数 expectedRevision、请求号 requestId（字母、数字、下划线或短横线，1 至 100 位）、reason 和 evidence（各 1 至 160 字）。points 规则同上。省略的日期保留。全部同值、参数不合法或缺理由返回 400，不占用请求号。未找到数据集返回 404。成功返回 dataset、revision、changed、href。
- 在数据集行锁内优先核对已成功请求。重试应保留请求号与原内容，成功后即使最新版本变化仍返回原回执。点顺序和小数尾零不影响同一性。同号异载或新请求基期过旧返回 409，请刷新并人工核对。页面在本次打开期间对相同的失败提交复用请求号。刷新后应先看变更历史再决定是否重试。
- `GET /api/series/{dataset}/revisions/{revision}` 返回前版、时间、请求摘要、理由、证据、变动前后值。actor 仅标记本机导入、修订或旧版迁入的路径，未做身份认证。
- `GET /api/series` 可加 `asOf=1` 固定查询。未指定时读取同一快照内的当前版。版本不存在或当时尚无该实体时返回 404。响应有 revision、ruleVersion、digest 和精确十进制文本 valueText、changeText。规则 calendar-delta-v1 用完整日历计算绝对差值。SHA-256 摘要包含版本、固定定义、规则、查询条件和按期排序的值与差值，排除时间戳、副本名和显示文本。

## 备份复查

在「复查本次结果」记下两个固定版本的查询和摘要。导出 .mlbk，校验后输入新名称，恢复为新副本。重启后从「备份与恢复」打开该副本，确认顶栏副本名，在副本地址上重复相同查询。两个版本各自的摘要应保持不变。仅在副本保存 v3，再回主账本确认仍为 v2。

MoonLedger/2 增加 series_revisions 和 series_point_versions 两表。恢复时核对版本连续性、每版变动条数及历史最新值与当前值是否一致。公开版 MoonLedger/1 按原 22 表清单验证后，在新空间将每个已有观测的数据集登记为基线 v1，时间为迁入时间，旧请求摘要留空。更早的修订历史无法从旧文件推断。空集保留 v0，首次写入产生 v1。请仅恢复可信的本地文件，备份未加密。

`Tests/SeriesChecks.cs` 中的中断模拟只在随机测试 schema 内创建触发器。浏览器测试默认用模拟数据构造 v1 文件，也支持将环境变量 ML_TEST_V1 指向由旧公开版导出、只含原始气温样例和其他模拟数据的备份。不要使用个人备份或现用数据库。
