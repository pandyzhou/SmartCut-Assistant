# SmartCut 智能剪辑助手

SmartCut 是面向长视频、录播和游戏实况的 Windows 智能剪辑工具。它分析对白、停顿、音轨电平和画面变化，自动剪出可直接观看的成片和字幕；配合 Premiere 面板，也可以把剪辑结果写成可继续编辑的 Premiere 工程。

软件用 C#（.NET 10）编写，桌面界面用 Avalonia。版本号以 GitHub Release 的标签为准。

## 当前能力

- 按百分比（15%～100%）控制内容保留量，自动删掉没人说话的长段。
- 切点按字、整句、音频波形和画面帧收边，减少切半句话和吞尾音。
- 支持多音轨：先测每条音轨的电平，静音轨默认不选；成片可以把选中的音轨混成一条，也可以分轨保留。
- 初剪交给大模型：可以用本机的 Qwen3 模型（4B、8B、14B 三档选一档），也可以接 OpenAI、DeepSeek、通义千问、硅基流动、Moonshot、智谱、Ollama/vLLM、Claude、Gemini 或自定义 OpenAI 兼容接口。都没有时按规则剪：保留全部台词，只删无对白长段。
- 输出成片、SRT 和 ASS 字幕、任务报告；可选另存 FCP7 XML 时间轴，可选把字幕烧进画面。
- Premiere 面板一键智能剪辑：另存可编辑的 `.prproj` 工程，并生成简体、繁体两份字幕。
- 语音识别用 SenseVoice（sherpa-onnx），在本机运行。

## 安装

从 GitHub Release 下载 `SmartCut-Setup-<版本>.exe` 运行即可：

- 装到当前用户的 `%LOCALAPPDATA%\Programs\SmartCut`，不需要管理员权限；
- FFmpeg 和语音识别模型在第一次用到时自动下载，按固定的字节数和 SHA-256 校验；
- 本地大模型和 llama.cpp 运行库在“设置 → 本地模型档位…”里按需下载；
- Premiere 面板在程序里点“安装 PR 插件”自动安装。

详细说明见 [安装指南](docs/安装指南.md)。

## 基本使用

1. 打开 SmartCut，把视频拖进窗口，或点“选择素材”。
2. 选剪辑模式、保留比例和音轨，设好导出目录。
3. 点“开始剪辑”，等进度条走完，点“打开成片位置”。

想在 Premiere 里继续修改，用 Premiere 面板，见 [Premiere 插件](docs/Premiere插件.md)。

## 文档

- [安装指南](docs/安装指南.md)
- [Premiere 插件](docs/Premiere插件.md)
- [API 模型配置](docs/API模型.md)
- [字幕与工程](docs/字幕与工程.md)
- [故障排查](docs/故障排查.md)
- [开发与构建](docs/开发与构建.md)
- [C# 代码说明](dotnet/README.md)
- [贡献指南](CONTRIBUTING.md)
- [安全政策](SECURITY.md)
- [更新记录](CHANGELOG.md)
- [开源发布说明](OPEN_SOURCE_DECISIONS.md)
- 使用说明：[简易版](使用说明-简易版.txt)、[全版](使用说明.txt)

## 隐私与密钥

默认用本地模型，素材和台词都在本机处理。切换到 API 后，完成任务需要的文字和结构化证据会发给所选服务商，不上传整段音视频。

API Key 用 Windows DPAPI（当前用户）加密后存在 `conf\settings.json`，界面用密码框，日志里看不到 Key。不要提交这个文件，仓库的 `.gitignore` 已经忽略它。没有这个文件时程序用默认值，保存设置时自动创建。

## 编译和测试

编译、测试和安装包都只在 GitHub Actions 里做，本地不需要、也不要编译：

- `.github/workflows/dotnet.yml`：每次推送和 PR 都编译、跑全部测试，再发布单文件的 `smartcut.exe` 和 `SmartCutApp.exe`；
- `.github/workflows/release.yml`：推送 `v*` 标签时打安装包并创建 GitHub Release。

细节见 [开发与构建](docs/开发与构建.md) 和 [C# 代码说明](dotnet/README.md)，发布前按 [RELEASE_CHECKLIST.md](RELEASE_CHECKLIST.md) 检查。

公开仓库和安装包只带 `kb/01_*.txt` 至 `kb/10_*.txt` 的项目基础词库。从第三方模组生成的大型词库可能含私人路径，也没有完整的再分发授权，默认排除。

## 授权说明

本项目自有源代码采用 [MIT License](LICENSE) 开源。MIT 允许使用、复制、修改、发布、分发、再许可和销售，但必须保留版权与许可证声明。第三方组件继续遵守各自许可证，摘要见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)；安装包实际带的 NuGet 依赖和许可证见安装目录的 `THIRD_PARTY_NOTICES_DOTNET.txt` 和每个 Release 附带的 CycloneDX SBOM。

源码仓库不包含 EXE、模型、素材、日志、用户设置和工作目录。

## 版权与贡献

Copyright © 2026 瓜子神教大主教、不无聊的子枫哥

版权所有人：瓜子神教大主教、不无聊的子枫哥。

- 软件初版、创意提供：[瓜子神教大主教](https://space.bilibili.com/4445859/dynamic)
- 后续全功能完善、所有剪辑模型结构提供者：[不无聊的子枫哥](https://space.bilibili.com/263271191)
- AI辅助开发：DeepSeek、OpenAI Codex

AI 仅列为辅助开发工具，不作为版权所有人。完整声明见 [NOTICE.md](NOTICE.md)。
