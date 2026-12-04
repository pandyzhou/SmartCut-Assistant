# 参与 SmartCut 开发

感谢参与 SmartCut 智能剪辑助手。提交代码前请先阅读 [开发与构建](docs/开发与构建.md)、[C# 代码说明](dotnet/README.md)、[安全政策](SECURITY.md) 和 [行为准则](CODE_OF_CONDUCT.md)。

## 开发环境

项目面向 Windows 10/11，代码是 C#（.NET 10），解决方案是 `dotnet/SmartCut.slnx`，.NET SDK 版本由 `dotnet/global.json` 固定。

编译、测试和打包只在 GitHub Actions 里做：推送分支或开 PR 后，`.github/workflows/dotnet.yml` 会编译解决方案、跑全部测试，再发布 `smartcut.exe` 和 `SmartCutApp.exe`，在运行页面的 artifact `smartcut-win-x64` 里下载试用。本地不需要、也不要编译。

模型、FFmpeg、Premiere、API Key 和私人素材不要提交到仓库。个人配置保存在 `conf/settings.json`，该文件已被忽略；没有它时程序用内置默认值。

## 提交问题

Bug 报告请包含：

- SmartCut 版本、Windows 和 Premiere 版本；
- 使用本地模型还是 API，模型名称及保留比例；
- 入口（桌面程序、命令行或 Premiere 面板）、音轨选择、素材时长和可复现步骤；
- 脱敏日志，以及问题发生的源时间和输出时间；
- 期望结果与实际结果。

不要上传 API Key、未获授权的素材、完整私人日志或含个人路径的配置文件。字幕、切点问题优先附 10～30 秒的最小可公开样例，或只提供精确时间点和截图。

## 代码修改

1. 一个变更只解决一个清晰问题，避免同时重写模型、字幕和工程格式。
2. 复用现有的输出合同、时间坐标、缓存和边界判据，不在界面里复制业务逻辑。界面代码在 `SmartCut.App`，剪辑流程在 `SmartCut.Pipeline`，纯算法在 `SmartCut.Core`。
3. 源素材时间、Premiere 序列时间和成片时间必须使用明确字段，并在边界处转换。
4. 新功能必须补充覆盖真实风险的自动化测试（`dotnet/tests/SmartCut.Tests`）；不要删除或放宽测试来隐藏失败。golden 测试对照的是仓库里固定的参考数据，不要为了让测试通过去改参考数据。
5. 修改字幕时禁止静默删字、概括、改数字、人称、标点或新增省略号。
6. 修改 Premiere 集成时保留原工程和备份，不接受覆盖用户工程的默认行为。

## 验证

推送后看 dotnet 工作流的结果：编译和全部测试都要通过。

与模型、FFmpeg 或 Premiere 相关的变更，还要说明人工验证用的素材、版本、结果和没覆盖的范围。编译或模拟测试通过不能写成真实剪辑效果已经验证。

## Pull Request

PR 描述应列出根因、修改文件、CI 结果、兼容性影响、人工验证及回滚方式。界面变化附截图；字幕或切点变化附精确时间点。提交前确认没有包含密钥、大型模型、素材、日志、构建产物或本机绝对路径。

本项目以 `LICENSE` 中的 MIT License 发布。提交贡献即表示你有权提供该内容，并同意项目按 MIT License 分发你的贡献。
