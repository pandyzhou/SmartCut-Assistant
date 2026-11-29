# SmartCut 的 C# 版本

这里是把 SmartCut 从 Python 逐步迁到 C#（.NET 10）的代码。仓库根目录的 Python 版本照常工作；C# 一块一块接管，每一步软件都能用。

## 目录

| 目录 | 内容 |
|---|---|
| `src/SmartCut.Core` | 纯算法和数据格式。数字、文本和哈希与 Python 版逐字节一致 |
| `src/SmartCut.Cli` | `smartcut.exe` 命令行入口 |
| `tests/SmartCut.Tests` | xUnit 测试；golden 测试拿 Python 的实际输出逐项对照 |

## 编译和测试只在 GitHub Actions 里做

工作流 `.github/workflows/dotnet.yml` 分三步：

1. **golden**：在 Windows 上运行 `tools/golden/run_all.py`，把 Python 函数的输出写成 JSON；
2. **test**：编译解决方案，运行测试，和 golden 逐项比对；
3. **publish**：发布自包含的单文件 `smartcut.exe`（win-x64），在运行页面的 artifact 里下载。

本地不需要、也不要编译。

## golden 测试

`tools/golden/g_<模块>.py` 调用 Python 函数，记录输入和输出；C# 测试读这些 JSON，用同样的输入调用移植后的代码，要求结果完全相同（浮点数按位比较）。数据每次都在 CI 里从当前的 Python 代码现场生成，不提交进仓库。

## Premiere 桥（阶段 2）

`smartcut.exe bridge` 替代 `sync_server.py`，接口完全相同，PR 面板和 host.jsx 不用改：

- 会话文件、令牌校验、来源检查、音轨设置、序列接收、请求日志、F9 热键由 C# 处理；智能剪辑任务的状态、日志、指纹冻结和交付核对也在 C# 里；
- 转写、旧的单步 AI 剪辑、发按键、点时间轴，以及智能剪辑的实际计算，暂时由 `bridge_worker.py` 在 Python 里完成，每个请求一个子进程；
- 默认仍用 Python 桥。设环境变量 `SMARTCUT_BRIDGE=dotnet`，并把 `smartcut.exe` 放到 `bin\smartcut\`（或用 `SMARTCUT_BRIDGE_EXE` 指定路径），SmartCut 启动时就改用 C# 桥；找不到时自动退回 Python 桥。

CI 里有一个对拍测试：同时启动 `sync_server.py` 和 C# 桥，发同一组请求，要求状态码、响应头、JSON 和写出的文件完全一致。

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
