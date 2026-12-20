# 测试与验证记录

## 1. 自动化测试（随仓库提供）

测试项目：`tests/ScrollDSD.Tests`（不依赖 xUnit 等外部包，直接 `dotnet run` 即可，失败时返回非零退出码）。

```powershell
dotnet run --project tests/ScrollDSD.Tests/ScrollDSD.Tests.csproj
```

当前共 21 组测试、550 个断言，全部通过：

| 测试组 | 覆盖内容 |
| --- | --- |
| DSD schema | 67 类支持类型、6 类索引必需字段 |
| Plugin: DemoQuest.esp | 合成 TES4 插件：2 个主文件、主文件覆盖归属、压缩记录、`XXXX` 长字段、GRUP 嵌套、全部 67 类中的代表性字段、GMST、INFO 响应索引、QUST CNAM/NNAM、PERK EPF2/EPFD（含空条目占位与倒序索引）、REGN 多 RDMP 提示、含汉字文本（不再自动跳过）、删除/不支持记录 |
| Plugin: light ESL | `.esl` Light 插件，`formID & 0xFFF`、`0x000800` 输出 |
| Plugin: localized | 本地化标记 + 真实布局的 `.STRINGS/.DLSTRINGS/.ILSTRINGS`，字段跨表查找与缺失 ID 跳过 |
| Dictionaries | TSV、SST v8、EET v3、EET XML、JSON、带引号/换行的 CSV、无 BOM GB18030、DSD 风格 JSON、SST pending 位跳过、无有效词条文件拒绝 |
| Dictionary folder scanner | 递归扫描多级子文件夹；按已知扩展名与 `EET_`/`SSU` 文件头识别无扩展名词典；忽略 README、二进制、空文件、`.hidden` 与 `node_modules` 目录；重复路径去重；显式文件始终尝试；缺失路径计数；扫描出的 4 个文件经 `DictionaryImporter` 全部导入成功（16+16+3+16=51 条词条） |
| Termbase | 导入、去重、冲突统计、完整/规范化查找、优先级调整、启用/停用、手动术语覆盖、删除手动术语回退、持久化、重复导入替换、标签内术语忽略；一键删除：同时清除全部词典来源、词条与手动术语，精确查询与术语提示清空，删除状态持久化为空，删除后可重新导入词典 |
| Glossary heuristics | 专有名词识别、句子/标点/停用词/标记拒绝；普通词降噪：在词典例句中以小写形式高频出现的单词（如 `Fury`）即使作为单词条也不作为强制术语提示，但完整匹配仍可用；`Whiterun` 等始终大写的专有名词在单词和复合短语中仍获得术语提示；较长手动术语优先于其组成单词；手动添加的单词术语不受降噪过滤影响 |
| Mod context loader & prompt integration | TES4 SNAM + README/Markdown/HTML/GB18030 说明文件/FOMOD info.xml 自动读取；HTML 标签、脚本、样式清理；5000 字上限与截断；无内容返回空；提示词中模组背景位于术语表之后、待翻译 JSON 之前，系统提示说明“只作语境、不要翻译或复述”；OpenAI 兼容管线验证每个模型请求都携带背景且背景不进入导出 JSON |
| Nexus page API | URL 解析（标准/无协议/`/games/`/简写、非法链接拒绝）；BBCode 与混入的 HTML（`<br />`/`<p>`）清洗；读取 GET 路径、apikey 请求头、字段解析；写回 PATCH 路径与请求体（未填 summary 时不发送、填写时发送）；无 API Key 拒绝写回且不发请求；空 summary/空请求校验；401/403/404/451/429 错误映射 |
| Checks & parser | 中文/标签/占位符/换行/段落/尾随空行规则、别名-only 跳过、响应解析（代码围栏、`<think>`、对象映射、字符串数组、首尾说明文字、无效输出）；日文假名+汉字、纯假名、汉字+假名、纯汉字、韩文均判定需要翻译且不被分类为跳过；日文→简体中文译文通过校验，原样返回日文被拒绝 |
| DSD validator | 正常 JSON、BOM、根类型、空数组、非法类型、缺/多 index、GMST editor_id、空译文、FormID 格式、重复键、完整性缺失、译文不一致、未知属性 |
| Pipeline: Ollama | 模拟 Ollama HTTP：提取→词典→模型→校验→导出目录/ZIP/meta.ini/README；校验 ZIP 与磁盘一致、MO2 直接安装与覆盖保护、人工修订后重新导出、模型列表与连接测试 |
| Pipeline: OpenAI | OpenAI 兼容 `/v1/chat/completions`、Light 插件导出路径 |
| Pipeline: failure/resume | 模型输出垃圾时阻止导出、保留失败状态；切换为正常输出后复用同一批对象续跑成功；关闭自动导出时只校验不写文件 |
| Pipeline: missing id | 批响应漏掉一个 id 时通过单条重试恢复，不产生缺失 |
| Pipeline: connection | 连接被拒绝时给出含服务地址的中文错误、不导出、不泄漏 `System.Func` 等实现细节 |
| MCM/Interface translations | 发现插件同目录（及 `Data` 上一级）的 `Interface/Translations/<插件>_English.txt`；UTF-16 LE BOM / CRLF / 空行 / 非条目行 / 值内制表符解析；写回保持编码、BOM、换行与原始行并检测篡改；`{}` 空占位符与单行约束；内部标识符归为无需翻译；MCM `MCM TXT` 条目并入管线（词典命中、术语提示、模型翻译、冲突术语提示时去掉术语提示兜底重试）；导出 ZIP/文件夹包含 `Interface/Translations` 文件且 DSD JSON 不含 MCM 文本；仅 MCM 的导出；MCM 未完成阻止导出；MO2 安装包含 MCM 文件 |
| Translation memory | `ResponseParser` 解析 wrapper 中的可选 `terms`（数组与对象映射均可）；记忆记录、同译文确认、冲突自动候选不覆盖、按当前批原文检索（拉丁词整词边界、日文/汉字子串）、无关记忆不注入；手动修订更新译名并标记 `manual`；持久化重载与清空；系统提示要求 `terms` 并说明【已确定译名】优先级；两批管线测试：第一批记住 `Star Fury => 星怒`，第二批提示词注入【已确定译名】；`Fury` 普通词与未在原文/译文出现的伪术语不记录；重新打开记忆文件后新任务的第一个批次即注入已持久化记忆；提示词中记忆段位于【待翻译文本】之前 |
| MCM terminology anchors | 按 MCM key 后缀生成页面标题 / 分组标题 / 选项短标签 / 悬停帮助 / 状态值 / 按键说明 / 补丁名提示并写入 item 的 `hint` 字段（DSD 条目不带 hint）；短标签与名称字段先行翻译形成术语锚点，重复英文标签（Timed Block）自动统一；MCM 短标签自动记入术语记忆（含普通词如 Storm，Kind=`mcm-label`）；帮助文本按 MCM 键前缀分桶并整批翻译，批次中注入已确定标签译名；锚点阶段与后续阶段有进度提示；`DMCO`/`CGO/DWB`/`TrueHUD`/`TrueHUD API` 等 Mod 名/缩写归为无需翻译，`BattleAxe/Warhammer`、`Timed Block`、`Elden Counter` 仍正常翻译 |

