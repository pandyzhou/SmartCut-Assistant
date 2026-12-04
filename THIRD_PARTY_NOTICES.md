# Third-Party Notices

SmartCut 智能剪辑助手使用多个第三方项目。本文是摘要，用于发布审计，不替代各项目随附的完整许可证文本。

## 随安装包分发的 NuGet 依赖和 .NET 运行时

`SmartCutApp.exe` 和 `smartcut.exe` 是自包含的单文件程序，里面带 .NET 运行时和 NuGet 依赖（如 Avalonia、sherpa-onnx、Microsoft.Data.Sqlite）。完整清单、版本和许可证由 release 工作流里的 `tools/release/dotnet-sbom.ps1` 生成：

- `THIRD_PARTY_NOTICES_DOTNET.txt`：包名、版本、许可证（附许可证全文），装在安装目录里；
- CycloneDX SBOM：装在安装目录（`SmartCut-dotnet.cdx.json`），也作为附件放在每个 Release 里。

没有在 nuspec 里声明许可证的包，人工核对后写进 `tools/release/dotnet_licenses.json`。

## 编进程序的数据

| 组件 | 用途 | 许可证 | 位置 |
| --- | --- | --- | --- |
| OpenCC 词典 | 简繁转换 | Apache-2.0 | `dotnet/src/SmartCut.Core/OpenCC/`（附 `LICENSE.txt` 和 `NOTICE.txt`） |
| pypinyin 0.55.0 的拼音表 | 字幕校对里的同音字检查 | MIT | `dotnet/src/SmartCut.Core/Resources/pinyin.txt.gz`，由 pypinyin 的 `pinyin_dict` 逐行转换 |

## 第一次用到时从上游下载的组件

这些组件不随安装包分发，程序按固定的地址、字节数和 SHA-256 下载，不对就不用。

| 组件 | 用途 | 来源 | 许可证 |
| --- | --- | --- | --- |
| FFmpeg（BtbN 构建 `win64-gpl`） | 音视频探测、解码、渲染和混音 | GitHub `FFmpeg-Builds/FFmpeg-Builds` 的固定 autobuild | GPL |
| SenseVoice Small（int8，sherpa-onnx 导出） | 语音识别 | Hugging Face `csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17`（备用 hf-mirror） | FunASR 模型许可 1.1：可免费使用和分享，须保留来源、作者和模型名 |
| Silero VAD（sherpa-onnx 提供的 `silero_vad.onnx`） | 语音识别前的分句 | GitHub `k2-fsa/sherpa-onnx` 的 `asr-models` 发布 | 以上游项目页面为准 |
| llama.cpp（b12559） | 运行本地大模型（llama-server） | GitHub `ggml-org/llama.cpp` 的发布；有 NVIDIA 显卡时另下 CUDA 版和 CUDA 运行库 | llama.cpp 为 MIT；CUDA 运行库以上游发布页为准 |
| Qwen3 GGUF 模型（4B / 8B / 14B） | 本地大模型 | 魔搭、Hugging Face 或 hf-mirror | Apache-2.0 |

模型有各自的模型许可、可接受使用政策和再分发限制。将来若发布带模型或 FFmpeg 的离线包，必须逐个确认上游页面的许可条款，并按 FFmpeg 的 GPL 要求提供许可证文本和源代码获取方式。

## API 服务

API 服务商（OpenAI、DeepSeek、阿里云、硅基流动、Moonshot、智谱、Anthropic、Google 等）不随本项目分发；使用者需自行遵守各服务条款。
