# GitHub 开源发布决定

两位版权所有人已共同确认：项目自有源代码采用 MIT License。根目录已经加入正式 `LICENSE`，源码可以按 MIT 公开到 GitHub。MIT 同时允许第三方商用、修改、分发和闭源二次开发，使用者必须保留版权与许可证声明。

## 1. 项目许可证（已决定）

- 项目自有源代码：MIT License。
- 版权所有人：瓜子神教大主教、不无聊的子枫哥。
- 允许商用、修改、分发和闭源二次开发，要求保留版权与 MIT 许可证。
- DeepSeek、OpenAI Codex 仅作为辅助开发工具列入致谢，不是版权所有人。

## 2. GitHub 发布范围（已确定）

2026-11-30 起发布 C# 版安装包，不再发布 Python 版的源码 ZIP。Python 代码已经全部删除。

- 推送 `v*` 标签后，`.github/workflows/release.yml` 在 GitHub Actions 里构建 `SmartCut-Setup-<版本>.exe`、`SmartCut-PR-Panel-<版本>.zip`、CycloneDX SBOM 和 `SHA256SUMS.txt`，并创建 GitHub Release。
- 安装包带 `SmartCutApp.exe`、`smartcut.exe`（自包含，含 .NET 运行时和 NuGet 依赖）、`conf\`、`kb\`（只有 10 份基础词库）、`pr_bridge\`、`LICENSE.txt`、`THIRD_PARTY_NOTICES_DOTNET.txt` 和 SBOM。
- 安装包不带 FFmpeg、llama.cpp 和任何模型权重。它们在用户电脑上第一次用到时，从上游来源按固定的字节数和 SHA-256 下载。
- 源码仓库排除模型、素材、日志、私人配置、API Key、构建产物、EXE 和个人工作目录。

## 3. 第三方许可证

安装包实际带的 NuGet 依赖由 `tools/release/dotnet-sbom.ps1` 按各包的 nuspec 列出许可证，写进 `THIRD_PARTY_NOTICES_DOTNET.txt` 和 SBOM；没有声明许可证的包会让发布失败，人工核对后写进 `tools/release/dotnet_licenses.json`。编进程序的 OpenCC 词典（Apache-2.0）和 pypinyin 拼音表（MIT）以及运行时下载的组件见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

将来若另行发布带模型、FFmpeg 或 llama.cpp 的离线包，必须按实际载荷重新核对许可证、来源、哈希和源码提供义务，并在干净机器上验证；无法确认时不放进公开发行包。

## 4. 词库

公开仓库和安装包只带项目自编的 `kb/01_*.txt` 至 `kb/10_*.txt`。从第三方模组语言文件生成的派生大词库（`mods_terms.json`、`mods_hint.txt`、`术语_全量.txt`、`术语_键值.json`、`术语_统计.txt`）可能含本机路径，也没有逐模组的再分发授权，不进入仓库。

## 5. 发布门禁

1. [x] 已加入正式 MIT `LICENSE`，并同步 README、NOTICE 和 Premiere 面板署名。
2. [x] 发布前先完整跑 dotnet 工作流（golden 对照和全部测试），不过就不发布。
3. [x] SBOM 和第三方说明由 release 工作流生成，缺许可证声明时发布失败。
4. [ ] 在干净 Windows 10/11 机器完成安装、首次下载和真实 Premiere 版本矩阵的人工验收。

逐项检查见 [RELEASE_CHECKLIST.md](RELEASE_CHECKLIST.md)。