### 测试夹具

`samples/` 由 `python tools/make_samples.py` 生成，全部为合成数据，不含游戏文本或第三方译文：

- `DemoQuest.esp`（39 个提取字段，20 条记录）
- `LightSample.esl`（4 个字段）
- `LocalizedSample/LocalizedSample.esp` + `Strings/*`（5 个字段）
- `dictionaries/WithLight_demo.{tsv,sst,eet,xml}`（16 个演示词条）与 `Extra_demo.{tsv,json}`（3 个词条，含冲突）

## 2. 真实数据验证（开发期人工验证，不随仓库分发第三方文件）

在不复制、不修改原文件的前提下，开发期还使用本机已有的真实插件、字符串表与公开测试语料中的真实词典做了只读验证：

| 数据 | 结果 |
| --- | --- |
| 真实和光 EET 词典（ESP-ESM Translator v3 BDD，92,157 条记录） | 解析 179 ms；去重后 74,513 条有效术语；被跳过的 17,644 条中 17,632 条为同原文重复（首条生效）、12 条为纯标点/别名占位条目 |
| 真实 xTranslator SST（v7 / v8，含 1.8 MB 文件） | 抽测的多个 v7/v8 文件均正常解析；布局与中文 UTF-16 文本提取正确 |
| 真实大型插件：USSEP 4.4.0 英文插件（59,980 条记录） | 提取 19,217 个 DSD 字段；0 条解析警告；约 0.27 s |
| 真实 ESP：Skyrim Unbound.esp（1,503 条记录） | 提取 896 个字段；与 74,513 条真实和光词典匹配：词典 730、模型 163、无需翻译 3；导出 896 条 |
| 真实带 Light 标记的 ESP：SkyUI_SE.esp | 正确识别为 Light，7 条 `QUST FULL` |
| 真实本地化 ESM：ccafdsse001-dwesanctuary.esm（4,042 条记录）+ 真实 `STRINGS/DLSTRINGS/ILSTRINGS` | 12 个 DSD 字段全部通过字符串表解析 |
| 真实和光汉化版 USSEP 插件（22 MB） | 与英文原版相同：59,980 条记录 / 19,217 个字段 |
| 真实 USSEP + 真实 EET 词典 + 模拟模型端到端（无界面） | 19,217 条全部完成，0 失败；25 条需复核警告全部来自词典译文自身的标签/偏短差异；提取+翻译+校验约 2.6 s（不含真实模型耗时） |
| 真实 Nexus Mod 页面（`skyrimspecialedition/mods/139134`，和光汉化发布页，公开读取） | 应用通过系统代理调用官方 `GET /v3/games/skyrimspecialedition/mods/139134` 成功：页面描述 11,329 字符 BBCode，清理后纯文本约 9 千字，`<br />` 等 HTML 混排被正确清理；未填写任何 API Key |
| 真实 Skyrim Unbound Reborn 的 MCM 翻译文件（`interface/translations/Skyrim Unbound_English.txt`） | 523 个换行、436 个 `$KEY<TAB>文本` 条目，UTF-16 LE BOM + CRLF；识别并提取 436 条 `MCM TXT`；与本机术语库（74,584 条术语）匹配：词典命中 118 条（如 `Main → 主菜单`、`OK → 确定`）、待模型翻译 318 条、无需翻译 0 条 |
| 真实 Skyrim Unbound Reborn + 真实 Qwen3.5-9B（exllamav3 3.50bpw，RTX 3070 8GB）全量运行 | DSD 896 条 + MCM 436 条 = 1,332 条：词典 848（DSD 730 + MCM 118）、模型 479（DSD 161 + MCM 318）、无需翻译 5；187 秒全部完成，0 失败、0 待处理、1 条非阻断警告（DSD 对话原文 `<bribecost>` 被模型写成 `<BribeCost>`）。生成 ZIP 同时包含 896 条 DSD JSON 与 436 条 MCM 文件；导出 MCM 文件复验：524 行、全部键名一致、436 条全部含中文译文、0 处 `{}` / `\n` 占位符数量差异、UTF-16 LE BOM 与 CRLF 保持、ZIP 内文件与磁盘逐字节一致 |
| 真实 MCM 含 `\n` 文本专项复测（25 条） | 修复提示词并加入换行规范化后，25/25 全部通过，0 错误、0 警告；例：`PreviewModeMessage` 的 `Starting location:\n{}\n({}, {})\n\nClose the MCM?` → `起始地点：\n{}\n({}, {})\n\n关闭 MCM？`（字面量 `\n` 与 `{}` 完整保留） |
| 真实 StarFury.esp（46 条 DSD 字段，含 1053 字 Nexus 模组背景） | 原译文把 `Star Fury` 译成“愤怒术”、`Star Fury FX` 却译成“星怒特效”。加入手动术语 `Star Fury → 星怒`、`StarFury → 星怒` 并启用普通词降噪后重译：5 条词典命中（含 2 条手动术语完整匹配）、39 条模型翻译、2 条无需翻译；9.7 秒完成，0 失败 0 警告。StarFury 相关译文统一为：`星怒`（WEAP ×2）、`星怒攻击特效`、`星怒特效`、`星怒能力`、`星怒免疫`（PERK），结果 JSON 中不再出现“愤怒术” |
| 真实 Qwen3.5-9B 跨批次术语记忆联调（合成 4 条 / 2 批，临时记忆文件） | 模型按新格式返回 `{"translations":[...],"terms":[{"source":"Star Fury","target":"星怒"}]}`，译文与 `terms` 均解析成功；两批管线 4 条全部通过（`Star Fury → 星怒`、`Meteor → 流星`、`Star Fury FX → 星怒特效`、`Star Fury Ability → 星怒能力`），记忆表记录 `Star Fury → 星怒`、`Meteor → 流星`、`Star Fury Ability → 星怒能力`；`Fury` 等普通词未被记录 |
| 真实 Valhalla Combat（`ValhallaCombat.esp` 6 个 DSD 字段 + 170 条 MCM 文本，真实 Qwen3.5-9B，5000 字 Nexus 模组背景，v1.5 新流程） | 6 条词典命中、6 条无需翻译（DMCO/CGO/TrueHUD/TrueHUD API 等保留原名）、164 条模型翻译；22 批（前 12 批短标签/名称锚点，后 10 批按页面分组的帮助与说明），64.2 秒完成，0 失败、0 警告；建立 87 条本 Mod 术语记忆。`Timed Block` 全部统一为“时机格挡”，`Parry → 弹反`，`Guard counter → 格挡反击`，`actor → 角色`（不再出现“演员”），`TrueHUD` 保留原名，`Heavy attack miss cost` 修正为“重击未命中消耗”，`Tackle → 冲撞`，`Elden Counter` 统一为“艾尔登反击格挡（Elden Counter）”。仍有个别模型随机性导致的标签问题：`Enable Timed Projectile Block` 被译成“启用时机格挡弹射”、`Long Dodge Stamina Cost` 成“闪避耐力消耗详情”、`Time Window` 成“时机窗口”、`Light Attack` 在该次运行统一成“普通攻击”而非“轻攻击”、`Dual Wield` 译成“双手持盾/双手持武器”；另发现 `BattleAxe/Warhammer` 因品牌名正则把 `/` 当词内字符而被误判为无需翻译，已修复并补充测试 |

