# MoonLedger

本地运行的时间序列数据库与可视化工具。游戏月榜用来观察同一统计口径下的变化，LLM 年表用来查阅发布记录与重要节点。后端使用 C#、ASP.NET Core 10、PostgreSQL 17 和 Npgsql，浏览器界面使用原生 HTML、JavaScript 与 SVG。

**本仓库只提供源码和模拟数据。** 首次启动无需第三方榜单或模型清单。没有线上服务。API 提供写入能力，只监听本机，不含用户认证，请勿直接暴露到公网。

## Windows 快速体验

1. 安装 .NET 10 SDK 和 Docker Desktop。启用 WSL 2 和 Linux 容器，打开 Docker Desktop 并等待引擎就绪。
2. 在本目录打开 PowerShell。第一次运行需要联网下载 NuGet 依赖和 PostgreSQL 镜像。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\start.ps1
```

3. 打开 [本机首页](http://127.0.0.1:5187/)。首页可以比较最多四款游戏。点选月份、悬停或用方向键看读数，展开证据并按筛选结果导出 CSV。
4. 试试「模拟·月光航邮」缺少 3 月的情况。浅色虚线连接已有节点，3 月仍为空。区间使用算术中点，保留上下界。只给最高值的记录用菱形标识，不与单值混算。不同来源、口径及未解决冲突不会跨接或计算环比。
5. 顶栏的 [LLM 年表](http://127.0.0.1:5187/llm) 可按年、厂商、名称和日期查询。发布记录按北京时间自动计算距今天数，月段保留原精度。也可直接查看[模型发布日期对照表](#模型发布日期对照表)。不同目录的年度统计不可相加，开放权重属于对应总数的一部分。
6. [数据工作台](http://127.0.0.1:5187/console) 的「导入三个月虚构样例」可测试录入、月榜和修订历史。工作台批次与首页预置图表示例分开存储。先导入批次再查月榜或公司产品构成。公司占比仅以已覆盖、同口径、有归属的记录为准。
7. 从工作台进入[序列回放](http://127.0.0.1:5187/console/series)，导入虚构气温。把 2025 年 2 月改为 11.5 ℃，填好理由和证据后保存。切换 v1 与 v2，查看前后值和逐月差值。详见[序列修订和复查](SERIES.md)。

按 Ctrl+C 停止应用。下列命令分开使用。

```powershell
# 停止数据库，保留卷
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\start.ps1 -StopDb
# 重放模拟数据后退出
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\start.ps1 -Replay
# 在临时 schema 运行集成测试
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\start.ps1 -Test
```

启动脚本在本目录生成私有的 `.moon-local.json`，其中包含 Compose 项目名和随机密码。该配置与数据库卷配套，请安全备份，不要上传或粘贴到 issue。数据库仅绑定 127.0.0.1:55487。切换独立副本前，先关闭应用并执行旧副本的 `-StopDb`。

## 本机备份与恢复

1. 进入「备份与恢复」，点「导出数据库备份」。支持另存为的浏览器会询问位置，其他浏览器使用下载目录。请选择未占用的本地文件名，避开同步目录。记下页面显示的内容摘要。
2. 选择自己保存的 .mlbk，点「校验备份」，核对时间、行数和 SHA-256。可直接取消。输入新名称，如 check_01，确认后在本机副本列表打开。主账本与各副本独立保存，打开副本后请核对顶栏标记。可用浏览器后退回主账本。重启后从主账本重新打开副本。一次运行最多打开 4 个副本。
3. 如果迁移到新电脑，先用同版程序创建空数据库，再在新电脑按第 2 步恢复。恢复目标是该 PostgreSQL 数据库中新建的 mlcopy_ 前缀 schema。当前角色需要 CREATE 权限。同名空间一律拒绝，失败事务回滚。没有自动替换主账本、删除副本或自动同步。

这是应用级 PostgreSQL 逻辑备份。v2 在一个 REPEATABLE READ 只读事务中读取当前账本 24 张业务表，包括证据引用、历史修订、LLM、通用时间序列与抽卡。恢复按内置结构建表，逐表比对完整行集合，重新设置自增序列。未知表会阻止导出。单份限制 64 MiB，文件首行是后续 UTF-8 JSON 的 SHA-256。文件未加密，校验和不验证作者，请仅恢复可信本机文件。不要上传或提交到 Git。它不含数据库登录配置、其他副本、外部截图文件、服务角色或数据库集群配置。需要集群级备份时请使用 PostgreSQL 官方工具。

**兼容范围**  本版可将公开版 MoonLedger/1 的 22 表备份恢复到新副本，核对原表后再建立通用序列基线。旧副本可在列表单独导出后重新恢复。旧程序不能读取 MoonLedger/2。试用请全新解压、使用独立数据库，不要复制旧配置或连接自用库。启动时会自动升级所连接的主账本，不能让旧程序继续写入升级后的库。私人扩展结构未经测试。

## 私人抽卡账本

从顶部「抽卡账本」手动记一抽，或点「导入 CSV → 填入模拟示例 → 预览校验 → 确认导入」。UTF-8 表头如下。

```csv
game,account,kind,pool,draw_id,drawn,item,hit
模拟·月岛,小号,角色,春日,001,2025-03-02,白花,0
模拟·月岛,小号,角色,春日,002,2025-03-02,月兔,1
```

每抽一行。v1 以游戏、账号别名、类型、具体池、固定抽卡编号共同识别，同键同内容跳过，不同内容整批拒绝。手填后再导入请沿用同一编号，跨期同名池请在池名中注明期次。每批最多 5000 抽，单个文件不超过 3.5 MB，出货按自己标记的 1 计数。四项筛选作用于全部汇总，明细只看最近 100 行。未验证历史完整性与保底规则，不推算歪或保底。不要输入登录信息。

浏览器回归仅在一次性模拟数据库运行。启动带模拟数据的首页后依次执行 `python Tests/demo_browser.py`、`python Tests/batch_browser.py`、`python Tests/local_browser.py`、`python Tests/series_browser.py`。后两项会保留测试副本以便核对。

## 用自己的资料

使用新的独立目录和空数据库。请先确认有权使用所导入的材料。数据文件、下载结果、截图、证据和备份都放在仓库外。不要复制其他项目的数据库配置。演示库与自用库分开。

```powershell
# 自用库每次启动都带 -Empty，跳过样例，不会清空现有记录
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\start.ps1 -Empty
```

### 月榜 CSV

1. 工作台选取 UTF-8 CSV，参考 [空模板](samples/template.csv) 和 [请求元数据](samples/batch.json)。替换样例的批次 ID、月份、来源、地区、平台、币种、统计方法、估算状态、期次及可选证据。每个批次提交完整月榜。
2. 游戏 ID 保持稳定。状态 `listed` 使用原币基本单位的十进制金额，明确零可写 0。未上榜 `unlisted` 和缺失 `missing` 金额留空。工作台保留原币；趋势页对已知口径的人民币金额以万元展示。
3. 点「导入当前月榜」，记录返回的 scopeId 和 revision。重复提交相同内容不重复计数。修订时沿用 batchKey、月份和口径，填写最新 expectedRevision 与 reason。按修订 ID 可回查。回到首页刷新并选择导入的名称与月份。
4. 程序调用可用 `POST /api/import`，请求体为上述 JSON 加上 CSV 文本字段 `csv`。相关查询包括 `/api/scopes`、`/api/history`、`/api/ranking`、`/api/trend`、`/api/company-month`。另有[通用时间序列示例](SERIES.md)。

### 批量导入、续传和冲突回查

在工作台点击「导入三个月虚构样例」可试跑整批请求。展开「批量导入或续传」查看样例数组。也可以将 1 至 120 份完整的单月请求组成 JSON 数组，发送到 `POST /api/import/batch`。每项仍需提供 `csv`，整个请求最多 4,000,000 字节。超限时按完整月榜拆分。

- 服务器按数组顺序逐份提交，每份月榜在一个事务中写入。成功响应的 `completed` 按原顺序返回回执。内容校验或版本冲突会停止处理并返回 400 或 409，`failedIndex` 从 0 开始。整个 JSON 无法解析时不会开始导入。
- 断线或中断后重发原数组即可。已提交的相同稿件返回 `changed=false`。若已经修订，重放完全相同的旧稿返回当时的回执，当前值保持不变。续传以完整月榜为单位，单份 CSV 内不做行级续传。
- 两个来源系列分口径展示。同口径同月的另一批次或不匹配的版本不会覆盖已采纳值。发生来稿冲突时，按响应的 `conflictId` 或修订历史的 `conflict_ids` 点击「核对两份来源」。`GET /api/import/conflicts/{id}` 保留冲突发生时的两份 CSV、来源链接及证据引用。图片本身仍由本地管理。
- 复核后沿用原批次，填写当前 `expectedRevision`、`reason` 及采纳的来源，提交完整修订稿。「查看修订前后值」对应 `GET /api/revisions/{id}/changes`，按游戏列出相邻版本的状态及原币基本单位金额变化。缺失值保持为空。回到首页刷新，选择游戏与月份查看新值。

### 年表快照

在仓库外准备与 [模拟 JSON](samples/models.json) 相同结构的本地文件。四个部分分别保存元数据、日精度发布、月精度节点和年度汇总。使用自己的来源说明、文件名和摘要，替换模拟链接为可信的 HTTPS 链接。厂商目录链接不代表逐项官方公告。按 ordinal 排列发布和节点，按年份升序排列年度数据。样例中使用保留域名 `.invalid` 演示无外链状态。

```powershell
# 在未载入模拟年表的独立库执行一次，然后用 -Empty 启动
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\start.ps1 -LlmFile 'C:\MyData\models.json'
```

年表按一份完整快照加载。相同内容可重放，完整回读不一致时事务回滚。当前没有合并多个快照或自动抓取功能。只读接口为 `GET /api/llm`。

## 开发与验证

已有独立 PostgreSQL 时，将环境变量 `LEDGER_DB` 设置为本机 Npgsql 连接串。账户需要在该库创建 schema 的权限。不要将连接串写进源码。下列命令适用于演示库。自用库启动时去掉 `-- --archive`，单独导入年表使用 `-- --llm-file <路径>`。

```sh
dotnet restore Tests --locked-mode
dotnet build Tests --no-restore
dotnet run --project Tests --no-build
dotnet run --project Api --no-build -- --archive
```

可选的浏览器回归需要 Python、Playwright 和 Chromium。请仅在全新的一次性演示库启动后，另开终端按顺序运行。测试会写入模拟记录并创建恢复副本。

```sh
python -m pip install playwright
python -m playwright install chromium
python Tests/demo_browser.py
python Tests/browser.py
python Tests/batch_browser.py
python Tests/local_browser.py
python Tests/series_browser.py
```

## 持续维护方向

现有功能支持按月手工追加、证据回查、修订留痕、趋势和年表检索。后续希望完善增量校验、快照版本管理和适用于更多指标的可复用图表。独立只读部署是可选的未来方向，需要另行设计访问控制和可公开的数据集。本仓库没有配置线上发布。

## 模型发布日期对照表

以下 91 行按 2027 年 1 月 2 日计算，发布当天为第 0 天。原有记录沿用 12 月 16 日年表的收录口径，日期可能指公布、预览或上线。新增记录采用厂商注明的首次公开发布日，并标注预览或受限开放情况。同日部分型号合并展示。此表仅供查阅，不会导入演示数据库。

| 模型 | 发布日期 | 截至 2027-01-02 已发布 |
| --- | --- | ---: |
| [Neo-Flash-Base](https://www.arcee.ai/blog/introducing-neo-flash-base-and-neo-lite-base)（Arcee AI 开放权重基座模型，426B） | 2027-01-01 | 1 天 |
| [Neo-Lite-Base](https://www.arcee.ai/blog/introducing-neo-flash-base-and-neo-lite-base)（Arcee AI 开放权重基座模型，206B） | 2027-01-01 | 1 天 |
| [Grok 5 Beta](https://spacexsi.com/news/grok-5)（申请制 Beta 预览，受限开放） | 2026-12-31 | 2 天 |
| [Agnes 3.1 Flash](https://huggingface.co/Agnes-AI/Agnes-3.1-Flash)（开放权重多模态模型） | 2026-12-31 | 2 天 |
| [Agnes 3.1 Pro](https://huggingface.co/Agnes-AI/Agnes-3.1-Pro)（开放权重多模态模型） | 2026-12-31 | 2 天 |
| [River-1-Base](https://river.ai/river-1-base)（开放权重基座模型，未经指令微调） | 2026-12-31 | 2 天 |
| [SkyCUA-27B](https://github.com/Accio-org/SkyCUA)（开放权重视觉语言电脑操作模型） | 2026-12-31 | 2 天 |
| [LLaDA3.0-Air-Preview](https://huggingface.co/inclusionAI/LLaDA3.0-Air-Preview)（开放权重预览） | 2026-12-30 | 3 天 |
| [Qwen-Audio-4-Live](https://docs.modelstudio.console.alibabacloud.com/zh/model-studio/newly-released-models?cb=3)（全双工语音对话模型，复杂任务委托后台模型） | 2026-12-30 | 3 天 |
| [Uni-Merge-Qwen3.5-9B-Embodied-9in1](https://huggingface.co/inclusionAI/Uni-Merge-Qwen3.5-9B-Embodied-9in1)（具身视觉语言融合模型） | 2026-12-30 | 3 天 |
| [Xing4.1-Flash](https://huggingface.co/XingChen-AGI/Xing4.1-Flash)（开放权重编程与智能体模型） | 2026-12-30 | 3 天 |
| [Marlin-4B](https://huggingface.co/SimeronAI/Marlin-4B) | 2026-12-29 | 4 天 |
| [Marlin-9B](https://huggingface.co/SimeronAI/Marlin-9B) | 2026-12-29 | 4 天 |
| [Marlin-4B-Dory](https://huggingface.co/SimeronAI/Marlin-4B-Dory) | 2026-12-29 | 4 天 |
| [sci-llm-jp-4-8b-thinking](https://llmc.nii.ac.jp/en/llm-jp/blog/sci-llm-jp-4-8b-thinking/)（科研推理模型） | 2026-12-28 | 5 天 |
| [DM1-Flash](https://github.com/dexmal/opendm)（具身视觉语言推理模型） | 2026-12-28 | 5 天 |
| [LLaDA3.0-Live](https://www.inclusion-ai.org/LLaDA-Research/blog/llada3-live/)（全双工中英对话模型，复杂任务委托外部智能体） | 2026-12-28 | 5 天 |
| [Nipux Blitz-1](https://www.nipux.com/blog/blitz-1)（扩散式语言模型） | 2026-12-28 | 5 天 |
| [Uni-Merge-Qwen4-35B-A3B-General-10in1](https://huggingface.co/inclusionAI/Uni-Merge-Qwen4-35B-A3B-General-10in1)（通用多模态融合模型） | 2026-12-27 | 6 天 |
| [AmphionLive-1.1-9B](https://github.com/AmphionTeam/AmphionLive)（在线演示预览） | 2026-12-26 | 7 天 |
| [Ling-3.3-flash](https://huggingface.co/inclusionAI/Ling-3.3-flash) | 2026-12-25 | 8 天 |
| [llm-jp-4.2-8b-thinking](https://llmc.nii.ac.jp/topics/llm-jp-4-2-8b/) | 2026-12-25 | 8 天 |
| [LLM-jp-Live-v1](https://www.nii.ac.jp/news/release/2026/1225-2.html)（全双工日语对话模型） | 2026-12-25 | 8 天 |
| [Hy4.1 flash](https://hunyuan.tencent.com/model/hy-model/update-log) | 2026-12-24 | 9 天 |
| [Loyal Puli 1.5](https://loyal.ai/puli1.5)（基于 Muse Glimmer 1.5 30B 的三值模型） | 2026-12-24 | 9 天 |
| [MiniCPM-o 5.5](https://github.com/OpenBMB/MiniCPM-o#news)（API 开放） | 2026-12-23 | 10 天 |
| [Gemini Helium for cyber](https://docs.cloud.google.com/gemini-enterprise-agent-platform/release-notes)（仅限 Fairwind 计划获批用户） | 2026-12-23 | 10 天 |
| [Laser Blue](https://laser.fortytwo.network/)（基于 DeepSeek V4.1 Flash 1214 的后训练模型） | 2026-12-23 | 10 天 |
| [Sage-NCP-Preview-9B-Instruct](https://huggingface.co/internlm/Sage-NCP-Preview-9B-Instruct/commits/main)（上海 AI 实验室开放权重预览，通用编程与对话） | 2026-12-23 | 10 天 |
| [Sage-NCP-Preview-9B-Agent](https://huggingface.co/internlm/Sage-NCP-Preview-9B-Agent/commits/main)（上海 AI 实验室开放权重预览，智能体） | 2026-12-23 | 10 天 |
| [Sage-NCP-Preview-9B-Blender](https://huggingface.co/internlm/Sage-NCP-Preview-9B-Blender/commits/main)（上海 AI 实验室开放权重预览，三维建模代码生成） | 2026-12-23 | 10 天 |
| [Agent-Venus-35BA3B](https://huggingface.co/inclusionAI/Agent-Venus-35BA3B/commits/main)（开放权重多模态智能体模型） | 2026-12-23 | 10 天 |
| [Agent-Venus-125BA6B](https://huggingface.co/inclusionAI/Agent-Venus-125BA6B/commits/main)（开放权重多模态智能体模型） | 2026-12-23 | 10 天 |
| [Nemotron-Labs Dory2.0 4B](https://research.nvidia.com/labs/nemotron/dory2.0/) | 2026-12-22 | 11 天 |
| [Sage-NCP-Preview-9B-Base](https://huggingface.co/internlm/Sage-NCP-Preview-9B-Base/commits/main)（上海 AI 实验室开放权重基座预览） | 2026-12-22 | 11 天 |
| [Claude Opus 5.6](https://www.anthropic.com/claude-opus-5-6-and-sonnet-5-6) | 2026-12-21 | 12 天 |
| [Claude Sonnet 5.6](https://www.anthropic.com/claude-opus-5-6-and-sonnet-5-6) | 2026-12-21 | 12 天 |
| [GPT-Ada](https://deploymentsafety.openai.com/gpt-ada)（仅限受邀企业预览） | 2026-12-21 | 12 天 |
| [GPT-6.2 Cyber](https://openai.com/index/introducing-gpt-6-2-cyber/)（仅限部分 Daybreak Red 客户） | 2026-12-21 | 12 天 |
| [SubQ Savant 1.5](https://subq.ai/subq-savant-1-5) | 2026-12-21 | 12 天 |
| [Kimi K3.2 Flash](https://www.kimi.com/code/docs/kimi-code/whats-new.html)（Kimi Code 首次上线） | 2026-12-21 | 12 天 |
| [FineRich-4B](https://huggingface.co/inclusionAI/finerich_4B)（富文本图像理解与视觉问答） | 2026-12-21 | 12 天 |
| [FineRich-8B](https://huggingface.co/inclusionAI/finerich_8B)（富文本图像理解与视觉问答） | 2026-12-21 | 12 天 |
| [FineRich-27B](https://huggingface.co/inclusionAI/finerich_27B)（富文本图像理解与视觉问答） | 2026-12-21 | 12 天 |
| [ZDTaichu5.1-4B](https://huggingface.co/TaichuAI/ZDTaichu5.1-4B/commits/main)（紫东太初开放权重具身视觉语言模型） | 2026-12-21 | 12 天 |
| [GPT-Live-1.2](https://openai.com/index/introducing-gpt-live-1-2/) | 2026-12-18 | 15 天 |
| [Gemini Helium](https://blog.google/innovation-and-ai/models-and-research/gemini-models/introducing-gemini-helium/) | 2026-12-18 | 15 天 |
| [Muse Glimmer 1.5](https://research.meta.ai/blog/muse-glimmer-1-5) | 2026-12-18 | 15 天 |
| [LongCat-2.6-Flash-Preview](https://longcat.chat/platform/docs/zh/ChangeLog.html)（公开预览） | 2026-12-18 | 15 天 |
| [INTELLECT-4](https://www.primeintellect.ai/blog/intellect-4) | 2026-12-18 | 15 天 |
| [Nemotron-Labs Cascade-3-30B-A3B](https://research.nvidia.com/labs/nemotron/nemotron-cascade-3/) | 2026-12-18 | 15 天 |
| [GPT-Live-1.2 Quip](https://deploymentsafety.openai.com/gpt-live-1-2)（Free/Go 语音对话模型，未开放 API） | 2026-12-18 | 15 天 |
| [Noetra-226B-A20B](https://www.noetra.co.jp/models/noetra-226b-a20b/)（仅向日本境内通过审核的法人和机构开放，非商业用途） | 2026-12-18 | 15 天 |
| [Noetra-110B](https://www.noetra.co.jp/models/noetra-110b/)（仅向日本境内通过审核的法人和机构开放，非商业用途） | 2026-12-18 | 15 天 |
| [Mistral 5 Nano](https://mistral.ai/news/mistral-5/)（公开预览） | 2026-12-17 | 16 天 |
| [Mistral 5 Flash](https://mistral.ai/news/mistral-5/)（公开预览） | 2026-12-17 | 16 天 |
| [Inkling Interaction](https://thinkingmachines.ai/news/inkling-interaction/)（美国地区预览，API 仅向部分合作伙伴开放） | 2026-12-17 | 16 天 |
| [Granite Switch 4.2 8B Preview](https://huggingface.co/ibm-granite/granite-switch-4.2-preview)（公开预览） | 2026-12-17 | 16 天 |
| [Relic-Y2K-20B-Chat](https://www.gr.inc/releases/relic)（知识截止于 1999 年末的研究模型） | 2026-12-17 | 16 天 |
| [Testo-3B](https://pleias.ai/blog/testo)（研究预览） | 2026-12-17 | 16 天 |
| [Muse Realtime Voice](https://research.meta.ai/blog/muse-realtime-voice)（实时语音对话模型，复杂任务委托文本模型） | 2026-12-17 | 16 天 |
| [Gemini Live 1](https://blog.google/innovation-and-ai/models-and-research/gemini-models/gemini-live-duplex-1/) | 2026-12-16 | 17 天 |
| [Gemini Live Duplex 1](https://blog.google/innovation-and-ai/models-and-research/gemini-models/gemini-live-duplex-1/)（通过 v1beta API 开放） | 2026-12-16 | 17 天 |
| [Gemini Titanium](https://blog.google/innovation-and-ai/models-and-research/gemini-models/gemini-titanium-frontier-cyber-defense/)（仅限获批合作伙伴） | 2026-12-16 | 17 天 |
| [edama-petit-0.1-31b-a3b](https://third-intelligence.com/ja/posts/edama-petit-0-1-31b-a3b-preview)（研究预览） | 2026-12-16 | 17 天 |
| [Perplexity Hydra 1 Flash](https://www.perplexity.ai/en-GB/hub/blog/hydra-multi-agent-rl-for-research)（研究智能体模型） | 2026-12-16 | 17 天 |
| [MolmoWeb 2 2B](https://allenai.org/blog/molmoweb2)（视觉网页智能体模型） | 2026-12-16 | 17 天 |
| [AmphionLive-VoiceControl-9B](https://github.com/AmphionTeam/AmphionLive)（语音交互与文本工具调用） | 2026-12-16 | 17 天 |
| [Fugu Max v2](https://sakana.ai/sakana-code-release/)（编程与智能体编排模型） | 2026-12-15 | 18 天 |
| [Doubao-Seed-2.2-turbo](https://ark.volcengine.com/region:cn-beijing/model/detail?name=doubao-seed-2-2-turbo) | 2026-12-15 | 18 天 |
| [Coze-2.2-turbo](https://console.volcengine.com/ark/region:cn-beijing/model/detail?name=coze-2-2-turbo) | 2026-12-15 | 18 天 |
| DeepSeek V4.1 Flash 1214 | 2026-12-14 | 19 天 |
| GPT-6.3 Astra | 2026-12-11 | 22 天 |
| MiniMax M4 | 2026-12-03 | 30 天 |
| GLM-5.4 | 2026-11-23 | 40 天 |
| Gemini 4 Neon | 2026-11-18 | 45 天 |
| GPT-6.2 Astra / Sol | 2026-11-17 | 46 天 |
| Qwen4-Max | 2026-11-16 | 47 天 |
| Gemini 4 Hydrogen | 2026-11-12 | 51 天 |
| Claude Fable 5.2 / Mythos 5.2 | 2026-11-09 | 54 天 |
| Gemini 4 Carbon | 2026-10-28 | 66 天 |
| GPT-6.1 Terra | 2026-10-26 | 68 天 |
| Kimi K3.1 Pro | 2026-10-23 | 71 天 |
| GPT-6.1 Sol | 2026-09-29 | 95 天 |
| Claude Sonnet 5.5 | 2026-09-28 | 96 天 |
| GPT-6 Sol / Luna | 2026-09-22 | 102 天 |
| Claude Opus 5.5 | 2026-09-22 | 102 天 |
| GPT-6 Astra | 2026-09-03 | 121 天 |
| Claude Fable 5.1 | 2026-09-01 | 123 天 |
| Claude Opus 5 | 2026-07-24 | 162 天 |
| Claude Fable 5 | 2026-06-09 | 207 天 |

要查看当前天数，请在导入自用快照后打开 [LLM 年表](http://127.0.0.1:5187/llm) 的「发布记录」。

## 许可与资料边界

自本次变更起，项目有权授权的原创源码、文档及模拟数据采用 [MIT + NO CLAUDE（MITNC-1.0）](LICENSE)。本许可不向 Anthropic 及第 2 条列出的相关方授予使用权。独立用户仍可按第 2(c) 条为自己的项目选择开发工具。

[变更前的版本](https://github.com/LaSapphire4483/moonledger/tree/5710b8cac614c6785258d5d3fff22b45cc11fca3)仍按[原 MIT 许可](LICENSE-MIT)提供，已授出的权利不受影响。

参阅[第三方组件说明](THIRD_PARTY.md)。发布软件不授予任何第三方榜单、卡池资料、模型目录、图片、商标或其他导入内容的使用和再分发权。
