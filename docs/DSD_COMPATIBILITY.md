# DSD 1.5 兼容性说明

本文档记录龙语译坊在提取、生成和校验 DSD JSON 时遵循的具体规则。依据是 Dynamic String Distributor 1.5 的公开文档、`Shared.cpp` / `Manager.cpp` / `StrHelper.cpp` 中实际解析的类型与运行时行为，以及 xEdit 导出脚本 `DSD - Export plugins.pas` 的字段选择。

## 1. 输出的 JSON 结构

每个条目只包含 DSD 实际使用的属性，不写入已废弃的 `original`（DSD 1.4.0 起仅用于旧版 `QUST CNAM` 回退）或任何自定义字段：

```json
[
  {
    "form_id": "0x000800|DemoQuest.esp",
    "editor_id": "DeathBell01",
    "type": "FLOR FULL",
    "string": "死亡丧钟"
  },
  {
    "form_id": "0x000808|DemoQuest.esp",
    "editor_id": "TestInfo",
    "type": "INFO NAM1",
    "index": 1,
    "string": "你听说过龙裔吗？"
  }
]
```

- 文件编码：UTF-8，**无 BOM**（DSD 使用的 glaze JSON 解析器不适合带 BOM 的文件）。
- 格式：RFC 8259 的 JSON 数组；中文直接写入，不转成 `\uXXXX`；换行、引号、反斜杠、控制字符由 `System.Text.Json` 正确转义。
- 属性说明：
  - `form_id`（必填）：`0x` + 6 位十六进制本地 FormID + `|` + 归属插件文件名。
  - `type`（必填）：`记录签名 + 空格 + 字段`，见下方支持列表。
  - `string`（必填）：译文，不允许为空。
  - `editor_id`（可选）：非空时写入；`GMST DATA` 必须提供。
  - `index`（按类型）：索引必需的类型必须写入非负整数；其余类型一律不写。DSD 在加载时会丢弃非索引类型的 `index`。
- 不写入 `conditions`：本工具生成无条件的全局替换，避免不同存档状态下文本不一致。
- 「模组背景」（自动读取的 TES4 SNAM / README 或从 Nexus 页面读取的简介）只作为本地模型的语境提示，不属于 DSD JSON，不会被翻译、复述或写入导出文件。

## 2. 支持的 DSD 类型（67 类）

### 2.1 FULL（40 类）

`ACTI FULL`、`ALCH FULL`、`AMMO FULL`、`APPA FULL`、`ARMO FULL`、`AVIF FULL`、`BOOK FULL`、`CELL FULL`、`CLAS FULL`、`CONT FULL`、`DIAL FULL`、`DOOR FULL`、`ENCH FULL`、`EXPL FULL`、`FLOR FULL`、`FURN FULL`、`HAZD FULL`、`INGR FULL`、`KEYM FULL`、`LCTN FULL`、`LIGH FULL`、`MESG FULL`、`MGEF FULL`、`MISC FULL`、`NPC_ FULL`、`PERK FULL`、`PROJ FULL`、`QUST FULL`、`RACE FULL`、`REFR FULL`、`SCRL FULL`、`SHOU FULL`、`SLGM FULL`、`SPEL FULL`、`TACT FULL`、`TREE FULL`、`WATR FULL`、`WEAP FULL`、`WOOP FULL`、`WRLD FULL`。

说明：文档中 `XXXX FULL` 写作“任意记录的全名”，但 DSD 1.5 的 `getTranslationType` 只接受以上 40 种签名；例如 `KYWD FULL`、`TES4 FULL` 会被 DSD 忽略，因此本工具不会导出。`REFR FULL` 只在地图标记存在时导出；`DIAL FULL` 走运行时对话主题替换。

### 2.2 DESC（12 类）

