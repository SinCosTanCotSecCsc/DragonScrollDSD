# 龙语译坊 · DragonScroll DSD Studio

面向 **Skyrim SE / AE** 的桌面应用：选择 ESP / ESM / ESL 插件，自动完成 **DSD（Dynamic String Distributor）支持文本的提取 → 和光汉化词典匹配 → 本地大模型补翻 → 完整性 / JSON 校验 → 生成可直接安装到 MO2 的 DSD 汉化 Mod**。同时支持自动发现并翻译 SkyUI MCM 使用的 `Interface/Translations/<插件名>_English.txt`，将 MCM 菜单文本随 Mod 一起汉化。

> 原插件只读，不修改任何 ESP/ESM。所有词典、译文与设置都保存在本机。还可以为每个 Mod 提供「模组背景」，让本地模型理解它讲述什么故事、新增了哪些角色与内容，从而译得更贴合语境。

![汉化工作台](docs/screenshots/workbench.png)

## 功能特性

- **插件解析**
  - 支持 `.esp` / `.esm` / `.esl`（包括带 Light 标记的 ESP），支持 GRUP 嵌套、压缩记录（zlib）与 `XXXX` 长子记录。
  - 提取 DSD 1.5 实际支持的全部 **67 类**字段，保留**归属插件名、本地 FormID、字段类型、index、editor_id 与原文**。
  - 支持多主文件覆盖记录的正确归属（`form_id` 指向首次定义该记录的主文件或当前插件）。
  - 支持本地化插件：自动查找插件目录 / `Strings` 子目录下的 `.STRINGS` / `.DLSTRINGS` / `.ILSTRINGS`。
  - 原文不丢失：保留 `\r\n`、HTML 标签、`<Alias=…>`、`%s`、`{0}`、`$VAR` 等全部格式信息。
- **和光词典优先**
  - 直接导入和光汉化发布的 **xTranslator SST**（`SSU2–SSU9`，`.sst` / `.txt`）与 **ESP-ESM Translator EET**（v3 `.eet` / `.xml`），也支持 CSV、TSV、JSON。
  - **文件夹导入**：点击「导入文件夹」可一次选择一个或多个文件夹，递归把其中全部词典文件导入为独立词典来源；自动忽略 README、图片、压缩包等非词典文件，无扩展名的 SST/EET 文件按 `EET_`/`SSU` 文件头识别。
  - **资源管理器拖拽**：把词典文件或整个文件夹从 Windows 资源管理器拖入应用窗口即可导入；在术语库页直接拖入即导入，在其他页面拖入会自动打开术语库并导入。Plugin 文件拖到工作台仍按原逻辑选择插件。
  - 完整匹配（规范化换行与首尾空白后）直接采用和光译文。
  - 专有名词启发式识别：名称类词条在待译文本中出现时，作为术语表随请求发送给本地模型，保证译名统一；标签与占位符 **内部** 的词不会被误当作术语。
  - 普通词降噪：在词典例句中经常以小写形式出现的普通词（如 `Fury`、`Fall`、`Shelter`、`Attack`）不会被强制当作术语提示，避免把 `Star Fury` 误当成法术 `Fury`（愤怒术）而译错；`Whiterun`、`Skyrim`、`Dragonborn` 等始终大写的专有名词仍正常提示，手动添加的术语始终生效。
  - 本地术语库：多词典优先级、启用/停用、冲突统计、检索、手动术语（始终最高优先，覆盖词典）。
  - **一键删除术语库**：在「术语库」页右上角点击「一键删除术语库」（设置页也提供「删除术语库」），确认后立即清空全部词典来源、词条与手动术语并将术语库重置为空，之后可直接「导入文件夹 / 导入文件」重新建立；不会删除已导出的汉化 Mod、模组背景与程序设置。
- **模组背景（Mod Context）**
  - 自动读取插件 `TES4` 内嵌介绍（`SNAM` 描述字段），并扫描插件同目录（或 `Data` 的上一级 Mod 目录）中的 `README*`、`说明*`、`介绍*`、`description*`、`about*`、`modinfo*` 文本 / Markdown / HTML 文件，以及 `fomod/info.xml` 中的模块描述。
  - 也可在弹窗中直接编辑或粘贴 Nexus 页面上的 Mod 介绍（如“这个 Mod 是做什么的、新增了哪些角色/地点/任务、整体语气如何”），上限 5000 字。
  - 背景会随每个翻译请求发送给本地模型，并明确告知模型“仅用于理解语境，不要翻译或复述”；它能帮助模型区分一词多义、把握人物口吻与世界观，**不会**被翻译、复述或写入 DSD JSON。
  - 每个插件的背景单独保存在本机，可随时重新自动读取、从文件导入、停用发送或清空。
