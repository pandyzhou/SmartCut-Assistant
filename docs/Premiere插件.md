# Premiere 插件

SmartCut 的 Premiere CEP 面板读取当前序列，交给 SmartCut 运行智能剪辑，并生成可继续调整的 PR 时间轴和工程文件。

## 安装

在 SmartCut 主界面右上角点“安装 PR 插件”，打开安装窗口。

窗口会检测已装的 Premiere（Windows 注册表和常见目录），并列出当前用户、系统公共目录和系统 x86 公共目录里的 CEP 插件状态。推荐选“当前用户”，不需要管理员权限；也可以从列表选，或点“浏览…”指定 CEP `extensions` 文件夹。

默认位置是：

```text
%APPDATA%\Adobe\CEP\extensions\com.smartcut.prbridge
```

点“安装 / 更新插件”后，安装器先复制到暂存目录并逐文件校验 SHA-256，再把现有的 `com.smartcut.prbridge` 移到备份位置并切换到新版，切换后再校验一遍。其他插件不受影响。旧插件备份在所选 `extensions` 文件夹的父目录：

```text
SmartCut-CEP备份\com.smartcut.prbridge\时间戳_编号
```

备份位于 CEP 扫描目录之外，避免加载重复插件。任何一步失败都会还原旧插件，窗口日志会显示具体位置。同一个目录同时只能进行一个安装。系统目录提示权限不足时，改用当前用户目录。

安装器只在当前用户下设置 `HKCU\Software\Adobe\CSXS.8` 至 `CSXS.12` 的 `PlayerDebugMode=1`，用于加载这个未签名的 CEP 扩展。它不会关闭 Premiere。

其他安装方式：

- 下载 Release 里的 `SmartCut-PR-Panel-<版本>.zip`，解压出 `com.smartcut.prbridge` 文件夹，放进 CEP `extensions` 目录；
- 在仓库或安装目录里用 PowerShell 脚本安装：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\install_pr_bridge.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\install_pr_bridge.ps1 -TargetRoot 'D:\AdobeCEP\extensions'
```

脚本安装的是同目录 `pr_bridge\` 里的面板，也会校验哈希并备份旧版。

安装后请完全退出并重新启动 Premiere Pro，已打开的 CEP 面板不会自动刷新。

## 本机桥

面板通过 Premiere 桥和 SmartCut 通信。打开 SmartCut 桌面程序时，它会自动在后台启动桥（`smartcut.exe bridge`），日志里显示“Premiere 桥已启动”；关掉桌面程序，桥也随之退出。已经有一个 SmartCut 占着端口时，新的桥直接退出。

不想开桌面程序，也可以在安装目录运行：

```powershell
.\smartcut.exe bridge
```

桥只监听 `127.0.0.1`，默认端口 17890（`--port` 或环境变量 `SMARTCUT_BRIDGE_PORT` 可改）。每次启动都会生成新的随机会话令牌，写入当前 Windows 用户的 `%LOCALAPPDATA%\SmartCut\bridge-session.json`；面板自动读取并随每个请求发送，不需要用户填写，也不会写进日志或仓库。桥拒绝普通网页来源和没有令牌的请求，转写、剪辑、领取方案等有副作用的操作只接受 POST。

桥的请求日志写在 `工作目录\sync_server.log`。

## 版本兼容范围

插件清单允许 PR 2020（内部版本 14.0）及之后仍提供 CEP 的 Premiere 版本加载，最低 CEP/CSXS 运行时为 9.0。声明可加载范围不代表已在每个 Adobe 版本逐一实机验证；只提供 UXP、禁用 CEP 或缺少工程保存/时间轴插入接口的环境不能完成这个流程。

实际执行时按接口能力检测：支持 `Sequence.createCaptionTrack` 时创建两条原生字幕轨；接口缺失或建轨失败时改为导入简繁 SRT，不影响剪辑工程保存。

## 使用步骤

1. 打开 SmartCut，让本机桥运行。
2. 在 Premiere 中打开包含原素材的序列。
3. 打开“窗口 → 扩展（旧版）→ 智能剪辑桥”；部分版本菜单名为“扩展”。
4. 点“读取序列”。
5. 设置内容保留百分比、AI 听音轨和工程音轨模式。
6. 点完整智能剪辑按钮。

面板的完整智能剪辑和桌面程序用同一条剪辑流程：初剪交给设置里的大模型，没有大模型时按规则剪，见 [API 模型配置](API模型.md)。

面板还有“独立字幕转写”：只给当前序列所选音轨生成简繁 SRT，不运行剪辑，不修改时间轴。

## 音轨设置

- “AI 听音轨”决定语音识别和模型判断用哪些源音轨。
- “保留全部原轨”适合继续混音。
- “只保留所选轨”适合明确只交付某些轨道的工程。

## 输出

SmartCut 另存工程，不直接覆盖当前工程：在素材旁的 `导出` 文件夹（写不进时用 `工作目录\PR工程`）里生成 `<素材名>_SmartCut_<时间>_剪辑前备份.prproj` 和 `<素材名>_SmartCut_<时间>_可编辑工程.prproj`。路径会显示在面板日志里。工程里的片段仍可移动、延长、缩短和重新组织。

工程同目录会生成 `_简体中文字幕.srt` 和 `_繁体中文字幕.srt`。支持字幕接口的 PR 会自动创建两条原生可编辑字幕轨；旧版 PR 或建轨失败时，两份 SRT 留在项目面板，面板日志提示兼容模式，可以手动拖进序列。部分成功时，已创建的字幕轨会保留。

请把 `.prproj` 和两份 SRT 放在同一文件夹，并保留原始素材。移动到另一台电脑时一起复制，必要时在 PR 中重新链接媒体。详见 [字幕与工程](字幕与工程.md)。

## 面板文件

正式安装需要 `CSXS/manifest.xml`、`index.html`、`js/main.js`、`js/CSInterface.js` 和 `jsx/host.jsx`。`pr_bridge/native/SmartCutPrCommand.cs` 是早期原生菜单实验的源码，当前面板和桥都不调用它，不需要编译。

## 常见问题

- 面板找不到：确认安装路径、`PlayerDebugMode`，以及 Premiere 是否已完全重启。
- 无法连接：先打开 SmartCut，看日志里有没有“Premiere 桥已启动”；再检查 `127.0.0.1:17890` 是否被安全软件拦截。
- 音轨选择不对：重新读取序列，确认 A1/A2 编号与当前时间轴一致。
- 字幕只出现在项目面板：这是当前 PR 的字幕接口兼容降级，可以手动把简繁 SRT 拖进序列；工程已正常保存。
- 更换软件或插件后仍显示旧界面：检查是否在用户和系统 CEP 目录同时装了不同副本，并完全重启 Premiere。