`AMMO DESC`、`ARMO DESC`、`AVIF DESC`、`BOOK DESC`、`LSCR DESC`、`MESG DESC`、`PERK DESC`、`RACE DESC`、`SCRL DESC`、`SHOU DESC`、`SPEL DESC`、`WEAP DESC`。

### 2.3 特殊字段（15 类）

| 类型 | 索引 | 提取规则 |
| --- | --- | --- |
| `GMST DATA` | 无 | 仅 `s` 开头的字符串游戏设置；要求非空 `editor_id`。数值/布尔 GMST 跳过。 |
| `NPC_ SHRT` | 无 | NPC 短名称。 |
| `WOOP TNAM` | 无 | 龙吼之声翻译。 |
| `MGEF DNAM` | 无 | 魔法效果描述。 |
| `REGN RDMP` | 无 | 区域地图名称。**每个 REGN 只导出一个替换值（取第一个非空 RDMP）并给出提示**：DSD 的 `setRegionDataStrings` 会同时覆盖该区域所有地图数据，且不保留索引；导出多个不会产生更精细的映射。 |
| `ACTI RNAM`、`FLOR RNAM` | 无 | 交互提示文本。 |
| `BOOK CNAM` | 无 | 书籍自定义标题。 |
| `INFO RNAM` | 无 | 对话提示；可能在响应块之前或之后出现，提取时不会因它提前停止。 |
| `INFO NAM1` | 必须 | 索引为 `TRDT` 子记录偏移 12 的 response number（uint8）。 |
| `MESG ITXT` | 必须 | 菜单按钮顺序，从 0 开始；空文本按钮不导出但**仍占一个索引**。 |
| `PERK EPF2` | 必须 | 仅 `EPFT == 4`（Entry Point）的激活选项文本；索引取紧随其后的 `EPF3` 偏移 2 的 uint16 片段索引。 |
| `PERK EPFD` | 必须 | 仅 `EPFT == 7`（Text）的文本条目；**按 DSD 运行时逻辑倒序计数**：`index 0` 是记录中最后一个 EPFD 文本条目。空文本条目同样占索引，但不导出。注意：xEdit 导出脚本按正序计数，与 DSD 的 `setEntryPointStrings`（从 `perkEntries` 末尾向前遍历）不一致；本工具以 DSD 运行时行为为准。 |
| `QUST CNAM` | 必须 | 索引 = 当前阶段 `INDX`（uint16） + 该阶段日志条目序号（从 0 开始）。即使日志为空也占序号。使用现代 `index` 映射，不依赖已弃用的 `original` 回退。 |
| `QUST NNAM` | 必须 | 索引 = 最近一个 `QOBJ` 目标索引（int16，负数跳过并提示）。 |

## 3. 插件解析（TES4 / SSE / AE）

- 读取 `TES4` 记录头；不修改原文件，整次运行只读。
- 支持普通 ESP、ESM、ESL 扩展名与 `0x200` Light 标记的 ESP（例如许多 Creation Club 补丁与 SkyUI_SE.esp）。
- 支持 GRUP 嵌套；损坏或不完整的记录/GRUP 会给出中文错误并中止，避免生成错位数据。
- 支持压缩记录（`0x40000` 标记，zlib + uint32 解压长度校验）与 `XXXX` 长子记录。
- 删除标记（`0x20`）记录跳过；空字符串跳过。
- 字符串解码：UTF-8（严格），失败时回退 Windows-1252；保留原文中的 `\r\n`、标签与占位符。
- FormID 归属：
  - `form_id` 中的本地 ID 是记录**首次定义插件**（xEdit `MasterOrSelf`）的本地对象 ID：高字节索引小于主文件数时，归属对应 `MAST` 主文件；否则归属当前插件。
  - 普通插件取 `formID & 0xFFFFFF`；带 Light 标记的插件自身记录取 `formID & 0xFFF`，输出为 6 位十六进制（例如 `0x000800|LightSample.esl`）。DSD 对 Light 插件会自动应用 `FE xxx` 运行时索引。
  - 覆盖 Light 主文件的记录以 `FE` 开头，其归属取决于完整加载顺序，仅凭单个插件文件无法可靠确定。此类记录会**跳过并给出提示**，不猜测归属。普通主文件（含多个主文件）的覆盖记录完全支持。
