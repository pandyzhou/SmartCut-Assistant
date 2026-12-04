# SmartCut 的 C# 版本

SmartCut 的全部代码（C#，.NET 10）。原来的 Python 版按阶段一块一块移植过来，最后在第 6 期整个删除；下面各节记录每一块对应原来哪个 Python 模块、怎样验证一致，以及和 Python 版不同的地方。

## 目录

| 目录 | 内容 |
|---|---|
| `src/SmartCut.Core` | 纯算法和数据格式。数字、文本和哈希与 Python 版逐字节一致 |
| `src/SmartCut.Bridge` | Premiere 桥（替代 `sync_server.py`） |
| `src/SmartCut.Media` | FFmpeg：定位、按固定版本下载校验、列音轨、测电平、解码 16 kHz PCM、画面变化、素材身份、音频证据缓存、渲染成片 |
| `src/SmartCut.Asr` | 语音识别引擎：SenseVoice（sherpa-onnx），模型按固定 SHA-256 下载 |
| `src/SmartCut.Analyze` | 素材分析器：写出和 `index.py` 兼容的索引 |
| `src/SmartCut.Llm` | 大模型层：三种 API 协议的客户端、输出合同校验、本地 llama-server、模型剪辑师 |
| `src/SmartCut.Pipeline` | 剪辑流水线：模型或规则初剪、边界精修、切点定稿、出片、字幕、PR 智能剪辑 |
| `src/SmartCut.Cli` | `smartcut.exe` 命令行入口 |
| `src/SmartCut.App` | `SmartCutApp.exe` 桌面界面（Avalonia，界面全部用代码搭，不用 XAML） |
| `tests/SmartCut.Tests` | xUnit 测试；golden 测试拿 Python 版最后一次的实际输出逐项对照 |

## 编译和测试只在 GitHub Actions 里做

工作流 `.github/workflows/dotnet.yml` 分两步：

1. **test**：编译解决方案，运行测试，和仓库里的 golden 数据逐项比对；
2. **publish**：发布自包含的单文件 `smartcut.exe` 和 `SmartCutApp.exe`（win-x64），在运行页面的 artifact 里下载。

推送 `v*` 标签时由 `release.yml` 发布，见下面的“发布（阶段 7）”。

本地不需要、也不要编译。

## golden 测试

迁移期间，每个模块都有一个 `tools/golden/g_<模块>.py` 调用 Python 函数，记录输入和输出；C# 测试读这些 JSON，用同样的输入调用移植后的代码，要求结果完全相同（浮点数按位比较，个别 float32 运算允许末位差异，见各节）。

Python 版删除前最后一次的输出和生成它们时用的测试媒体固定在 `tests/SmartCut.Tests/Golden/`（`fcpxml.json` 在 `Fixed/`）里，C# 继续对照这份固定数据。生成脚本随 Python 版一起删除，要看某组数据是怎么生成的，翻 git 历史里删除前的 `tools/golden/`。

改动有意让输出和这份数据不同时，在测试里写明原因，或者更新 JSON 里对应的期望值并在提交说明里交代。

## Premiere 桥（阶段 2）

`smartcut.exe bridge` 替代 `sync_server.py`，接口完全相同，PR 面板和 host.jsx 不用改：

