# Release Checklist

发布由推送 `v<版本号>` 标签触发（如 `v2.0.0`；带 `-` 的如 `v2.0.0-preview.1` 发成预发布）。`.github/workflows/release.yml` 先完整跑一遍 dotnet 工作流，不过就不发布；通过后构建安装包、面板 zip、SBOM 和 `SHA256SUMS.txt`，并创建 GitHub Release，详见 [C# 代码说明](dotnet/README.md) 的“发布”一节。打标签前后按下面检查。

## 打标签前

- [ ] `main` 上最新提交的 dotnet 工作流是绿的（golden 对照和全部测试通过）。
- [ ] 在 Actions 里手动运行一次 release 工作流（填一个版本号，只出 artifact、不发布），下载安装包试装。
- [ ] 新加的 NuGet 包都声明了许可证；没有声明的包会让发布失败，人工核对后写进 `tools/release/dotnet_licenses.json`。
- [ ] 公开源码不含 `conf/settings.json`、API Key、私人素材、日志或开发者绝对路径。
- [ ] 公开源码只含 `kb/01_*.txt` 至 `kb/10_*.txt`，不含 `mods_terms.json`、`mods_hint.txt`、`术语_全量.txt`、`术语_键值.json`、`术语_统计.txt`。

## 安装包验证

- [ ] 在干净的 Windows 10/11 用户上安装，不需要管理员权限，开始菜单和桌面快捷方式名称正确。
- [ ] 第一次用到时 FFmpeg 和语音识别模型能下载并通过校验；“本地模型档位”里能下载运行库和模型；断网时的提示可理解。
- [ ] 打开程序后 Premiere 桥自动启动（日志里有“Premiere 桥已启动”）。
- [ ] API Key 不出现在状态栏、日志、异常摘要和截图中。
- [ ] 覆盖安装新版本后，`conf\terms.txt`、`conf\asr_terms.txt`、`conf\llm.json` 和 `conf\settings.json` 保持不变。
- [ ] 卸载后程序文件、`bin\` 和 `logs\` 被删除，`models\`、`conf\settings.json` 和 `工作目录\` 保留。

## 产品验证

- [ ] 桌面程序剪完一条素材，成片、SRT/ASS 和任务报告齐全。
- [ ] 保留比例实际进入初剪和最终定稿。
- [ ] 多音轨选择正确，“混成一条”和“分轨保留”都对。
- [ ] 勾选时 FCP7 XML 能在 Premiere 里导入，烧字幕能正常显示中文。
- [ ] Premiere 面板完整智能剪辑：工程可继续编辑，备份未覆盖原工程，简繁字幕正确。
- [ ] Premiere 插件在完全重启后正常加载。
- [ ] 本地模型和至少一个 API 提供方完成冒烟测试。

## 发布后

- [ ] Release 里有安装包、面板 zip、SBOM 和 `SHA256SUMS.txt`，校验和与文件一致。
- [ ] Release 说明列出的改动无误；带 `-` 的版本号被标成预发布。
