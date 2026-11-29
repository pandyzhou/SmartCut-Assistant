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

## 已移植

| Python | C# |
|---|---|
| `cut_strength.py` | `CutStrength` |
| `pr_workflow.py`：保留段规范化、删除区间、面板操作、序列指纹 | `Premiere.PrWorkflow` |
| `sync_server.load_sequence`：解析面板发来的序列文本 | `Premiere.SequenceText` |
| 原代码依赖的 Python 内置行为：`round()`、浮点数 `repr`、`json.dumps`、`str.splitlines/strip`、`float()/int()`、`ntpath` | `Py`、`PyJson`、`NtPath` |
