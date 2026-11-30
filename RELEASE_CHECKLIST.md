# Release Checklist

发布由推送 `v<版本号>` 标签触发，`.github/workflows/release.yml` 自动构建安装包、面板 zip、SBOM 和 `SHA256SUMS.txt` 并创建 GitHub Release，详见 [C# 版说明](dotnet/README.md) 的“发布”一节。打标签前后按下面检查。

## 打标签前

- [ ] `main` 上最新提交的 CI 和 dotnet 工作流都是绿的（golden 对照和全部测试通过）。
- [ ] 在 Actions 里手动运行一次 release 工作流（只出 artifact、不发布），下载安装包试装。
- [ ] 公开源码不含 `conf/settings.json`、API Key、私人素材、日志或开发者绝对路径；仓库仅提供 `conf/settings.example.json`。
- [ ] 公开源码只含 `kb/01_*.txt` 至 `kb/10_*.txt`，不含 `mods_terms.json`、`mods_hint.txt`、`术语_全量.txt`、`术语_键值.json`、`术语_统计.txt`。

## 安装包验证

- [ ] 在干净的 Windows 10/11 用户上安装，不需要管理员权限，桌面快捷方式名称正确。
- [ ] 第一次用到时 FFmpeg、语音模型和本地大模型能下载并通过校验；断网时的提示可理解。
- [ ] API Key 不出现在状态栏、日志、异常摘要和截图中。
- [ ] 卸载后不残留程序文件，用户设置按预期保留或删除。

## 产品验证

- [ ] 单素材和批量队列完成。
- [ ] 内容保留百分比实际进入模型和最终定稿。
- [ ] 多音轨选择正确。
- [ ] 普通视频、SRT/ASS、Premiere 工程分别验证。
- [ ] Premiere 工程可继续编辑，备份未覆盖原工程。
- [ ] Premiere 插件在完全重启后正常加载。
- [ ] 本地模型和至少一个 API 提供方完成冒烟测试。

## 发布后

- [ ] Release 里有安装包、面板 zip、SBOM 和 `SHA256SUMS.txt`，校验和与文件一致。
- [ ] Release 说明列出的改动无误；带 `-` 的版本号被标成预发布。