- 会话文件、令牌校验、来源检查、音轨设置、序列接收、请求日志、F9 热键；智能剪辑任务的状态、日志、指纹冻结和交付核对；
- 面板的转写、单步 AI 剪辑、发按键、点时间轴（`Cli.NativeBridgeWorker`，见第 5 期）和完整智能剪辑（`Pipeline.PremiereSmartEdit`）；
- 桌面程序 `SmartCutApp.exe` 打开时自己启动桥（`smartcut.exe bridge --parent-pid <桌面程序>`，找 `SMARTCUT_BRIDGE_EXE`、程序旁边、`bin\smartcut\`），关掉桌面程序桥也退出；端口已被另一个 SmartCut 占用时新桥直接退出。

Python 版还在时，CI 里有一个对拍测试：同时启动 `sync_server.py` 和 C# 桥，发同一组请求，状态码、响应头、JSON 和写出的文件都完全一致；现在由 `BridgeTests` 等契约测试守住这些行为。

## 发布（阶段 7）

推送标签 `v<版本号>`（如 `v2.0.0`，带 `-` 的如 `v2.0.0-preview.1` 发成预发布）后，`.github/workflows/release.yml`：

1. 先完整跑一遍 dotnet 工作流（golden 对照和全部测试），不过就不发布；
2. 以标签里的版本号发布 `smartcut.exe` 和 `SmartCutApp.exe`；
3. 用 Inno Setup（在 CI 里安装和编译，脚本是 `dotnet/installer/SmartCut.iss`）打成 `SmartCut-Setup-<版本>.exe`：装到当前用户的 `%LOCALAPPDATA%\Programs\SmartCut`，不要管理员权限；带上 `conf\`、Premiere 面板、许可证和第三方说明。升级时用户会改的 `terms.txt`、`asr_terms.txt`、`llm.json` 不覆盖；卸载时删掉运行时下载的 `bin\` 和 `logs\`，保留模型、设置和工作目录；
4. 另出 `SmartCut-PR-Panel-<版本>.zip`（面板，解压就是 `com.smartcut.prbridge` 目录）、CycloneDX SBOM（`tools/release/dotnet-sbom.ps1` 从 NuGet 依赖和各包的 nuspec 生成，没有声明许可的包会让发布失败，人工核对后写进 `tools/release/dotnet_licenses.json`）和 `SHA256SUMS.txt`；
5. 创建 GitHub Release，说明里列出上一个标签以来的提交标题。

在 Actions 页面手动运行 release 工作流（填一个版本号）只打包成 artifact，不发布。

安装包里只有 C# 程序、`conf\`、`kb\`（字幕校对的术语库）和 PR 面板，不含 Python。

## 大模型层（阶段 6）

`SmartCut.Llm` 移植了 Python 的 `llm_gateway`、`ai_api_contracts`、`ui/llm_bridge`、`setup_llm`（运行库部分）和 `model_editor`：

- **API 客户端**（`ApiClient`）：OpenAI 兼容、Anthropic、Gemini 三种协议，接口地址拼法和 Python 相同（保留各家的 `/v4`、`compatible-mode/v1` 等路径，Gemini 的 Key 放查询串）。网络错误和 429/5xx 重试一次；出错信息和 `logs\ai-api.log` 里看不到 Key、自定义请求头的值和网址里的账号密码。设置来自 `conf\settings.json`（和 Python 共用，含 DPAPI 加密的 Key），`SMARTCUT_AI_*` 环境变量优先，额外请求头按 `llm.json` → `settings.json` → `SMARTCUT_AI_HEADERS` 合并。
- **输出合同**（`ApiContracts`）：按提示词认出调用方，API 收到的是角色提示 + 本次合同，不是本地提示词；回答不合合同时把原因告诉模型再答一次，还不合就报错。21 种合同全部移植，字幕校对用到的 `proofread.correction_violation`（不许改人称、数字、标点、长度）也一起移植（`ProofreadRules`）。
- **本地模型**（`LlamaServer`）：起一个 llama-server 子进程（空闲端口、`--jinja`、有 N 卡才 `-ngl 99`），等 `/health` 就绪，对话时关掉 Qwen3 的思考；上次崩溃留下的进程按 `logs\llama.pid` 收掉，输出写 `logs\llama-server.log`。用的模型是 `conf\llm.json` 选中的档位（Python 的 `ui/llm_bridge` 固定用 8B，除非设 `LLM_MODEL`；C# 跟随档位选择，`LLM_MODEL` 仍然有效）。
- **运行库**（`LlamaRuntime`）：llama.cpp b12559，三个压缩包按固定大小和 SHA-256 下载，解压前逐个检查成员路径（拒绝 `..`、绝对路径、盘符、符号链接）。没有 N 卡时只下 CPU 版（Python 总是三个都下，多 620 MB）。命令行 `smartcut llm setup`，桌面端在“本地模型档位”窗口里下载。
- **模型剪辑师**（`ModelEditor`）：按长停顿（和缓存的画面跳变）分章，把全片排成一条绝对时间的事件流（U = 有台词，G = 没检测到台词的区间），按 2360 字一批完整地交给模型，前后各带两个只读事件；模型只能写当前批的事件 ID，代码映射成秒，并按保留比例的台词预算封顶（目标 ±5 个百分点）；旧格式的自由秒数投影到完整事件上，投影不了就拒绝。之后去掉开头的无声段，再进入边界精修。

剪辑流水线的初剪默认交给模型：设置里选了 AI API 就用 API；否则 llama.cpp 运行库和所选档位的模型都在就用本地模型；都没有就用规则剪辑并在日志里说明。`smartcut cut --editor rule` 总用规则，`--editor model` 没有模型时报错。用 API 时出错直接报错，不会偷偷换成本地模型或规则。

和 Python 版的区别：

- 暂不移植：关键帧的文字识别（RapidOCR）和逐轨听觉标签，提示词里每个事件写“未取得逐轨标签”；画面跳变只读 `shot_cuts.json` 缓存（转场阶段写出，剪过一次才有），没有就只按停顿分章。
- 索引新鲜度现在也比较大模型后端签名（`index.index_freshness` 的 `ai_backend_changed`），换了 API 账号或模型会重建索引，和 Python 一样。

golden 测试：`g_llm.py` 覆盖合同判定和规范化输出、调用方识别、角色提示、接口地址、脱敏、校对规则、后端签名和设置读取；`g_model_editor.py` 让一个按种子出题的假模型回答 13 组素材（事件 ID、区间、自由秒数、坏 JSON、越权和未知 ID），C# 回放同样的回答，提问内容、日志、审计记录和保留时间轴都要逐字相同。

## 编剧（多智能体迁移第 1 期）

`SmartCut.Core/Editing/SourceTimeline.cs` 和 `SmartCut.Llm/ScriptWriter.cs` 移植 `source_timeline.py` 和 `script_writer.py`。游戏实况模式下、有大模型时，流水线在分析之后、初剪之前先写剧本：

1. **读片**：把素材展开成按源时间排序的事件（U 是带台词的区间，G 是没检测到台词的区间），每个事件带画面变化和响度证据；按完整事件分批（最多 50 句、2600 字、约 2400 tokens）交给模型，每批得到摘要、重要度和最多 3 个关键句。请求过大时自动对半拆开重试；
2. **排章**：把各批摘要交给模型，合并成章节（标题、取舍建议）和一条主线。本地模型没合并好时按重要度兜底合并；用 AI API 时答案不可用就报错停止，和 Python 一样；
3. 剧本写进 `index.json` 的 `script`（并按“模式:力度:百分比”缓存在 `script_variants`），同时写一份人能读的 `剧本.md`。时间轴、力度、模式和模型后端都没变时直接复用；只改了力度时复用读片结果，只重新排章。

模型剪辑师（阶段 6）会把主线和本批涉及的章节放进提问里。通用模式不写剧本；没有大模型时也不写（规则剪辑不看剧本）。

golden 测试 `g_script_writer.py`：14 组事件时间轴（乱序、重叠、字典形式和坏行）、8 份索引的事件行和分批、10 组完整的写剧本过程（脚本化的假模型按种子回答或报错，C# 回放同样的回答，提问、日志、剧本、缓存和 `剧本.md` 都要逐字相同）。

和 Python 的一处区别：模型的回答里没有“摘要”这一行时，Python 会因为类型错误中断，C# 把它当成空摘要继续。

## 导演审片（多智能体迁移第 3 期）

游戏实况模式、索引完整时，边界精修和切点定稿之间多了“⑤ 导演”，按 Python 的导演流程走：文字审稿 → 复听修复 → 文字和听觉互相触发的自动续审（最多三轮）→ 切点定稿 → 在同一版定稿时间轴上再审文字和听觉，直到两者都不再改动（最多三轮，同一版不审两次）→ 汇总多模态结论 → 审批。

**文字导演**：

1. **剧情审稿**（`director_critic` → `Core.Editing.DirectorCritic`）：给每句标结构角色（开场、目标、过程、解释、结果、收尾），按章节检查故事链（`genre.story_spine_indices` → `Core.Editing.StoryStages`），再查刀口断句、近重复、失败重录、找东西/口水和时长软预算，打 0–100 分并给出“补回/删除”指令；
2. **重建**：规则初剪时按指令逐轮重建，只接受审稿变好的轮次；模型初剪时保留模型的取舍，只处理有证据的局部问题；
3. **局部返工**（`autopilot.direct_text_rework` → `Core.Editing.TextRework`）：每轮把每条严重问题单独试一遍，挑不让结构变差、又能消掉目标问题的那一条执行；新切口交回边界精修。

**听觉导演**（`director_multimodal` → `Core.Editing.DirectorMultimodal`，循环在 `Pipeline.AudioDirector`）：

4. **复听**：每个切口的入点和出点在每条选中音轨上都听（不抽样），预算内再听低置信度词、语义冲突、章节转折和高分句；比较切口前后的真实波形活动和词级时间，说话轨切进字里就要求外扩，游戏轨出点后还有明显音效也外扩，另查保留区间里没声音和数字削波；
5. **修复**：只移动发现所在的那个切口，向外，修完再听；没有词级证据的弱信号修一次不好就降级交给转场，游戏声尾巴修两次不好也交给转场，每个问题最多修三次；
6. **问题台账**（`director_issue_ledger` → `Core.Editing.DirectorIssueLedger`）：同一个问题按切口锚点（跨修复保持身份）或句子识别，完整复检覆盖后才关闭；快照存在 `索引/director_issues/<任务>.json`；
7. **汇总**（`combine_review`）：有对白时文字和听觉各占一半，确认无对白时听觉为主；有否决、严重问题、超过 4 个重大问题、分数低于 55 或证据不全就不通过。结果写进 `index.json` 的 `director_audit` / `director_multimodal_audit` 和剪辑计划；默认不通过也继续出片（日志写明降级），`conf/settings.json` 的 `director_strict=1` 或环境变量 `SMARTCUT_DIRECTOR_STRICT=1` 时停止出片。

golden 测试：`g_director_text.py`（16 份随机索引的阶段标签、软预算、章节故事链、句子兜底分，48 次审稿、32 次重建、32 次局部返工）；`g_director_audio.py`（复听窗口、30 次逐轨波形检查、17 次汇总、6 组台账回放、返工辅助函数）；`g_director_loop.py`（在合成音轨上连续两次调用 Python 真实的 `direct_audio_rework`，时间轴、报告、修复、日志、锚点和台账快照逐项对上；波形指标允许 float32 末位差异）。

**视觉导演**（`visual_critic` → `Core.Editing.VisualCritic`，抽帧在 `Pipeline.VisualReview`）：

8. 每个接缝两侧和成片首尾取帧（接缝和首尾用精确时间点，其余用 2 帧/秒的网格），384 宽、FFmpeg 的 area 缩放；灰度、INTER_AREA 缩小、Canny 边缘和 HSV 直方图按 OpenCV 的整数算法逐步照搬，比较亮度、边缘、颜色跳变，查黑屏或空白帧和跨接缝的重复画面；
9. 结论作为“visual”问题进入台账和多模态汇总。

**长期记忆和经验学习**（`director_memory_store`、`autopilot` 的记忆部分 → `Pipeline.DirectorMemoryStore`、`Pipeline.DirectorLearning`）：

10. SQLite 库（Microsoft.Data.Sqlite），位置和开关按 `conf/director_memory.json`（`Core.Settings.DirectorMemoryConfig`），表结构、观察记录、强化、关系和生命周期和 Python 相同，同一个库两边都能读；
11. 每次导演开始前按素材和模式取出经验，编成指导（听觉守护的阈值、要重点复听的切口）交给听觉导演；结束后写复盘，把这次确认的问题和修复记下来，渲染失败的经验也会匹配回来。

**模型辅助的接缝重选**（`seam_picker`、`longchain` → `Core.Editing.SeamPicker`，模型在 `Pipeline.SeamModel`）：

12. 切点定稿时，每个切口在附近找候选点（电平谷底、音色和波形形状的连续性、句子边缘），把切口前后的台词和文字标记交给导演模型（AI API 的 director 角色，否则本地模型）挑一个，按 0.5 的最低分接受；去掉静音之后不问模型再挑一次（最低分 0.3）；
13. 剪辑计划的 `cut_final` 记下移动、退回和被语义否决的切口数，以及越过保护区的数量。

golden 测试另有：`g_visual.py`（按配方生成的合成画面上逐帧特征、距离和完整审片）、`g_memory.py`（记忆库的每个操作、指导编译、复盘和学习，时钟固定）、`g_seam.py`（候选、轴向评分、谷底吸附、长链提问和判定）以及 `g_pipeline.py` 里开了接缝重选的流水线用例。

和 Python 的区别：章节里每句都是重录信号时，Python 选章节末句会因为空列表报错中断导演，C# 跳过这个锚点继续；Python 的审批在导演、转场、渲染三个阶段各查一次（降级时日志重复三遍），C# 在导演结束时查一次。没有移植视觉大模型复核（VLM）：画面只按上面的确定性指标判断。接缝重选不复用剪辑师已经打开的模型，单独打开导演模型。

## 转场和接缝（多智能体迁移第 2 期）

切点定稿之后多了一个**转场**阶段（Python 的 `⑥ 转场`），出片时按它的结果走：

1. **转场判断**（`autocut.judge_transitions` → `Core.Render.Transitions`）：每个接缝取两侧各 0.1 秒处的一帧，比 HSV 色相×饱和度直方图的相关系数，再看离原片镜头切换点多远、附近有没有人说话。落在镜头切换点上硬切；画面跳得厉害但有台词用 0.22 秒短叠化（声音不叠）；画面跳变又没人声用 0.5 秒交叉叠化；其余硬切；
2. **字边界保护**：短叠化会吃掉下一段开头 0.22 秒，那里有字就改回硬切；
3. **镜头切换点**（`frames.analyze`）：原片按 2 帧/秒、192 宽抽帧，8×8×8 颜色直方图相邻差 ≥0.45 且是局部最大就算一处；结果存在索引目录的 `shot_cuts.json`，Python 版也读这个文件；
4. **接缝音频预检**（`_render_seam_prechecks` → `Core.Render.SeamPrechecks`）：第一条选中音轨解码一次，读每个接缝两侧 0.3 秒。80–800 Hz 背景声差 6 dB 以上的硬切做 150 毫秒声音胶合（画面硬切、声音交叉）；差到 `chapter_card_gap` 时插黑场章节卡（默认关）；两侧高频占比差 0.2 以上时在两段的头尾加搁架 EQ，往中间值靠；
5. **片段编排**（`render()` 第一步 → `Core.Render.RenderLayout`）和**逐段渲染**（`_piece_cmd` → `Core.Render.SegmentCommand`）：有任何叠化或声音胶合时，和 Python 一样退回逐段编码再无损拼接，每段失败重试 2 次、GPU 解码失败立即改软解；只有硬切和章节卡时仍是单输入时间轴。

golden 测试 `g_transitions.py`：43 组直方图距离（OpenCV 的 HSV 换算和归一化逐步照搬，误差 1e-9 以内）、7 组镜头切换、36 组转场判断和 10 组完整的转场阶段（导演指令、字边界保护、日志）、40 组接缝音频预检（整数噪声发生器两边各生成一遍 PCM）、14 组片段编排（片段、时间轴、接缝类型、渲染引擎和日志）、582 条逐段 FFmpeg 命令，都逐字对上 Python。

出片之后的收尾（`bgm.py`、`subtitles.write_ass`、`render()` 的贯穿底噪）：

6. **ASS 字幕**（`Core.Subtitles.AssFile`）：SRT 旁边多写一份 `<名字>_自动剪辑_字幕.ass`，字体、字号、颜色、描边、阴影、位置按 `conf/subtitle_style.json`，分辨率跟成片一致，供后期软件和烧字幕用；
7. **BGM**（`Core.Analysis.BgmMath` + `Media.BgmAttach`）：`conf/settings.json` 的 `bgm` 开着（默认开）且 `conf/bgm.json` 设了曲库目录时，渲染后从曲库挑一首（种子默认是剪辑计划的哈希，Python 的 `random.Random` 在 C# 里按同样的梅森旋转算法重写，同一个种子挑中同一首），按每秒电平找最平稳的一段，拉平曲内起伏、按响度（FFmpeg loudnorm）对齐到 `level_db`，交叉淡化循环铺满成片，淡入淡出后再校一次电平，最后视频流复制、只重编码音频混进去。没设曲库就跳过，和 Python 一样；
8. **贯穿底噪**：`autocut.json` 的 `render.background_track` 设了（默认 -1 关）时，把源片那条音轨循环铺在整片下面。

golden 测试 `g_finish.py`：ASS 的时间码、颜色和 6 份完整文件逐字节相同；57 组种子选曲；8 组每秒电平和 5 种窗口长度；6 组音量拉平、谷底吸附和转场凹陷（float32 误差内）；5 组完整的循环生成（16 位采样最多差 2）；10 条混音命令。

和 Python 的区别：Python 先把帧存成 JPEG 再用 OpenCV 读，C# 让 FFmpeg 直接给原始 BGR 像素，没有 JPEG 压缩这一步，所以实际素材上的直方图距离会有很小的差别；预检里的 FFT 和 numpy 相差在舍入误差内；BGM 的 float32 运算顺序和 numpy 不完全一样，采样可能差一两个单位。导演（第 3 期）给出的转场指令照样交给转场判断。

**烧字幕**（`burn_subs`，默认关；桌面界面上有“把字幕烧进画面”）：`Core.Subtitles.SystemFonts` 读本机字体的名字表，`subtitle_style.json` 里的字体不存在或显示不了中文时换成一个能显示中文的系统字体；字号、描边按 1080p 换算到成片分辨率。单输入时间轴时整片写一份 `timeline.ass` 交给 FFmpeg 的 `ass` 滤镜，逐段渲染时每段写一份自己的 ASS。

**游戏声压低**（`game_audio.py` → `Pipeline.GameAudio`）：`conf/director_memory.json` 的 `game_audio_enabled` 打开时（默认关），混音前只在游戏轨（`game_audio_track`，默认第 1 条）上把高于 −45 dB 的音效段压低 18 dB（35 毫秒渐变），人声轨不动；结果是素材的一份中间副本，按素材缓存。

## 成片复审和逐轨审核（多智能体迁移第 4 期）

出片之后、混 BGM 之前多了交付审核（`Pipeline.DeliveryReview`），顺序和 Python 的 `render()` 收尾相同：

1. **逐轨审核**（`track_audit` → `Core.Editing.TrackAudit`）：混音前每条选中音轨单独查，说话轨查能量断崖又马上回来（切进了字里），其他轨查高出中位电平的突刺，每个问题都归到一条轨上；`paragraph_qc`（`Core.Editing.ParagraphQc`）检查段落是否被切得只剩半句；
2. **成片复审**（`rendered_output_qc` → `Core.Editing.RenderedQc`，探测和解码在 `Pipeline.RenderedReview`）：用 ffprobe 核对成片时长、音视频流，按时间轴挑复审节点，在成片上重新听每个接缝前后的窗口，查切进字里的接缝、半句、电平突变，再加上接缝画面检查；
3. **接缝连续性**（`seam_continuity` → `Core.Editing.SeamContinuity`）：每个接缝的声音和画面连续性打分并汇总；
4. **坐标回执**（`coords_report` → `Core.Editing.CoordsReport`）：按 `conf/coords_matrix.json` 判定每个接缝和片尾，写 `索引/<素材>/coords_report.json`，给出通过与否；
5. 不通过时默认降级继续（日志写明），`director_strict` 时停止交付；混 BGM 之后再复审一次。结果写进剪辑报告和 `<名字>_自动任务.md`。

golden 测试 `g_render_qc.py`：时间轴行、节点挑选、字边界接缝、半句、窗口电平、画面发现、报告收尾、接缝评分、坐标回执和判定矩阵。

和 Python 的区别：`coords_report` 给模型看的时间轴和收件箱文档、安全边、轴向快照和画面补充信息没有移植；BGM 不再依赖 `rendered_review_enabled`（Python 只在打开成片复审时才混 BGM）。

## 桥接收尾和字幕校对（多智能体迁移第 5 期）

原来由 `bridge_worker.py` 在 Python 子进程里做的面板请求全部移到 C#（`Cli.NativeBridgeWorker`、`Pipeline.PrRoutes`）：

- `/view`：读面板发来的序列，配上已有索引和序列字幕缓存，给面板显示（`build_view`），缓存按序列指纹和识别签名判断是否过期；
- `/timeline`：找最近一次剪好的时间轴（`find_latest`）；
- `/step`、`/plan`：PR 里的单步 AI 剪辑和整条 AI 剪辑（`pr_engine`），模型用 AI API 的 editor 角色或本地模型；
- `/transcribe`：独立字幕（`Pipeline.PrTranscription`）。按选中音轨把序列上的片段拼成一条 16 kHz 音轨识别，`Core.Subtitles.CaptionBounds` 把每条字幕的起止移到首尾字附近的波形起落点（最多 0.25 秒），再做上下文校对，写简繁两条字幕轨；
- `/key`、`/focus`：给 Premiere 发快捷键、点时间轴（`Bridge.PremiereKeys`，Win32 窗口消息和鼠标事件）。

**字幕校对**（`proofread.py` → `Llm.Proofreader`）：术语库 `kb/*.txt` 加用户的 `conf/terms.txt`，按读音（`Core.Pinyin`，拼音表来自 pypinyin 0.55.0，MIT，嵌入为 `Resources/pinyin.txt.gz`）挑出每批字幕可能写错的术语，连同上下文交给模型分批校对；`ProofreadRules` 拒绝改人称、数字、标点和长度的修改。独立字幕经过它。

golden 测试 `g_bridge_routes.py`（重建的工作目录上的 `build_view` / `find_latest`、音轨选择、序列时长、音频拼接、`pr_engine` 的提问和结果）和 `g_proofread.py`（术语库读取、候选挑选、提问、解析、接受规则和完整校对）。

和 Python 的区别：读音候选按每个字的第一个读音，不用 pypinyin 的词组表；本地模型校对走对话接口，不用原始补全；独立字幕没有 faster-whisper 的局部重听修复。

## 删除 Python（第 6 期）

全部 Python 代码、`requirements*.txt`、`ci.yml` / `asr-spike.yml` 工作流、golden 生成脚本和语音识别对比工具都已删除；只有 Python 读的配置（`coords.json`、`cut_value.json`、`editor_model.json`、`settings.example.json`、`spec_manifest.json`、`subtitle_styles.json`）一起删掉。桥不再有 Python 退路（`--python`、`--python-edit` 等选项和 `SMARTCUT_BRIDGE` / `SMARTCUT_ANALYZE` / `SMARTCUT_SMART_EDIT` 开关都没有了），桌面程序自己启动桥。语音识别引擎对比的结论留在 `docs/asr-spike.md`。

## 桌面界面（阶段 5）

`SmartCutApp.exe` 和 `smartcut.exe` 一起在 dotnet 工作流的 artifact `smartcut-win-x64` 里。放进 SmartCut 程序目录（或它的 `bin\`、`bin\smartcut\`）运行，程序目录按 `SMARTCUT_HOME`，再往上找第一个带 `conf` 的文件夹。

- 主界面：拖入或选择素材，选剪辑模式、保留比例（15–100%）、音轨（“检测音轨”列出每条的电平，静音轨默认不勾；“自动”= 去掉静音轨）、混成一条还是分轨保留、导出目录（支持 `{素材名}`、`{源目录}`），可另存 FCP7 XML。点“开始剪辑”跑阶段 4 的规则流水线，进度和日志实时显示；缺 FFmpeg 或识别模型会先下载。
- 选择都写回 `conf\settings.json`，字段和 Python 版相同（`keep_ratio`/`cut_level`、`edit_mode`、`autocut_tracks`、`mix_mode`、`out_autocut`）。音轨只存这一处、从 1 数；`smartcut cut` 没给 `--tracks` 时也用它，`mix_mode` 写过时覆盖 `autocut.json` 的 `render.mix_tracks`。
- 索引放 `工作目录\索引\<素材名>`，和 Python 版、PR 智能剪辑共用。
- 设置页：大模型提供方、接口地址、API Key、模型名、超时（和 Python 版共用，校验规则相同）；语音识别模型状态和下载；工作目录。
- API Key 用 Windows DPAPI（当前用户）加密后存在 `llm_api_key_dpapi`，明文 `llm_api_key` 清空。旧版设置页留下的明文 Key 仍然优先。
- 本地模型档位（设置页 → “本地模型档位…”）：移植 `llm_models` / `llm_config`。三个档位（Qwen3 4B / 8B / 14B），按魔搭 → Hugging Face → hf-mirror 的顺序下载，`.part` 断点续传且只从开始它的那个源续（换源就重下），大小和 SHA-256 都对才改名；“使用这个”写 `conf\llm.json`，内容和 Python 的 `select_model` 逐字节相同。用 `nvidia-smi` 读显存，推荐“显存需求 + 1 GB”放得下的最大档位，没有 N 卡推荐快速档。比 Python 多两处：SHA-256 不对的 `.part` 直接删掉（续下去也不会对）；已经下完但没来得及改名的 `.part` 直接校验改名，不再发请求。
- 安装 PR 插件（主界面右上角）：移植 `pr_bridge_installer`。列出当前用户和两个系统 CEP 目录及各自的安装状态，检测已装的 Premiere（注册表和常见目录）；安装时先复制到暂存目录逐文件校验 SHA-256，旧版移到 extensions 外面的 `SmartCut-CEP备份`，切换后再校验一遍，任何一步失败都还原旧版；同一目录加锁防止两个安装同时进行；最后只在当前用户下写 CSXS.8–12 的 `PlayerDebugMode`。Python 的 15 个测试逐条移植，另外让 Python 的 `tree_hashes` 和 C# 对随软件的面板各算一遍哈希比对。
- 和 Python 版的差别：读设置时不认识的键原样保留（Python 只留字符串值），文件整体替换写入；`%变量%` 展开用 Windows 规则。

## 剪辑和出片（阶段 4）

不用大模型的完整流水线：

```
smartcut cut 素材.mkv [--keep 75] [--mode gameplay|general] [--tracks 1,2] [--out 输出目录] [--index 索引目录]
                      [--home SmartCut目录] [--reindex] [--no-render] [--xml]
```

1. **分析**：索引还新鲜（素材身份、识别配置签名都对得上）就复用，否则用 C# 分析器重建；
2. **规则初剪**：保留全部台词，删掉没有台词的长段。多长算“长”跟着保留比例走（`cut_strength.no_dialogue_gap_seconds`：≤40% 删 1.8 秒以上、≤59% 删 2.5 秒、≤84% 删 4 秒、其余 6 秒），两端各留 0.25 秒气口；
3. **边界精修**：逐词时间、所有选中音轨的能量活动、画面变化（`boundary_refiner.refine_spans`）；
4. **切点定稿**：说话轨上的长静音、无对白硬约束、词/句收边、波形边缘吸附、再收词边、对齐帧，最后再做一次无对白遮罩；
5. **转场和出片**：每个接缝判断硬切、短叠化或交叉叠化（见第 2 期）；没有叠化时单输入时间轴，原素材只解码一次，有叠化时逐段编码再拼接；默认 1920 宽，选中音轨混成一条（`conf/autocut.json` 的 `render`），`export_stems` 打开时同时导出每条音轨的 WAV；
6. **BGM、字幕和报告**：有曲库时混入 BGM；`<名字>_自动剪辑_字幕.srt` 和 `.ass`、`<名字>_自动任务.md`；`--xml` 另存一份 FCP7 XML 时间轴，Premiere 用“文件 → 导入”直接打开就是可编辑的剪辑点。

每一步都按 `edit_plan` 的格式把剪辑计划写进 `索引/plans/`，哈希和 Python 的算法一致：同样的素材和设置再跑一次，计划文件完全相同。

**PR 面板的一键智能剪辑**：用 C# 桥时，面板的“完整智能剪辑”默认走这条流水线（初剪交给模型，见阶段 6）。返回的保留段、删除区间、按键序列、工程路径和简繁两条字幕轨与 Python 版格式相同，面板和 host.jsx 不用改。

和 Python 版的区别：

- 没有大模型时 C# 只做“留台词、删空段”；Python 没有大模型时的旧规则剪辑（`apply_cut_level`）还依赖剧本、去重和重录裁决，没有移植。有大模型时两边都用模型剪辑师（见阶段 6）；
- 初剪之后的每一步都是 Python 代码的移植。golden 数据里有测试录音上 Python 的 `_WorkflowRun.refine_boundaries` / `finalize_cut_points` 结果，18 种组合（说话轨、保留比例、音轨选择）C# 都要逐段完全一致；
- 导演审片、接缝重选见第 3 期，成片复审和逐轨审核见第 4 期，字幕校对见第 5 期，转场、声音胶合、章节卡、接缝音色对齐、ASS、BGM、贯穿底噪、烧字幕见第 2 期；
- 渲染时滤镜图写进文件，用 FFmpeg 7.0 起的 `-/filter_complex 文件` 读入（旧的 `-filter_complex_script` 在 `installer.py` 固定的 FFmpeg 版本里已经删掉）。FFmpeg 参数和 Python 逐字相同；区别只是 Python 会先试一下当前 FFmpeg（`ffmpeg_filter_script.py`），PATH 上 7.0 以前的老版本仍用旧写法，C# 只用固定构建，不试。

| Python | C# |
|---|---|
| `edit_plan.py`：规范化 JSON、计划哈希、任务种子、按内容寻址写文件、素材指纹 | `Core.Editing.EditPlan` |
| `autocut.load_conf`、`edit_modes` | `Core.Editing.EditConfig` |
| `audio_evidence_cache.AudioEvidenceCache` | `Media.AudioEvidence` |
| `_WorkflowRun.refine_boundaries` / `finalize_cut_points` / `close_timeline_boundaries` / `waveform_edge_spans` 和索引读取（`words`、`selected_tracks`、`speech_tracks`、`visual_boundaries`） | `Pipeline.CutSteps`、`Pipeline.IndexData` |
| `autocut._single_select_timeline_cmd` 及其辅助函数、`_video_enc_args`、`out_resolution` | `Core.Render.RenderCommand` |
| `autocut.render`（单输入时间轴和逐段渲染）、`_nvenc_ok` | `Media.Renderer` |
| `autocut.judge_transitions`、`_hist_distance`、`seam_shot_gap`、转场阶段的导演指令和字边界保护 | `Core.Render.Transitions`、`Core.Render.FrameHistograms` |
| `frames.shot_boundaries`、`shot_cuts_of`、`_grab_frames`、`index.hwaccel_args` | `Core.Render.FrameHistograms`、`Media.FrameGrabber` |
| `_render_seam_prechecks`、`render()` 的片段编排和时间轴、`_piece_cmd`、`_concat_piece_cmd` | `Core.Render.SeamPrechecks`、`RenderLayout`、`SegmentCommand` |
| `autocut.export_subs`（SRT 和 ASS）、`subtitles.write_ass`、`pr_subtitles.write_editable_tracks` | `Pipeline.SubtitleFiles`、`Core.Subtitles.AssFile` |
| `bgm.attach` 及其辅助函数（选曲、电平曲线、平稳段、拉平、凹陷、循环、校准、混音） | `Core.Analysis.BgmMath`、`Media.BgmAttach`、`Core.PyRandom` |
| `export_xml.build_xml`（Python 文件已删除） | `Core.Premiere.FcpXml` |
| `index.index_freshness` | `Pipeline.IndexFreshness` |
| `pr_workflow.run`、`bridge_worker.smart_edit`、`sync_server.find_index` / `allocate_project_paths` | `Pipeline.PremiereSmartEdit` |
| `autopilot.run_one` 的阶段编排（规则版） | `Pipeline.CutPipeline` |
| `stage.label_sentences`、`genre` 的软预算和章节故事链、`autocut.scores_of` / `fallback_scores` | `Core.Editing.StoryStages` |
| `director_critic`（审稿、重建、review_and_rebuild、target_for_level） | `Core.Editing.DirectorCritic` |
| `_WorkflowRun.apply_text_findings` / `direct_text_rework`、导演阶段的流程 | `Core.Editing.TextRework`、`Pipeline.DirectorRun` |
| `director_multimodal`（复听窗口、逐轨波形检查、证据汇总） | `Core.Editing.DirectorMultimodal` |
| `director_issue_ledger` | `Core.Editing.DirectorIssueLedger` |
| `_WorkflowRun.audio_review` / `direct_audio_rework` / `observe_audio_issues` / `audio_boundary_anchors` / `report_director_issues`，`apply_boundary_findings` / `settle_audio_reports` / `prepare_visual_report` / `audio_issue_key` | `Pipeline.AudioDirector`、`Core.Editing.AudioRework` |
| `visual_critic`、视觉审片的抽帧 | `Core.Editing.VisualCritic`、`Pipeline.VisualReview` |
| `director_memory_store`、`memory_config`、导演的经验指导和复盘 | `Pipeline.DirectorMemoryStore`、`Pipeline.DirectorLearning`、`Core.Settings.DirectorMemoryConfig` |
| `seam_picker`、`longchain`、`brains.text_brain` 的文字标记 | `Core.Editing.SeamPicker`、`Pipeline.SeamModel` |
| `rendered_output_qc`、`track_audit`、`paragraph_qc`、`seam_continuity`、`coords_report`、`render()` 的交付审核 | `Core.Editing.RenderedQc` / `TrackAudit` / `SeamContinuity` / `CoordsReport`、`Pipeline.RenderedReview`、`Pipeline.DeliveryReview` |
| `game_audio`、`subtitles` 的烧字幕和字体查找 | `Pipeline.GameAudio`、`Core.Subtitles.SystemFonts`、`Media.Renderer` |
| `bridge_worker`、`pr_engine`、`sync_server` 的视图和时间轴、独立字幕 | `Cli.NativeBridgeWorker`、`Pipeline.PrRoutes`、`Pipeline.PrTranscription`、`Bridge.PremiereKeys` |
| `proofread`、拼音（pypinyin） | `Llm.Proofreader`、`Core.Pinyin` |

## 素材分析（阶段 3）

`smartcut analyze 文件 --out 索引目录` 替代 `index.py`，写出 `smartcut.material-index` v2（和 Python 版的格式相同，旧索引照常能读）：

- 探测、自动挑说话轨（`probe_tracks` + `pick_audio_stream`）、音量包络和说话段、每秒电平、画面变化；
- 语音识别（默认 SenseVoice，见 `docs/asr-spike.md`），长句按词间停顿拆分，其余说话轨也转写并合并；
- 术语纠错（`conf/asr_terms.txt`、`conf/terms.txt`，和 Python 同样的顺序和规则）、识别证据排序对齐、句子完整度、逐句特征；
- 识别配置签名（`asr_profile`）和素材身份（`source_identity`）与 Python 逐字节一致，所以 Python 版留下的索引仍算新鲜，不会重建。

没有移植、写成空值（下游都能处理）：重听修复、本地模型的语义分析和打分、卡片缩略图、`neutral`、字幕波形微调。

Python 版还在时，CI 里让真正的 Python 代码检查过 C# 写的索引（`index_freshness` 判定“可复用”，`autocut.load_index` 和 `get_segment_evidence` 能读）；现在 `AnalyzerTests` 在测试视频上跑完整分析。

| Python | C# |
|---|---|
| `asr_hints` / `index.asr_profile`：术语表、热词、识别参数、签名 | `Core.Asr.AsrProfile` |
| `media_identity`：三段采样指纹、路径规范化 | `Media.MediaIdentity` |
| `index._split_long_segment` 和识别证据、`looks_like_loop`、`align_segment_evidence`、`sort_segment_evidence_pairs` | `Core.Asr.SegmentEvidence` |
| `fix_names`、`termbase` / `terms` 的明确别名、`proofread` 的规范写法 | `Core.Asr.TermRules` |
| `audio_energy`、`speech_runs`、`_fold_db`、`peak_score`、`normalize_for_asr`、`probe_tracks`、`pick_audio_stream` | `Core.Analysis.AudioAnalysis` |
| `completeness.py`、`seg_feature_rows` | `Core.Analysis.SegmentFeatures` |
| `video_frame_cache.analyze_motion` | `Media.MotionSampler`（时间点一致，数值接近） |
| `index.index_video` 的剪辑路径 | `Analyze.Analyzer` |

## 媒体处理（阶段 3）

`SmartCut.Media` 移植了 Python 里调用 FFmpeg 的部分，传给 FFmpeg 的参数和 Python 逐字相同：

| Python | C# |
|---|---|
| `index.find_ffmpeg` | `Ffmpeg.Find`（另认 `SMARTCUT_FFMPEG` 环境变量和 `smartcut.exe` 旁边的 FFmpeg） |
| `installer.ensure_ffmpeg`：固定的 BtbN 构建，字节数和 SHA-256 都对才解压 | `FfmpegInstaller` |
| `index.probe_streams`：解析 `ffmpeg -i` 的输出，列出每条音轨和视频轨 | `MediaProbe` |
| `autocut.probe_track_levels`：每条音轨在 15%/45%/75% 处取样测电平 | `TrackLevels` |
| `index.extract_audio_wav` / `load_audio_mono16k` / `load_audio_window_mono16k` | `AudioDecoder`（直接读 FFmpeg 的输出，不落临时 WAV） |

命令行：

- `smartcut probe 文件`：列出音轨并测电平，输出 JSON；
- `smartcut ffmpeg`：检查 `bin\ffmpeg.exe`，没有就下载固定版本并校验。

CI 下载 `tools/ci/ffmpeg-pin.json` 里固定的 FFmpeg（有缓存），和程序自己安装的是同一个构建（有测试保证两处一致）。golden 数据里有几段用它生成的测试媒体（多音轨 MKV、中文文件名的 MP4、5.1/7.1 环绕声、无音轨视频等），以及 Python 的探测、电平和解码结果；C# 用同一个 FFmpeg 处理同样的文件，解码出的 PCM 要逐字节相同（比 SHA-256）。

## 已移植（阶段 1：纯算法）

| Python | C# |
|---|---|
| `cut_strength.py` | `CutStrength` |
| `coords.py`：阈值、三段式分级、接缝判定矩阵 | `Editing.Coords` |
| `pr_workflow.py`：保留段规范化、删除区间、面板操作、序列指纹 | `Premiere.PrWorkflow` |
| `sync_server.load_sequence`：解析面板发来的序列文本 | `Premiere.SequenceText` |
| `autocut.py`：区间运算（`subtract`、`keep_segments` 等）、`seam_out_times` | `Editing.AutoCut`、`Render.SequenceTimeline` |
| `autocut.build_sequence_timeline`：多音轨成片时间轴和修订号 | `Render.SequenceTimeline` |
| `silence_trim.py`：长静音、无对白长段 | `Editing.SilenceTrim` |
| `boundary_refiner.py`：能量活动检测、波形边缘吸附、语义段边界修整 | `Editing.BoundaryRefiner` |
| `autopilot._WorkflowRun` 的收边：词级、整句、帧对齐、时间轴修订号、画面边界 | `Editing.SpanGuards` |
| `subtitles.py`：清理、语义断句、换行分页、去重叠、SRT 输出 | `Subtitles.CaptionText`、`Subtitles.Captions` |
| `subtitles.py` / `pr_subtitles.py`：时间轴异常检测、按词裁剪、重映射到成片、语义 cue | `Subtitles.Remap`、`Subtitles.SemanticCues` |
| `pr_subtitles.to_traditional / to_simplified`（OpenCC，词典已嵌入） | `Subtitles.OpenCcConverter` |
| `difflib.SequenceMatcher` | `SequenceMatcher` |
| 原代码依赖的 Python 内置行为：`round()`、`sum()`、浮点数 `repr`、`//` 和 `%`、`json.dumps`、`str` 按码点计长、`\s`/`\w`、`float()/int()`、`ntpath` | `Py`、`PyJson`、`PyText`、`PyObj`、`NtPath` |