- 本地化插件（TES4 `0x80` 标记）：
  - 在插件目录及其 `Strings` 子目录查找 `<插件名>_*.{strings,dlstrings,ilstrings}`，优先 `english`，其次 `chinese`，再其次任意语言。
  - `.STRINGS` 按目录 + 以 NUL 结尾的 UTF-8 读取；`.DLSTRINGS` / `.ILSTRINGS` 按 uint32 长度前缀读取。
  - 字符串 ID 先查该字段常用的表（如 `DESC` 先查 DLSTRINGS、`NAM1`/`RNAM` 先查 ILSTRINGS），再回退另外两张表。
  - 找不到字符串表或某个 ID 时跳过对应字段并给出提示；**不解析 BSA 内的字符串表**。在 MO2 中，请把 Strings 文件与插件放在同一目录（或插件的 `Strings` 子目录）再选择插件。
- 去重：同一 `form_id + type + index` 只保留第一次出现的字段并提示重复数量。

## 4. 校验规则

`DsdValidator` 在写入磁盘前后各执行一次，任何错误都会阻止导出：

1. JSON 可被严格解析（不允许注释、尾逗号），根节点为非空数组。
2. UTF-8 无 BOM。
3. 每条只允许 `form_id`、`editor_id`、`type`、`index`、`string`、`original`、`conditions`；生成器只写前五个。
4. `form_id` 匹配 `^0x[0-9A-Fa-f]{6}\|[^|\\/:*?"<>]+\.(esp|esm|esl)$`，且本地 ID 不为 0。
5. `type` 在 67 个 DSD 支持类型内。
6. 索引必需类型必须有非负整数 `index`；非索引类型不得有 `index`；`GMST DATA` 必须有非空 `editor_id`；`string` 不得为空。
7. `(form_id, type, index)` 唯一，插件名与十六进制大小写归一化后比较。
8. 完整性：所有提取条目都存在且译文与当前内存译文逐字符一致，数量一致，无多余条目。
9. 导出后复验：从最终 Mod 文件夹重新读取 JSON 校验；验证 ZIP 内的 JSON 与磁盘逐字节一致。

另外，`TranslationChecks` 负责翻译层面的检查：

- 阻止导出的错误：空译文、未完成/失败条目、DSD 校验失败。
- 模型输出严格校验（不通过会单条重试）：空/相同译文、缺少中文、标签/占位符多重集不一致、内部换行/段落空行丢失、异常过短。仅由标签/占位符组成的原文（如 `<Alias=Player>.`）会归为“无需翻译”并保持原样。
- 非阻断警告（显示在“需复核”筛选和详情面板）：标签/占位符差异、译文不含中文、译文与原文相同、缺少换行、明显过短或异常偏长。词典直接命中的译文若存在这类差异只警告、不替换，落实“完整匹配直接采用和光译文”。

## 5. 已知边界

- DSD 只覆盖上述 67 类运行时文本；PEX 脚本、MCM 配置 JSON、VMAD、贴图、字体不在 DSD 范围内。SkyUI MCM 使用的 `Interface/Translations/<插件名>_English.txt` 由本工具作为独立通道处理（见第 6 节），不写入 DSD JSON。
- REGN RDMP 的“一个区域一个替换值”是 DSD 的语义，不是本工具的限制。
- Light 主文件覆盖（FE FormID）需要加载顺序，当前跳过并提示。
- 本地化插件的字符串表若只在 BSA 中，需要先解包到插件同目录或 `Strings` 子目录。
- 机器翻译与词典启发式不保证 100% 准确；超长书籍可能超出小模型的上下文窗口，建议使用更大上下文模型并抽检。