上述验证发现并修复的真实世界问题：

1. 词典中类似 `Letters`、`Target` 的普通词可能出现在 `<img src='...Letters...'>`、`<Alias=Target>` 标签内部，若作为术语提示会导致模型（或模拟模型）改写标签。现已在专有名词扫描阶段忽略所有标签/占位符区间，并补充了对应测试。
2. 原文末尾的空白行（如 `...</font>\r\n\r\n`）曾被误判为“模型丢失段落空行”。结构校验现已先对原文与译文做首尾修剪，再做换行/空行判断。
3. 失败条目的具体原因（缺少 id、标签不一致等）曾被统一覆盖成“尚未完成翻译”；现在保留翻译服务给出的具体错误，便于在详情面板中定位。
4. Nexus 页面描述经常在 BBCode 中混入 `<br />`、`<p>` 等 HTML；现在 `BBCodeToPlainText` 会同时清理 BBCode 与 HTML 标签，避免背景和预览里出现大量 `<br />`。
5. MCM 文件里的换行是字面量 `\n`（反斜杠 + n），模型曾把 10 条 MCM 长说明输出成实际换行，导致单行校验与 `\n` 占位符校验失败。现已强化提示词中的 MCM 格式说明与 `MCM TXT` 类型提示，并在 `TranslationChecks.NormalizeMcmOutput` 中把实际换行还原为字面量 `\n`（仅当做出的单行译文完整通过校验时采用）。
6. 短标签 `Homeless Shelter` 被启发式术语提示 `Shelter => 遮蔽物` 干扰，模型多次原样返回英文而失败。现在单条重试仍因“与原文相同/无中文”失败时，会自动去掉术语提示再试一次，并在来源详情标注「术语提示未生效，已不带术语提示重试」；真实复测得到“无家可归者收容所”。
7. 内部记录名（如 DIAL FULL `CWSharedInfoStack`）被模型拒绝翻译，阻塞整批导出。现在无空格的多驼峰/下划线风格内部标识符归为“无需翻译”原样保留；真实 Skyrim Unbound 中 2 条此类 DSD 文本（`CWSharedInfoStack`、`DialogueRiftenGoodbyes`）自动跳过。
8. StarFury 的武器原文是带空格的 `Star Fury`，术语库里没有该词条，但 `FindGlossary` 把它拆成 `Star` + `Fury` 并命中词典词条 `Fury → 愤怒术`（天际幻术系法术）。系统提示要求“术语表必须原样采用”且“术语表优先于模组背景”，于是有两个 WEAP 条目和 PERK 被译成“愤怒术 / 愤怒术免疫”，而较长短语 `Star Fury FX`、`Star Fury Ability` 又被模型自行忽略提示译成“星怒特效 / 星怒能力”，同一次运行里出现“星怒”和“愤怒术”并存；开不开 Nexus 背景都一样，因为背景无法推翻术语表。修复：
   - 术语提示改为基于词典例句的大小写统计降噪：普通词 `fury` 小写出现 37/62、`shelter` 31/31、`fall` 184/221、`attack` 343/429、`guard` 315/430，均不再作为强制术语提示；专有名词 `Whiterun` 1/543、`Skyrim` 0/1347、`Dragonborn` 1/416、`Balgruuf` 0/53 仍保留提示；手动术语不受过滤影响。这样即使不添加手动术语，`Star Fury` 也不会再收到 `Fury → 愤怒术` 的错误提示（同时 `Fall Damage Immunity` 不再收到 `Fall → 秋天` 的提示）。
   - 在用户术语库添加 `Star Fury → 星怒` 与 `StarFury → 星怒` 两条手动术语，StarFury 的完整匹配与复合短语均由“星怒”提示覆盖；重译 46 条后名称完全统一。
