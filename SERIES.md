# 通用时间序列接口

在 API 启动后，打开另一个 PowerShell 窗口，进入与 `start.ps1` 同级的目录。下面的虚构气温数据只写入 `series_datasets` 和 `series_points`，不会出现在游戏榜单或公司汇总中。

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
- 同批重复实体和日期返回 400。已存在的同键同值跳过，已有值冲突或定义不一致返回 409 并整批回滚。需要保存修订时请使用新数据集 ID，以便保留旧版本。

## 查询契约

`GET /api/series?dataset=weather-demo&entity=station-a&from=2025-01&to=2025-04` 按一个数据集、一个实体、含首尾的日期范围查询，最多 5000 期。参数值如含中文或特殊字符请做 URL 编码。未注册的数据集或实体返回 404。

返回定义字段、实体、按日历升序的 `points` 和中文解读 `insights`。每个点有 `period`、`value`、`change`。变化量按当期值减去紧邻上一期的值计算，沿用指标单位。范围首期、缺失期及缺失后的首期变化均为 `null`。解读只基于本次范围内有值的记录，指出缺失数量、最高值首次出现的时间和最近一次可比较的变化。