- **Nexus Mods 模组页面读写（官方 API v3）**
  - 粘贴 Nexus Mod 页面链接（如 `https://www.nexusmods.com/skyrimspecialedition/mods/139134`）即可读取页面：标题、作者、版本、Mod 编号与完整页面描述（BBCode 原文 + 清理后的纯文本预览）。
  - 一键把页面纯文本简介设为当前插件的「模组背景」（最多 5000 字），或在「模组背景」弹窗内直接输入链接「从 Nexus 读取」。
  - 可在应用内编辑页面描述（BBCode，可另填短简介 `summary`），经确认后通过官方 `PATCH /v3/mods/{id}` **写回** Nexus 页面。写回需要个人 API Key，且对应账号必须是该 Mod 的作者或团队成员；只更新描述/短简介，不触碰文件、图片或评论。
  - 支持通过系统代理访问 Nexus（国内网络建议开启；本地模型请求仍为直连）。
  - 详见「[Nexus 模组页面读写](#nexus-模组页面读写)」。
- **本地大模型翻译**
  - 原生支持 **Ollama**（`/api/chat`）与 **OpenAI 兼容接口**（LM Studio / llama.cpp / vLLM，`/v1/chat/completions`）。
  - 本地直连、不走系统代理、不需要联网；支持模型列表刷新与连接测试。
  - 提示词以“让模型理解自己在翻译什么”为主：每次请求先给出当前插件、Mod 背景、字段类型说明、术语参考与已确定译名，再给出待翻译文本；系统提示只保留程序解析必需的输出格式、占位符与简体中文要求，术语参考采用“优先保持一致、语境不符可自然调整”的柔和表述，不再堆叠大量硬性规则。
  - 智能分批（长书籍单条发送），要求模型输出严格 JSON；容错解析代码围栏、`<think>` 块、对象映射等常见变体。
  - 严格检查中文、标签/占位符、换行与段落结构；不通过的条目自动单条重试；失败不会生成不完整的汉化包。
  - 支持 **取消 / 断点继续**、失败后重试；人工修订后可重新校验并导出。
  - **跨批次术语记忆**：每批翻译完成后自动记录已确认的专有名词译名（`FULL`/`SHRT` 名称字段、MCM 页面/分组/选项等短标签、模型在 `terms` 字段中提议的新译名；原文与译文必须实际匹配、排除术语库已有词和普通词）；后续批次只把当前批原文里出现的记忆条目以【已确定译名】注入提示词，避免同一个名字在不同批次译法不一致；词典/手动术语始终优先于记忆。记忆按插件路径持久化到 `translation_memory.json`，关闭程序后重新运行或继续翻译都会沿用；人工修订会同步更新记忆；可在「模型与输出」中点击「清空术语记忆」。
  - **MCM 术语锚点与分组**：先翻译短标签（`_Page_Text`、`_Header_Text`、`_OptionText`、`_Text`）与 DSD 名称字段，建立本 Mod 的固定译名，再翻译帮助和说明文本；每条 MCM 文本附带按 key 后缀生成的角色提示 `hint`（页面标题 / 分组标题 / 选项短标签 / 悬停帮助 / 状态值 / 补丁名 / 按键说明）；剩余 MCM 条目按页面/键前缀分组批次；同一英文标签的多个条目自动统一译文；`DMCO`、`CGO`、`TrueHUD`、`TrueHUD API` 等 Mod 名/缩写保留原文。
- **MCM / Interface 菜单汉化（SkyUI MCM）**
  - 选择插件时自动发现插件同目录的 `Interface/Translations/<插件名>_English.txt`（插件位于 `Data` 目录时同时检查上一级 Mod 目录）；插件卡片显示 `MCM <条数>` 徽标。
  - 将 `$KEY<TAB>文本` 菜单文本提取为 `MCM TXT` 条目，与 DSD 字段一起走和光词典匹配、术语提示与本地模型翻译，支持统一搜索、筛选、人工修订与断点继续。
  - 严格保持单行：原文中的字面量 `\n` 与 `{}` 占位符逐个校验；模型误输出实际换行时会自动还原为字面量 `\n`（仅在校验通过时采用）；被冲突的术语提示卡住时自动去掉术语提示重试一次。
  - 导出时按原文件编码（通常为 UTF-16 LE 带 BOM）、原换行符、全部键名与注释/空行写回 `Interface/Translations/<插件名>_English.txt`，校验通过后与 DSD JSON 一起放入 Mod 文件夹和 ZIP；在 MO2 中排原 Mod 之后即可覆盖 MCM 菜单文本。
- **校验与 MO2 打包**
  - 生成 UTF-8 **无 BOM**、RFC 8259 的 DSD JSON，只包含 `form_id`、`editor_id`、`type`、`index`、`string` 五种实际使用的属性，不写入已废弃的 `original`。
  - 写入磁盘前后各校验一次：JSON 语法、DSD 类型、必需索引、`GMST DATA` 的 `editor_id`、FormID 格式、重复键、条目完整性与译文一致性；MCM 翻译文件单独复验键名、行结构、占位符、编码与 ZIP 内字节一致性。
  - 输出 `DSD_CHS_<插件名>/` 文件夹和同名 `.zip`：根目录即 Data 结构，包含 `SKSE/Plugins/DynamicStringDistributor/<插件>/<插件>_CHS.json`、可选的 `Interface/Translations/<插件名>_English.txt`、`meta.ini` 与中文说明，可直接用 MO2「安装 Mod 从压缩包」安装。
  - 可在设置中填写 MO2 `mods` 目录，导出后一键「安装到 MO2」。

## 界面预览

| 术语库：多词典、优先级、冲突与检索 | 模型与输出 |
| --- | --- |
| ![术语库](docs/screenshots/glossary.png) | ![设置](docs/screenshots/settings.png) |

| 运行中 / 取消后可继续 | 使用指南与字段列表 |
| --- | --- |
| ![运行中](docs/screenshots/running.png) | ![指南](docs/screenshots/guide.png) |

## 快速开始

### 使用发布版（推荐）

1. 运行 `dist\DragonScrollDSD\DragonScrollDSD.exe`（或解压 `dist\DragonScrollDSD-v1.5.0-win-x64.zip` 后运行）。这是自包含的单文件程序，**不需要安装 .NET 运行时**；要求 64 位 Windows 10 / 11。
2. **导入和光词典**：打开「术语库」，点击「导入文件」多选 SST / EET 等词典，或点击「导入文件夹」递归导入整个词典文件夹；也可以直接从资源管理器把词典文件或文件夹拖入窗口。词典请从和光汉化官方发布渠道自行获取，本软件不分发词典。
3. **配置本地模型**：打开「模型与输出」：
   - **Ollama**：先运行 `ollama pull qwen2.5:7b`（或其它指令遵循能力较好的模型），服务地址保持 `http://127.0.0.1:11434`，点击「刷新模型列表」选择模型并「测试连接」。
   - **OpenAI 兼容服务**：按 LM Studio / llama.cpp server / vLLM 的说明启动本地服务（例如 LM Studio 默认 `http://127.0.0.1:1234`），选择「OpenAI 兼容 API」，刷新模型列表并测试连接。
   - 点击「保存设置」。

#### 使用 exllamav3（本机 Qwen3.5-9B 示例）

项目自带一个仅用 Python 标准库实现的 exllamav3 OpenAI 兼容服务脚本 `tools\exllamav3\exllamav3_server.py`，用于在 RTX 3070 8GB 上本地运行 EXL3 模型：

1. 模型目录：`E:\Models\exllamav3\Qwen3.5-9B-exl3-3.50bpw`（`turboderp/Qwen3.5-9B-exl3` 的 `3.50bpw` 分支，权重约 6.29 GiB）。
2. 双击项目根目录的 `启动 exllamav3 服务.bat`（或 `tools\exllamav3\start_server.bat`）。脚本会加载模型并在 `http://127.0.0.1:8100/v1` 提供 OpenAI 兼容接口，模型 ID 为 `Qwen3.5-9B-exl3-3.50bpw`，上下文 12288 tokens，8-bit KV 缓存，默认关闭思考模式（不会输出 `<think>` 推理块）。保持该控制台窗口开启即可；关闭窗口或运行 `停止 exllamav3 服务.bat` 停止服务。
3. 在「模型与输出」中选择「OpenAI 兼容 API」，服务地址填 `http://127.0.0.1:8100/v1`，模型名称填 `Qwen3.5-9B-exl3-3.50bpw`（或点击「刷新模型列表」自动选择），点击「测试连接」后保存。程序对本机模型请求始终直连，不经过系统代理。
4. 兼容性说明：exllamav3 1.7.4 需要 `tokenizers` 0.23.x；若环境中是 1.0.0，请先执行 `python -m pip install "tokenizers==0.23.3"`，否则加载分词器时会报 `no attribute 'no_truncation'`。模型、缓存大小、端口等参数在 `tools\exllamav3\start_server.bat` 中修改；服务日志位于 `%LOCALAPPDATA%\DragonScrollDSD\exllamav3-server.log`。
5. 当前桌面若已占用较多显存，8GB 显卡上 3.50bpw 的余量较小（约 1.4 GB）；如遇显存不足，可关闭占用显卡的程序，或改用同一仓库的 `3.00bpw` 分支。

4. **（可选，推荐）补充模组背景**：在「汉化工作台」选择插件后，点击右上角「模组背景」，查看自动读取的介绍，并粘贴 Mod 页面的简介或补充说明；也可以在「Nexus 页面」粘贴 Nexus Mod 页面链接，一键读取简介并用作背景。详见下方「[模组背景](#模组背景让模型理解这个-mod)」与「[Nexus 模组页面读写](#nexus-模组页面读写)」。
5. **（可选）MCM 菜单汉化**：直接选择 Mod 文件夹中的插件（不要选单独复制到别处的插件副本）。若插件同目录存在 `Interface/Translations/<插件名>_English.txt`，插件卡片会显示 `MCM <条数>` 徽标，菜单文本会与 DSD 字段一起翻译并随 Mod 导出。详见「[MCM / Interface 菜单汉化](#mcm--interface-菜单汉化)」。
6. **开始汉化**：点击「开始汉化」（或按 `F5`）。
7. 查看步骤进度与译文明细；完成后在绿色提示条中：
   - 「打开 Mod 文件夹」/「打开 ZIP 位置」查看结果；
   - 或直接在 MO2 中安装 `DSD_CHS_<插件名>.zip`；
   - 若设置了 MO2 `mods` 目录，可直接「安装到 MO2」。

> 确认已安装 **Dynamic String Distributor（DSD）** 及对应版本的 SKSE。本工具生成的是 DSD 配置 Mod，不是独立运行的汉化插件。MCM 菜单另需 SkyUI，通过随附的 `Interface/Translations` 文件汉化。

### 安装到 MO2

生成的 ZIP 根目录结构（无需再套一层文件夹）：

```
SKSE/Plugins/DynamicStringDistributor/<插件名>/<插件名>_CHS.json
Interface/Translations/<插件名>_English.txt      （仅当插件附带 MCM 翻译文件时）
README_汉化说明.txt
meta.ini
```

在 MO2 中点击「安装 Mod 从压缩包」选择该 ZIP；启用本 Mod，并确保加载顺序位于原插件之后（左侧列表更靠下）。停用本 Mod 即可完全恢复原文本与英文 MCM 菜单。

## 模组背景：让模型理解这个 Mod

机器翻译容易把多义词、人物语气和世界观译错，是因为模型只看到孤立的句子。为插件补充「模组背景」后，模型会在翻译前了解这个 Mod 是做什么的，从而更好地判断语境。

![模组背景与介绍](docs/screenshots/mod_context.png)

**自动读取**（选择插件后立即生效，按钮显示「模组背景 · 已加载」）：

- 插件 `TES4` 头的 `SNAM` 描述字段（作者 `CNAM` 不发送给模型）。
- 插件同目录（若插件位于 `Data` 子目录，也会检查上一级 Mod 目录）中的 `README*`、`说明*`、`介绍*`、`简介*`、`description*`、`about*`、`modinfo*`、`info.txt` 等文本 / Markdown / HTML 文件；自动去除 HTML 标签、脚本与样式。
- `fomod/info.xml` 中的 `<description>` 模块说明。
- 支持 UTF-8（含 BOM）、UTF-16 与常见中文说明文件的 GB18030 编码。

**手动补充**（推荐把 Mod 页面的简介粘贴进来）：

1. 点击「模组背景」打开编辑弹窗。
2. 在文本框中粘贴或修改介绍，例如：
   ```text
   这是一个发生在晨星城的悬疑任务 Mod。玩家将调查一桩失踪案，新增 3 个有配音的角色、
   一座废弃灯塔地牢和 2 本可按顺序阅读的日记。整体语气偏冷峻、克制，对话简短。
   ```
3. 保持勾选「翻译时把模组背景发送给本地模型」，点击「保存并应用」。
4. 也可用「从文件导入…」导入 `.txt` / `.md` / `.html` / `.xml` 介绍文件，或点「重新读取插件与说明文件」恢复自动内容。

**行为与边界**：

- 背景最多 **5000 字**，超出时界面会提示精简；它会在每个模型请求中作为 `【Mod 背景（帮助理解语境，不要翻译或复述）】` 出现，位于字段类型提示、术语参考与待翻译 JSON 之前，让模型先了解这个 Mod 是什么再动笔。
- 系统提示明确说明：背景只用于理解主题、世界观、角色、新增内容与语言风格，**不要翻译、复述或评论**；若背景中的译名与术语表冲突，以术语表为准。模型输出仍只包含待翻译条目的 JSON，背景不会被写入 DSD JSON。
- 背景按插件路径单独保存在 `%LOCALAPPDATA%\DragonScrollDSD\mod_contexts.json`。手动编辑的内容不会在下次选择插件时被自动读取覆盖；重新提取插件时，若当前为自动内容则会刷新。
- 取消勾选「翻译时把模组背景发送给本地模型」可保留内容但暂停发送；点击「清空」并保存可移除背景。
- 背景会占用模型上下文：5000 字约 1500–3000 tokens，建议模型上下文不少于 8k；发送前请确认粘贴的介绍不含你不希望交给本地模型的内容（所有内容只发送到你配置的本地模型地址）。

## Nexus 模组页面读写

侧边栏新增 **「Nexus 页面」**，直接对接 Nexus Mods 官方 API v3（`https://api.nexusmods.com/v3`）。

![Nexus 模组页面](docs/screenshots/nexus.png)

### 读取页面

1. 打开「Nexus 页面」，粘贴 Mod 页面链接，例如 `https://www.nexusmods.com/skyrimspecialedition/mods/139134`（也支持 `nexusmods.com/...` 无协议、`/games/...` 变体与 `skyrimspecialedition:139134` 简写）。
2. 点击「读取页面」。应用调用 `GET /v3/games/{game_domain}/mods/{game_scoped_id}`，显示：
   - 页面标题、作者/上传者、版本、游戏域、模组页 ID、Nexus 内部 ID 与页面链接；
   - 页面描述 **BBCode 原文**（可编辑）；
   - 自动清理 BBCode、`<br />`、HTML 标签后的**纯文本预览**。
3. 公开 Mod 页面无需 API Key 即可读取。受限页面或含成人内容的页面（API 返回 403/451）可在「模型与输出 → Nexus Mods」填写个人 API Key。

**用作模组背景**（两种方式）：

- 在「Nexus 页面」读取后点击「用作当前插件模组背景」：纯文本简介（最多 5000 字）立即保存为当前插件背景，并提示成功。
- 在「汉化工作台 → 模组背景」弹窗中粘贴链接，点击「从 Nexus 读取」：简介填入编辑框，确认/修改后点击「保存并应用」。背景来源会记录为 `Nexus 页面：<标题>（<游戏域> / mod <编号>）`。

> 仅当你点击「用作当前插件模组背景」或「保存并应用」后，页面简介才会作为背景随翻译请求发送给本地模型；单纯读取不会发送给模型。页面中的第三方文字（作者简介、图片说明等）此时会成为发往本地模型的上下文，请自行确认内容合适。

### 写回页面

写回使用官方 `PATCH /v3/mods/{id}`（`id` 为读取响应中的 Nexus 内部 ID）：

1. 在「模型与输出 → Nexus Mods」填写**个人 API Key**（[获取地址](https://www.nexusmods.com/settings/api-keys)）并保存。该 Key 对应账号必须是目标 Mod 的作者或团队成员。
2. 读取你要编辑的页面，在左侧「页面描述（BBCode 原文，可编辑）」中修改描述。如需同时更新页面短简介（summary），在右侧 summary 输入框填写（≤350 字）；**留空表示不修改 summary**。
3. 点击「写回 Nexus 页面」，核对弹出的确认框（显示页面、链接与将要更新的字段）后选择「是」。
   - 只提交 `description`（以及你填写的 `summary`），不会上传文件、改动图片、评论或其他字段。
   - 写入成功后状态栏显示时间，可点击「在浏览器中打开页面 ↗」核对。
   - 常见错误均有中文说明：401（API Key 无效）、403（不是 Mod 团队成员/无权限）、404（页面不存在）、409（Mod 已移除）、422（内容校验失败）、429（请求过频）、451（成人内容需年龄验证凭据）、503（Nexus 服务暂不可用）。
4. 该写回接口目前被 Nexus 标注为 **Experimental（实验性）**，仅在你明确确认后调用，且无法由本软件自动撤销；建议在浏览器中确认结果。应用不会保存你的 Nexus 密码，只保存你填写的 API Key。

### 代理、网络与隐私

- 「模型与输出 → Nexus Mods」中的「通过系统代理访问 Nexus」默认开启。应用使用 Windows 当前用户的系统代理设置（例如 `127.0.0.1:2080`）访问 `api.nexusmods.com`；本地大模型请求仍然直连、不走代理。
- 应用不会访问 Nexus 的网页 HTML，也不会进行浏览器自动化；只调用上述两个官方 API。
- API Key 保存在本机 `%LOCALAPPDATA%\DragonScrollDSD\settings.json`，只作为 `apikey` 请求头发送给 `api.nexusmods.com`（或你通过环境变量 `DRAGONSCROLL_NEXUS_API_BASE` 显式指定的兼容 API 地址，仅用于测试）。
- 写回操作需要遵守 Nexus Mods 的服务条款与团队权限；因权限、内容审核、接口变更或网络问题导致的写入失败，应用会显示原因且不会重试覆盖。

## 工作流程与判定规则

```text
选择插件
  → 提取 DSD 支持的 67 类字段（FormID 归属 / 类型 / index / editor_id / 原文）
  → 与原文完全一致的词典词条：直接采用
  → 未命中：识别文本中的专有名词术语 + 原文一起发送给本地模型
  → 校验模型输出（中文 / 标签 / 占位符 / 换行 / 段落），失败单条重试
  → 完整性检查 + DSD JSON 规范校验
  → 生成 MO2 Mod 文件夹与 ZIP，并复验磁盘文件与 ZIP 一致性
```

- 不再按“已是中文”跳过含汉字文本：日文（即使含汉字/汉字词）、纯汉字、韩文等都会正常进入和光词典匹配与本地模型翻译；仅纯数字、纯符号、仅占位符或内部标识符保持原样（“无需翻译”）。
- 原文不含可翻译的英文（纯数字/符号，或只由标签/占位符组成如 `<Alias=Player>.`）：保持原样（“无需翻译”）。
- 词典完整匹配但译文与原文标签/长度存在差异：仍采用词典译文，但标记“需复核”并在详情面板说明，不会悄悄替换和光译文。
- 模型输出未通过严格检查：自动对该条单独重试；仍失败则标记为失败，保留已完成结果，修复模型或设置后点击「继续翻译」只重试未完成项。

更多规则（67 类字段完整列表、`PERK EPFD` 倒序索引、`QUST CNAM` 阶段索引、`REGN RDMP` 单值替换、ESL/本地化处理等）见 [docs/DSD_COMPATIBILITY.md](docs/DSD_COMPATIBILITY.md)。

## 支持的词典格式

| 格式 | 说明 |
| --- | --- |
| xTranslator SST：`.sst` / `.txt` | 按内容识别 `SSU2–SSU9`（v1–v8），UTF-16LE 原文/译文，跳过 `pending` 占位条目 |
| ESP-ESM Translator EET：`.eet` / `.xml` | 二进制 EET v3（Classique / BDD）与 `<ESP>` XML；二进制字段、注释、数字缓存按 v3 规范解析 |
| CSV / TSV / 分隔文本 | 自动识别 Tab / 逗号 / 分号 / 竖线；支持带引号字段与字段内换行；自动识别表头（原文/译文、original/translation 等）；支持 `原文=译文` 行 |
| JSON | 对象映射 `{"原文":"译文"}`、词条对象数组、`entries`/`terms` 包装对象、DSD 风格 `original` + `string` |
| 编码 | UTF-8（有/无 BOM）、UTF-16 LE/BE，以及无 BOM 时的 GB18030 回退 |

导入时只保留有效的英译中词条（目标含中文、非空、与原文不同）；同一文件内重复原文以首次出现为准。跨词典冲突由「术语库」页的优先级与手动术语决定。

### 文件夹导入与拖拽

- **导入文件夹**：在「术语库」点击「导入文件夹」，可多选一个或多个文件夹。应用递归扫描其中全部文件：
  - 扩展名为 `.eet`、`.sst`、`.txt`、`.xml`、`.csv`、`.tsv`、`.json`、`.dic`、`.dict` 的文件会被逐一导入为独立词典来源；
  - 其他扩展名的文件若文件头为 `EET_` 或 `SSU2–SSU9`（例如无扩展名的 SST/EET 词典）也会被导入；
  - README、图片、压缩包、空文件等会被忽略并计入「忽略 N 个非词典文件」，不会中断导入；文件夹内内容不是有效词典的 `.txt` / `.json` / `.xml`（如说明文档、配置文件）同样按忽略处理；显式选择或拖入的单个文件若格式无效则会明确报错；
  - `.git`、`node_modules`、隐藏目录等自动跳过；同一文件重复出现只导入一次；结果按路径排序后依次导入，每个文件成功/失败都有汇总，失败不会阻止其余词典导入。
- **从资源管理器拖拽**：
  - 在「术语库」页拖入文件 / 文件夹 → 直接作为词典导入；
  - 在其他页面拖入文件 / 文件夹（不含插件）→ 自动切换到「术语库」并导入；
  - 在工作台等页面拖入 `.esp` / `.esm` / `.esl` 插件 → 仍按原逻辑选择该插件；若同时拖入多个条目，其余文件 / 文件夹会作为词典导入；
  - 在术语库页拖入插件文件会被跳过并提示到「汉化工作台」选择；
  - 拖拽悬停时窗口中央会显示提示浮层；正在汉化期间拖拽会被禁用，导入过程中也会阻止重复触发。

## MCM / Interface 菜单汉化

DSD 只替换插件记录里的运行时文本（对话、任务、物品、消息、GMST 等），**不处理 SkyUI MCM 菜单**。很多 Mod 的 MCM 菜单文本实际存放在 `Interface/Translations/<Mod>_English.txt` 中（脚本里以 `$SU_xxx` 之类的键引用），因此需要单独翻译该文件。龙语译坊会在选择插件时自动识别并完成这一步：

![MCM / Interface 菜单汉化](docs/screenshots/mcm.png)

1. **选择 Mod 文件夹中的插件**：例如 `E:\MO2\mods\Skyrim Unbound Reborn\Skyrim Unbound.esp`。如果选择的是复制到下载目录等位置的插件副本，旁边没有 `Interface/Translations`，不会出现 MCM 徽标。
2. **确认徽标**：插件卡片出现 `MCM 436` 这类蓝色徽标，表示已发现并解析 `Skyrim Unbound_English.txt`（436 条键值文本）。
3. **开始汉化**：MCM 文本作为 `MCM TXT` 条目排在 DSD 字段之后，同样先查和光词典（例如 `Main → 主界面`、`OK → 确定`），未命中的再交给本地模型；术语表、模组背景与人工修订都照常可用。
4. **导出并安装**：生成的 ZIP 同时包含 DSD JSON 与 `Interface/Translations/Skyrim Unbound_English.txt`（UTF-16 LE 带 BOM、CRLF 与原文件一致）。在 MO2 中启用本 Mod 并确保它排在原 Mod 之后，即可覆盖英文 MCM 文本；停用本 Mod 即可恢复。

说明：

- 只识别与插件同名的 `<插件名>_English.txt`；不解析 PEX 脚本里的硬编码文本、MCM 配置 JSON 或其他文件名的翻译文件。
- 适用于游戏语言 `sLanguage=ENGLISH`（中文玩家常见配置）；如果使用其他语言，需要相应调整翻译文件名。
- 少数短标签可能被启发式术语提示误导（例如 `Shelter` 的词典释义不适合 `Homeless Shelter`）。程序会自动去掉术语提示重试一次；如仍不满意，可在「译文明细」中搜索 `MCM TXT` 或键名后人工修订，再点「校验并重新导出」。

## 已知边界

- DSD 只处理插件记录里的文本字段；本工具额外支持插件同目录的 `Interface/Translations/<插件名>_English.txt`（SkyUI MCM 菜单文本）。脚本（PEX）逻辑、MCM 配置 JSON、其他命名或位于 BSA 内的翻译文件、VMAD、贴图与字体不在范围内。
- **MCM 菜单**：要自动发现并翻译 MCM，请在「选择插件」时直接选择 Mod 文件夹中的插件；只有插件同目录（或 `Data` 的上一级）存在 `Interface/Translations/<插件名>_English.txt` 时才会出现 MCM 徽标。`_English.txt` 覆盖方式适用于 `sLanguage=ENGLISH`。
- **覆盖 Light 主文件的记录（FormID 以 `FE` 开头）**：归属取决于完整加载顺序，无法仅凭单个插件文件确定，当前会跳过并提示；普通主文件覆盖、ESL 自身记录、带 Light 标记的 ESP 均正常支持。
- **本地化插件**：需要将 `<插件名>_english.strings` / `.dlstrings` / `.ilstrings` 放在插件同目录或 `Strings` 子目录；不解析 BSA 内的字符串表。在 MO2 中请先把这些文件与插件放到同一目录，或选择已经合并了字符串表的 mod 文件夹中的插件。
- **`REGN RDMP`**：DSD 对每个区域只使用一个替换值并覆盖全部地图名称，因此一个 REGN 只导出一个 RDMP（取第一个）；其余给出提示。
- **`PERK EPFD`**：按 DSD 运行时的倒序遍历语义生成索引（`index 0` 为最后一个 EPFD 文本），与部分正序计数的导出脚本不同；空文本 EPFD 同样占索引。
- 超长书籍作为单条请求发送；小模型（如 4B 以下或 4k 上下文）可能截断或超时，建议使用 7B 以上、16k+ 上下文的模型，并在游戏内抽检书籍与长对话。
- 机器翻译与词典启发式无法保证 100% 准确；「需复核」筛选和详情面板用于快速定位警告。
- 本软件不与 Bethesda、Dynamic String Distributor、xTranslator、ESP-ESM Translator 或和光汉化团队存在隶属关系；不分发任何游戏文本或第三方词典。

## 数据与隐私

- 设置：`%LOCALAPPDATA%\DragonScrollDSD\settings.json`（包含模型 API Key、可选 Nexus 个人 API Key、代理开关；均为本机明文文件，请勿分享）
- 术语库：`%LOCALAPPDATA%\DragonScrollDSD\termbase.json.gz`（导入的词典内容保存在本机）
- 模组背景：`%LOCALAPPDATA%\DragonScrollDSD\mod_contexts.json`（按插件路径保存的自动/手动背景）
- 跨批次术语记忆：`%LOCALAPPDATA%\DragonScrollDSD\translation_memory.json`（按插件路径保存的已确认译名；可在「模型与输出」中清空）
- 运行日志：`%LOCALAPPDATA%\DragonScrollDSD\app.log`（仅记录未处理异常）
- 默认输出目录：`文档\龙语译坊输出`
- 应用只向配置的本地模型地址发送翻译请求，不进行任何遥测或联网上传；本地模型请求显式绕过系统 HTTP 代理。

## 从源码构建

要求：Windows 10/11 x64、.NET 8 SDK、PowerShell 5.1+；生成样例与图标需要 Python 3.10+（Pillow 仅用于重新生成图标）。

```powershell
# 1. 运行自动化测试（21 组 / 550 个断言，使用合成夹具、模拟模型与模拟 Nexus API）
dotnet run --project tests/ScrollDSD.Tests/ScrollDSD.Tests.csproj

# 2. 一键测试 + 发布自包含单文件 + 打包 ZIP（输出到 dist\）
powershell -ExecutionPolicy Bypass -File .\build.ps1

# 3. 开发模式运行
dotnet run --project src/ScrollDSD.App/ScrollDSD.App.csproj
```

项目结构：

```
src/ScrollDSD.Core/        核心库（net8.0，无 UI 依赖）
  Plugin/PluginParser.cs   TES4/GRUP/子记录解析、DSD 字段提取、字符串表
  Plugin/ModContextLoader.cs 模组背景：SNAM + README/HTML/FOMOD 自动读取与清洗
  Mcm/McmTranslationFile.cs  MCM/Interface 翻译文件发现、解析、写回与校验
  Nexus/                   Nexus API v3 客户端：页面读取、BBCode 清洗、页面写回
  Dictionaries/            SST / EET / XML / CSV / TSV / JSON 词典导入、文件夹递归扫描（DictionaryFolderScanner）
  Termbase/                术语库、优先级、冲突、专有名词术语匹配
  Translation/             本地 LLM 客户端、提示词（术语表 + 模组背景 + 跨批次术语记忆）、响应解析、严格校验、分批翻译、术语记忆（TranslationMemory.cs）
  Dsd/                     DSD schema、JSON 写出器、校验器、MO2 Mod 导出器
  Pipeline/                提取→匹配→翻译→校验→导出 工作流
src/ScrollDSD.App/         WPF 桌面界面（net8.0-windows）
tests/ScrollDSD.Tests/     无外部测试框架的控制台测试运行器 + 模拟 LLM
samples/                   合成插件与演示词典（由 tools/make_samples.py 生成）
tools/                     样例生成、图标生成、模拟本地模型服务、模拟 Nexus API 服务
docs/                      DSD 兼容性说明、测试记录、界面截图
dist/                      发布产物（自包含 EXE 与发布 ZIP）
```

测试细节、真实数据验证记录与界面端到端检查见 [docs/TESTING.md](docs/TESTING.md)。

## 致谢与许可

- [Dynamic String Distributor (DSD)](https://github.com/SkyHorizon3/SSE-Dynamic-String-Distributor) — DSD JSON 规范与运行时行为的依据。
- xTranslator（MGuffin）与 ESP-ESM Translator — SST / EET 词典格式参考。
- 和光汉化（With Light）团队 — 优秀的社区汉化与词典；本项目不分发其文本或词典。
- 本项目代码采用 [MIT License](LICENSE)。