9. 原“已是中文”检测用 `TextUtil.HasCjk` 判断，凡含汉字的文本（例如日文句子、日文汉字词）都会被直接标成“已是中文”跳过，根本不进入词典匹配与模型翻译；`NeedsTranslation` 还要求占位符外存在拉丁字母，导致纯假名/汉字日文同样被当成“无需翻译”。现已彻底删除“已是中文”检测与 `TranslationSource.AlreadyChinese` 状态：
   - `NeedsTranslation` 改为检查占位符外是否存在任意 Unicode 字母（`\p{L}`，覆盖英文、日文假名/汉字、纯汉字、韩文等）；仅纯数字、纯符号、仅占位符或内部标识符归为“无需翻译”。
   - 提示词改为明确要求把日文（即使含汉字）翻译为简体中文、不得输出假名或英文。
   - 测试：DemoQuest 的“龙裔之花”与 MCM 的“已经是中文”不再被跳过，而是进入模型流程；新增日文/汉字/韩文判定与校验断言。
10. 用户反馈提示词给模型的限制过多，本意是让模型先知道自己在翻译什么。现已把系统提示从 12 条硬性规则精简为“先阅读当前插件、Mod 背景、字段类型与术语语境，再自然翻译”的简短说明，只保留程序解析必需的输出格式、id 对应、标签/占位符、MCM 单行与字面 `\n`、简体中文等要求：
    - 【术语表（必须采用）】改为【术语参考（优先保持一致）】，与语境明显不符时允许模型按更自然的方式处理；词典/手动术语的完整匹配仍然直接采用，不经过模型。
    - MCM 格式要求合并进 `MCM TXT` 的字段类型提示，不再单独重复一段规则。
    - 用户提示词把【当前插件】【Mod 背景】【字段类型提示】放在最前，随后是【术语参考】与【已确定译名（前文已采用，尽量保持一致）】，最后才是【待翻译文本】；【已确定译名】也由“必须沿用、冲突时以术语表为准”改为“前文已采用，尽量保持一致”。
    - `terms` 字段改为可选（模型愿意时返回专有名词清单，没有就返回 `[]`），跨批次记忆仍会从 FULL/SHRT 名称字段自动收集。
    - 真实 Qwen3.5-9B 复测：新提示词下正常返回 `{"translations":[...],"terms":[]}` 或带 `terms` 的 JSON，4 条两批管线通过；术语库与跨批次记忆优先级保持不变。
