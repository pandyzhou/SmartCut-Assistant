# API 模型配置

默认提供方是“本地模型”，不会调用外部模型接口。在主界面右上角“设置”的“智能剪辑模型”一栏可以切换为 API。

## 初剪交给谁

- 选了 AI API：初剪交给 API。
- 选“本地模型”：llama.cpp 运行库和所选档位的模型都已下载，就用本地模型；缺任何一样，就按规则剪（保留全部台词，只删无对白长段），并在日志里说明。
- 用 API 时出错直接报错，不会偷偷换成本地模型或规则。

命令行 `smartcut cut` 的 `--editor rule` 总用规则，`--editor model` 没有可用模型时报错。

## 本地模型只选一个

在“设置 → 本地模型档位…”里有三档：快速档 Qwen3-4B、均衡档 Qwen3-8B（默认）、大理解档 Qwen3-14B。选一档点“下载”，下完点“使用这个”，选择写进 `conf\llm.json`。窗口会用 `nvidia-smi` 读显存，推荐放得下的最大档位；没有 NVIDIA 显卡时推荐快速档。

模型按魔搭 → Hugging Face → hf-mirror 的顺序下载，`.part` 文件可以断点续传，大小和 SHA-256 都对才算下完。

本地模型跑在 llama.cpp（b12559）的 llama-server 里。同一个窗口里点“下载运行库”，或在命令行运行 `smartcut llm setup`，装到 `bin\llama\`。有 NVIDIA 显卡时下载 CUDA 版，没有时只下 CPU 版。

## 配置字段

保存在 `conf\settings.json`：

| 字段 | 配置键 | 说明 |
| --- | --- | --- |
| 提供方 | `llm_provider` | 本地或具体 API 服务 |
| 接口地址 | `llm_api_base_url` | 选提供方时自动填默认地址，可以手动改 |
| API Key | `llm_api_key_dpapi` | 用 Windows DPAPI（当前用户）加密后保存；部分本地兼容服务可留空 |
| 模型名 | `llm_api_model` | 服务商实际的模型 ID |
| 请求超时 | `llm_api_timeout` | 5～600 秒，默认 120 秒 |

接口地址必须以 `http://` 或 `https://` 开头，不合规时设置不会保存。

## 支持的预设

本地模型、OpenAI 兼容 · 自定义、OpenAI、DeepSeek、通义千问（DashScope）、硅基流动、Moonshot / Kimi、智谱 GLM、Ollama / vLLM、Anthropic Claude、Google Gemini。

预设只负责填常见地址，模型名和账号权限以服务商控制台为准。私有网关或反向代理可以直接改接口地址。例如 DeepSeek 的模型名可以填 `deepseek-chat`；Ollama 填本机已经拉取的模型名。

客户端支持 OpenAI 兼容、Anthropic、Gemini 三种协议，保留各家的路径（如智谱的 `/api/paas/v4`、通义千问的 `compatible-mode/v1`）。不能填网页聊天地址。

## 输出合同

API 收到的是角色提示和本次任务的输出合同，不是本地模型的提示词。程序校验事件 ID、时间范围和输出字段：回答不合合同时把原因告诉模型再答一次，还不合就报错。

模型剪辑师只能写当前批次的事件 ID，由程序换算成秒，并按保留比例的台词预算封顶。

切换服务商、模型或接口配置后，索引里记录的大模型后端签名会变，剧本和索引会重建，不复用另一个后端的结果。

媒体解码、语音识别、波形和画面分析、切点收边和出片都在本机完成，所以 API 模式也需要 FFmpeg 和语音识别模型；本地大模型和 llama.cpp 运行库则不是必需的。

## 连接失败时

先核对模型 ID、接口地址、Key 权限与账户额度。401/403 通常与鉴权有关，404 常见于地址或模型不存在，400 表示服务商不接受本次请求。网络错误和 429/5xx 会重试一次，仍失败就报错。

界面和 `logs\ai-api.log` 给出脱敏后的错误。自定义请求头可以写在 `conf\llm.json` 的 `api.headers`、`conf\settings.json`，或环境变量 `SMARTCUT_AI_HEADERS`（JSON 对象），按这个顺序合并。环境变量 `SMARTCUT_AI_PROVIDER`、`SMARTCUT_AI_BASE_URL`、`SMARTCUT_AI_API_KEY`、`SMARTCUT_AI_MODEL`、`SMARTCUT_AI_TIMEOUT` 优先于本机设置，便于不把 Key 写进配置文件。

## 安全说明

- Key 用 Windows DPAPI 加密，只有当前 Windows 用户能解开；换电脑或换用户后要重新填写。
- 出错信息和日志里看不到 Key、自定义请求头的值和网址里的账号密码。
- `conf/settings.json` 已加入 `.gitignore`。
- 公开错误报告前，仍应检查日志和截图里有没有自定义接口的敏感查询参数。

## 数据范围

发给 API 的是文字和结构化素材证据，包括台词、时间轴事件和本地提取的音画特征，不上传整段视频或音频。涉及隐私素材时请用本地模型或自建服务，并阅读服务商的数据政策。
