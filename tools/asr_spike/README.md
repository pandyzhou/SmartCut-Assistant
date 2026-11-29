# 语音识别引擎对比（C# 版阶段 3）

在 GitHub Actions 里手动运行 `asr-spike` 工作流，比较几种语音识别引擎在中文上的表现，结论写在 `docs/asr-spike.md`。

1. `prepare.py`：从 FLEURS 普通话测试集（CC-BY-4.0）随机挑不重复的句子，拼成一段约 10 分钟、句间有已知停顿的长录音，记下每句的位置、说话的起止（按能量判断）和原文。
2. 各引擎分别识别：
   - `run_faster_whisper.py`：现在的 Python 版，直接调用 `index.transcribe`，参数和软件里一样；
   - `dotnet/tools/AsrSpike`：C# 候选。whisper.cpp（Whisper.net）、SenseVoice / Paraformer / FireRedASR（sherpa-onnx）。都用同一个 Silero VAD 切块，参数和 faster-whisper 的设置一致。
3. `evaluate.py`：统一打分。

## 引擎输出的格式

```json
{
  "engine": "显示名", "model": "模型", "threads": 4,
  "load_seconds": 12.3, "decode_seconds": 456.7, "peak_memory_mb": 4321,
  "segments": [
    {"start": 1.0, "end": 5.0, "text": "识别出的文字",
     "words": [{"start": 1.02, "end": 1.31, "text": "识别"}]}
  ],
  "error": "只在失败时出现"
}
```

时间都是长录音里的秒数。没有逐字时间的引擎，`words` 为空，计分时用整段的起止。

## 指标

- **字错率**：先统一规范化（NFKC、繁转简、小写、阿拉伯数字写成汉字数字、去掉标点和空格），整段录音对齐一次，再按句子归账。另给“不含数字的句子”的字错率，排除数字写法不同的影响。
- **句首、句尾误差**：每句识别结果里第一个字的开始、最后一个字的结束，和这句话实际开口、收声时间的差，取中位数和 P90。
- **漏掉的句子**、**停顿里多出的字**（离任何一句话 0.3 秒以上的识别结果，多半是凭空编出来的）。
- **速度**：处理时长 ÷ 音频时长（越小越快），以及加载时间和内存峰值。都在 GitHub 的 4 核 CPU 上测，不用显卡。