11. 对比 Valhalla Combat 的 v1.2 与 v1.4 汉化包后，进一步实施四项 MCM 术语一致性优化：
    - **短标签先行（术语锚点）**：翻译前先把 MCM 的页面标题、分组标题、选项/开关短标签、补丁名与 DSD 名称字段挑出作为第一批翻译，结果记入本 Mod 术语记忆；之后再翻译帮助和长说明。相同英文标签（如 `Timed Block`）自动采用同一译文。
    - **MCM 短标签自动记忆**：不再依赖模型主动返回 `terms`，MCM 页面/分组/选项短标签自动以 `mcm-label` 记入记忆（允许 `Parry`、`Storm` 这类普通词作为 UI 术语锚点），后续批次按当前原文匹配注入【已确定译名】。
    - **按 key 后缀的字段角色提示**：每条 MCM 条目附带 `hint` 字段（页面标题 / 分组标题 / 选项短标签 / 悬停帮助 / 状态值 / 补丁名 / 按键说明），帮助模型区分短标签与完整说明，并提醒保留 TrueHUD、CGO、DMCO 等 Mod 名/缩写。
    - **MCM 按页面/键前缀分组批次**：剩余的 MCM 条目按 `$前缀_页面` 分桶（如 `Val_TimedBlocking`、`Val_Stun`、`Val_EC`）后连续分批，同页的帮助文本一起翻译；DSD 条目保持原记录顺序。
    - 真实 Valhalla Combat 重译结果见第 2 节表格；仍存在的个别标签错误主要来自模型单次生成随机性，后续可继续用内置/自定义术语参考与一致性复查优化。

