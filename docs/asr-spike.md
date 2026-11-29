# 语音识别引擎对比（C# 版阶段 3）

2026-11-29 在 GitHub Actions 里跑的 `asr-spike` 工作流（运行编号 46228403465），工具在 `tools/asr_spike/` 和 `dotnet/tools/AsrSpike/`。

## 怎么测的

- **录音**：FLEURS 普通话测试集（google/fleurs `cmn_hans_cn`，CC-BY-4.0）随机挑 57 句不同的朗读句子，拼成一段 11.4 分钟的长录音，句间停顿 0.35～3 秒（停顿里垫了 -70 dB 的底噪）。每句开口、收声的时间按能量判断，作为时间基准。
- **机器**：GitHub 的 Windows 4 核 CPU，不用显卡，4 线程。
- **现有 Python 版（基线）**：直接调用 `index.transcribe`，和软件里一样：先用 `normalize_for_asr` 拉齐音量，`asr_profile` 的提示词、热词、beam 5，faster-whisper 自带的 Silero VAD，词级时间戳。只比第一遍识别，不含之后的重听修复。
- **C# 候选**：同一个 Silero VAD（参数和 faster-whisper 的设置一致）切成不超过 28 秒的块，再逐块识别。
  - whisper.cpp（Whisper.net 1.9.1）：q5_0 量化，提示词和 beam 与基线相同，DTW 时间戳；
  - SenseVoice Small、Paraformer-zh、FireRedASR2-AED（sherpa-onnx 2.0.3，int8）。
- **打分**：
  - 字错率：先统一规范化（NFKC、繁转简、小写、阿拉伯数字写成汉字数字、去标点空格），整段对齐一次，再按句子归账；
  - 句首、句尾误差：每句识别结果第一个字的开始、最后一个字的结束，和实际开口、收声的时间差；
  - “停顿里多出的字”：离任何一句话都超过 0.3 秒的识别结果，多半是凭空编出来的。

## 结果

| 引擎 | 字错率 | 字错率（不含数字的句子） | 句首误差 中位/P90 | 句尾误差 中位/P90 | 漏句 | 停顿里多出的字 | 速度（处理时长÷音频时长） | 内存峰值 |
|---|---|---|---|---|---|---|---|---|
| whisper.cpp large-v3 q5_0 | **6.97%** | **5.69%** | 60 / 468 ms | 50 / 434 ms | 0 | 0 | 4.316 | 2447 MB |
| faster-whisper large-v3（现有，int8） | 7.32% | 6.66% | 290 / 390 ms | 90 / 630 ms | 0 | 8 | 0.887 | — |
| SenseVoice Small int8 | 7.37% | 6.82% | **40** / 414 ms | 430 / 498 ms | 0 | **0** | **0.015** | 521 MB |
| faster-whisper large-v3-turbo（现有，int8） | 7.72% | 7.46% | 260 / 528 ms | 50 / 266 ms | 0 | 4 | 0.289 | — |
| whisper.cpp large-v3-turbo q5_0 | 7.86% | 6.82% | 140 / 582 ms | 230 / 478 ms | 0 | 0 | 3.048 | 1216 MB |
| FireRedASR2-AED int8（没有逐字时间） | 8.26% | 6.09% | 360 / 398 ms | 490 / 538 ms | 4 | 184 | 0.522 | 1734 MB |
| Paraformer-zh int8 | 8.81% | 6.50% | 30 / 464 ms | 70 / 260 ms | 0 | 2 | 0.013 | 468 MB |

参考文字 2009 个字，字错率差 0.05 个百分点大约就是一个字。FireRedASR2 没有逐字时间，只能用语音块的起止计时，所以它的时间误差、漏句和“停顿里多出的字”主要是计分方式造成的，不能直接比。

## 结论：C# 版默认用 SenseVoice

计划里的验收标准是：字错率不高于基线、词边界中位误差 ≤ 50 ms、能在 CPU 上跑。没有哪个引擎在 CPU 上三条全满足。

- **SenseVoice**：
  - 字错率和现有版本几乎一样（7.37% 对 7.32%，差一个字）；
  - 在 CPU 上快约 60 倍，一小时的素材大约一分钟转完；
  - 句首时间最准；没有在停顿里编字，非自回归模型本来就不会出现 Whisper 那种复读和“感谢观看”；
  - 模型 239 MB，内存 0.5 GB。
  - 短板：
    - 句尾时间是 VAD 判断的收声点，偏晚约 0.4 秒。接下来用阶段 1 已经移植的波形边缘吸附（`BoundaryRefiner`）修正；
    - 不支持提示词和热词。游戏术语靠识别后的术语纠错（`conf/terms.txt`）补。
- **whisper.cpp large-v3**：字错率最好、时间也准，但 CPU 上比音频慢 4 倍以上，只适合有显卡的电脑。以后作为“高精度（需要显卡）”选项接入 Whisper.net 的 CUDA 或 Vulkan 运行库。
- **其余几个**不选：
  - faster-whisper 只能在 Python 里用；
  - whisper.cpp turbo 在 CPU 上同样太慢；
  - Paraformer 字错率高；
  - FireRedASR2 没有逐字时间，而且慢。

## 局限

- FLEURS 是标准普通话朗读，和游戏实况解说（口语、术语、背景游戏声）差别很大。上线前应该用几段真实素材再比一次，尤其是术语多的段落。
- 只测了 CPU。
- whisper.cpp 是逐块识别，每块都要按 30 秒窗口编码，块越多越吃亏。faster-whisper 是把语音拼起来连续识别。真要用 whisper.cpp，应该改成同样的拼接方式。
- 时间基准来自能量检测，本身有几十毫秒的误差。

## 许可

| 组件 | 许可 |
|---|---|
| sherpa-onnx | Apache-2.0 |
| SenseVoice / Paraformer 模型 | FunASR 模型开源协议 1.1：可以免费使用、修改、分发，要注明来源和作者、保留模型名 |
| Whisper 模型 | MIT |
| FireRedASR | Apache-2.0 |
| FLEURS | CC-BY-4.0 |

## 重跑

在 Actions 页面手动运行 `asr-spike`（可以改录音分钟数）。表格出现在运行摘要里，`asr-report` artifact 里有完整的 JSON 和每个引擎的原始输出。