## 6. MCM / Interface 翻译（DSD 之外）

SkyUI MCM 的菜单文本通常不在插件记录里，而在 `Interface/Translations/<Mod>_English.txt`（脚本以 `$KEY` 引用，SkyUI 按当前游戏语言读取对应后缀的文件）。本工具在 DSD 之外按以下规则处理这类文件：

- **发现**：选择插件 `<dir>/<插件名>.esp|esm|esl` 时，查找 `<dir>/Interface/Translations/<插件名>_English.txt`（目录/文件名大小写不敏感，扩展名 `.txt`）。若插件位于名为 `Data` 的目录中，同时检查其上一级 Mod 目录。只匹配与插件同名（`<插件名>_English.txt`）的文件；不做全盘搜索，也不读取 BSA。
- **解析**：按 BOM 识别编码（UTF-16 LE 为 Skyrim 标准，另支持 UTF-16 BE、UTF-8 BOM / 无 BOM；无 BOM 且非 UTF-8 时按 Latin-1 读取，输出转为 UTF-16 LE BOM）。保留原换行符风格（LF/CRLF）、末尾换行、空行与所有非 `$KEY<TAB>值` 行。`$KEY<TAB>值` 行按第一个制表符切分，值中可包含后续制表符；空值不生成条目；键名保持原样（含 `{}` 后缀）。
- **条目**：每个可翻译值生成一条 `MCM TXT` 条目，字段映射为 `FormId = Interface/Translations/<文件名>`、`EditorId = $KEY`、`TypeKey = MCM TXT`，并记录 `IsMcm`、`McmKey`、`McmRelativePath`、`McmLineIndex`。条目排在 DSD 字段之后，参与和光词典完整匹配、专有名词术语提示（标签/占位符内不匹配）、模组背景与本地模型翻译；字典/模型/人工修订/取消继续等流程与 DSD 条目一致。
- **校验**：
  - 单行：MCM 值中不允许实际 CR/LF；原文中的 `\n` 是两个字符的字面量，`{}`、`$VAR`、`<...>` 等与 DSD 共用占位符多重集校验。模型若把字面量 `\n` 输出成实际换行，会先尝试把实际换行还原为字面量 `\n`，仅在完整校验通过时采用；否则单条重试。
  - MCM 值仍是单行时，若连续重试仍因“与原文相同/无中文”失败（常见于术语提示与短标签冲突），会去掉术语提示再重试一次，并在来源详情中标注「术语提示未生效，已不带术语提示重试」。
  - 单标识符（如 `CWSharedInfoStack`、`DB10_QuestName`，无空格且为内部命名风格）归为“无需翻译”原样保留，避免模型拒绝翻译内部记录名。
- **导出**：重新读取源翻译文件，按行号写回译文，保持原编码/BOM、换行、键名、非条目行与全部未改动值；输出到 Mod 根目录的 `Interface/Translations/<文件>`（不写入 DSD JSON）。写入前与写入磁盘后都执行校验：行数、末尾换行、换行风格、每行内容逐字符匹配、ZIP 内文件与磁盘字节一致。`meta.ini` 记录 `mcm_entries` 与 `mcm_file`，README 增加 MCM 统计与文件哈希。没有 DSD 字段但存在 MCM 条目的插件也可导出仅含 MCM 翻译的 Mod（不生成 DSD JSON 与 SKSE 目录）。
- **加载顺序**：MCM 翻译以同名 `_English.txt` 覆盖原 Mod 的英文文件，适用于 `sLanguage=ENGLISH`；在 MO2 中本 Mod 必须排原 Mod 之后。其他语言需要相应调整文件名。
- **不在范围**：PEX 脚本中的硬编码文本、其他命名的翻译文件、MCM Helper 配置 JSON 本身的文本、BSA 内的翻译文件。