## 3. 界面端到端验证（开发期）

通过 Windows UI Automation 对真实窗口进行了以下操作验证：

- 首次启动 / 自动载入上次插件 / 选择真实插件（`Skyrim Unbound.esp`、USSEP）
- 通过文件对话框导入真实的 28 MB EET 和样例 EET 词典，界面保持响应，术语库统计与表格正确刷新
- 通过真实的 Windows 文件夹选择对话框（多选文件夹）导入含子目录的测试文件夹：递归导入了根目录 `.sst`、子目录 `.json` 与 `.xml` 三个词典，忽略 `README.md` 与 `cover.bin` 并提示「忽略 2 个非词典文件」，术语库来源与统计即时更新
- 拖拽：窗口使用 `PreviewDragOver` / `PreviewDrop` / `PreviewDragLeave` 统一接管文件拖放并显示提示浮层；文件夹扫描、去重、导入共享管线已由单元测试与真实文件夹选择自动化验证（受测试机全屏游戏影响，未进行真实鼠标 OLE 拖拽手势的自动化模拟）
- 术语库：手动新增术语、来源优先级上移/下移、冲突统计、表格检索
- 设置页：刷新模型列表、测试连接（Ollama 模拟服务）
- 工作台：开始汉化、运行中取消、断点继续、失败后（模拟服务未启动）显示原因并继续重试
- 结果筛选与搜索、条目详情、人工修订并保存、重新校验导出、安装到 MO2 目录
- 模组背景弹窗：自动读取 SNAM、手动编辑并保存（写入 `mod_contexts.json`）、重启/重选插件后恢复、通过模拟模型日志确认每个请求都包含背景且位于术语表之后、待翻译 JSON 之前
- Nexus 页面：通过真实公开页面验证读取（使用系统代理）、通过本地模拟 Nexus API 验证“读取 → 用作当前插件模组背景 → 在工作台/模组背景弹窗中恢复”和“修改描述与 summary → 确认框 → PATCH 写回 204 → 模拟服务状态文件收到中文描述与 summary → 界面显示成功时间”
- 最大化窗口、DPI 缩放 125% 下的布局

### MCM / Interface 菜单汉化端到端验证（v1.1.0）

- 选择真实 Mod 文件夹中的 `E:\MO2\mods\Skyrim Unbound Reborn\Skyrim Unbound.esp`：插件卡片立即显示蓝色 `MCM 436` 徽标，路径下方显示 `MCM 436 条`，状态栏提示“已选择插件，发现 MCM 翻译文件 Skyrim Unbound_English.txt（436 条），等待开始”。（如果选择下载目录里的插件副本，因同目录没有 `Interface/Translations` 不会显示 MCM 徽标。）
- 用真实 Qwen3.5-9B（exllamav3）在界面点击「开始汉化」完整运行：62 批，约 189.5 秒完成并自动导出，摘要显示 `1332 条（DSD 896 · MCM 436）· 词典 848 · 模型 479 · 无需翻译 5 · 需复核 1`；步骤条显示“896 个 DSD 字段 · MCM 436 条”与“DSD 896 条 + MCM 436 条 · 校验通过 · 已导出”；筛选“需复核 / 失败”为 1（仅 `<bribecost>` 大小写差异）。
- 在译文搜索框输入 `PreviewModeMessage` 并选中 `MCM TXT` 行：详情面板显示 `MCM TXT`、`line 35`、`KEY $SU_PreviewModeMessage{}{}{}`、`Interface/Translations/Skyrim Unbound_English.txt`，原文与译文完整展示 `\n` 与 `{}` 占位符；人工修订对 MCM 条目同样生效。
- 点击「安装到 MO2」→ 在“MO2 中已存在同名 Mod，是否覆盖？”确认框选择“是”：提示条更新为“已安装到 MO2：E:\MO2\mods\DSD_CHS_Skyrim Unbound”。核对安装目录与导出目录的 4 个文件哈希完全一致；安装目录新增 `Interface\Translations\Skyrim Unbound_English.txt`（26,988 字节、UTF-16 LE BOM、CRLF、524 行、436 条译文均含中文、占位符数量 0 差异），`meta.ini` 记录 `mcm_entries=436` 与 `mcm_file=Interface/Translations/Skyrim Unbound_English.txt`。
- 截图：`docs/screenshots/mcm.png`（工作台显示 MCM 徽标、汇总、MCM 行与详情面板）。

### 一键删除术语库端到端验证（v1.2.0）

- 在术语库页右上角出现红色「一键删除术语库」按钮（术语库非空时可用，空库或导入/汉化期间自动禁用）；设置页底部同样提供「删除术语库」按钮。
- 在真实 7.75 MB 术语库（80 个词典来源）上点击「一键删除术语库」：弹出确认框“确定一键删除已有术语库吗？将删除全部已导入的词典来源、词条与手动术语，且无法恢复。（不会删除已导出的汉化 Mod、模组背景与程序设置。）”；选择「是」后界面立即刷新为词典来源 0、有效术语 0、冲突 0、状态“等待导入和光词典”、侧边栏“未导入”、术语表“共 0 条”，“一键删除术语库”按钮变为禁用，磁盘上的术语库文件重置为空（54 字节）。测试用备份术语库，验证后已恢复原始术语库文件。

## 4. 模拟本地模型服务

用于无真实模型时演示/测试完整流程：

```powershell
# 终端 A：启动模拟服务（Ollama 原生接口 + OpenAI 兼容接口）
python tools/mock_llm_server.py --port 11439
# 可选：--delay 2.5 模拟慢模型，用于测试“取消 / 继续翻译”

# 终端 B：写入演示设置与术语库（会覆盖 %LOCALAPPDATA%\DragonScrollDSD 下的设置与术语库）
dotnet run --project tests/ScrollDSD.Tests/ScrollDSD.Tests.csproj -- seed-ui

# 启动调试版
dotnet run --project src/ScrollDSD.App/ScrollDSD.App.csproj
```

`seed-ui` 会把模型地址设为 `http://127.0.0.1:11439`、模型设为 `mock-qwen2.5:7b`，并自动选中 `samples/DemoQuest.esp`。模拟服务只用于验证流程：它会把术语表中的词替换到译文并加上 `【模拟译文】` 前缀，**不代表真实翻译质量**。`--log-file <path>` 可把每个请求的 system/user 提示词写入 JSONL，用于检查模组背景是否随请求发送。

### 模拟 Nexus API（离线验证读 / 写）

```powershell
# 启动本地模拟 Nexus API（GET 页面、PATCH 写回；apikey=forbidden-key 用于模拟 403）
python tools/mock_nexus_server.py --port 18089 --state "$env:TEMP\mock_nexus_state.json"

# 让应用把 API 根地址指向模拟服务（仅测试用；不设置时使用 https://api.nexusmods.com/v3）
$env:DRAGONSCROLL_NEXUS_API_BASE = "http://127.0.0.1:18089/v3"
dotnet run --project src/ScrollDSD.App/ScrollDSD.App.csproj
```

在「模型与输出 → Nexus Mods」填任意非空 Key（例如 `test-key`）并保存，然后在「Nexus 页面」输入 `https://www.nexusmods.com/skyrimspecialedition/mods/139134` 即可离线测试读取、用作模组背景和写回。模拟服务的写回结果保存在 `--state` 指定的 JSON 文件中，可直接检查 `description` 与 `summary`。真实写回需要有效个人 API Key 且账号为对应 Mod 团队成员，开发期未对真实 Nexus 页面执行写入测试。

## 5. 诊断辅助命令

`ScrollDSD.Tests.exe` 还提供开发辅助模式（不影响正常测试）：

```powershell
# 打印提取结果
tests\ScrollDSD.Tests\bin\Debug\net8.0\ScrollDSD.Tests.exe dump samples\DemoQuest.esp
# 打印插件提取摘要
tests\ScrollDSD.Tests\bin\Debug\net8.0\ScrollDSD.Tests.exe probe path\to\plugin.esp
# 验证词典解析结果摘要
tests\ScrollDSD.Tests\bin\Debug\net8.0\ScrollDSD.Tests.exe probe-dict path\to\dictionary.eet
```
