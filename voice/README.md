# AwesomeDive 本机播报

`awesomedive-voice` 是独立的 Rust 子进程。它用 Candle 合成 Qwen3-TTS 1.7B CustomVoice，按句接收文本并分块返回声音。进程不访问网络、不调用系统朗读或麦克风，也不持久化待播报的文本和音频。父进程负责缓冲和播放。

## 构建与测试

使用支持 2024 edition 的 Rust 工具链。交叉编译 Windows GNU 版还要安装对应的 Rust 目标和 MinGW-w64。

```sh
cargo build --locked --release --target x86_64-pc-windows-gnu
cargo test --locked --release
```

权重由安装过程单独准备。数据来自 [Qwen3-TTS-12Hz-1.7B-CustomVoice-4bit](https://huggingface.co/mlx-community/Qwen3-TTS-12Hz-1.7B-CustomVoice-4bit/tree/f35faf19b0cc2160865af64ecf0f22f83d335135) 的固定版本。保留相对路径，复制以下文件。

- `config.json`、`vocab.json`、`merges.txt`、`tokenizer_config.json`
- `model.safetensors`、`speech_tokenizer/model.safetensors`

将目标设为父目录已存在的新目录。转换器核对这六个文件的 SHA-256，再逐个矩阵解包 4 位权重并写成 BF16，仅保留语音解码所需权重。新目录约占 4 GiB。已有目录保持原状。冷启动的 CPU 版本需要额外内存用于将权重转换为计算张量。建议预留至少 16 GiB 可用内存。转换和离线推理都无需 Python、Apple MLX 运行时或 Pogo。

```powershell
.\awesomedive-voice.exe --version
.\awesomedive-voice.exe --prepare-mlx D:\models\mlx D:\models\Qwen3-TTS-1.7B-CustomVoice-v1
$env:AWESOMEDIVE_VOICE_MODEL = 'D:\models\Qwen3-TTS-1.7B-CustomVoice-v1'
cargo test --locked --release --test renderer -- --ignored
```

## 管道协议

启动时传入准备好的模型目录。标准输入、输出为 UTF-8，每行一个 JSON 对象。首次请求加载模型，后续请求复用同一进程。单句限 128 个字符，语速范围为 0.75 至 1.35。音色支持 `serena`、`vivian`、`uncle_fu`、`dylan`、`eric`，语气支持 `natural`、`warm`、`bright`、`calm`。本机后端保留与服务端相同的说话人 ID 和语气提示。推理后端、采样和语言标记不同，语调、方言和节奏可能存在差异。

```json
{"text":"好，先停在这里。","voice":"serena","style":"natural","rate":1.2}
```

- 每个 `pcm` 字段是标准 Base64 编码的 24 kHz 单声道有符号 16 位小端 PCM。语速通过持续重叠相加调整，设备播放采样率固定。
- 完成行含 `done`、`model`、`voice`、`style`、`rate`、`samples`、`sample_rate`、`backend`、`load_ms`、`first_pcm_ms` 和 `elapsed_ms`。耗时从该句开始处理计算，不含上游排队、网络或播放。
- 每个请求占一个队列位置，父进程最多同时挂起三句。发生错误会收到单独的 `error` 行。取消时父进程先停止播放，发送 `{"cancel":true}`，忽略旧请求的音频并依次读完它们的终止行。进程在生成帧之间检查取消信号。
- CPU 生成速度取决于硬件和文本长度。慢于实时播放时，父进程需要缓冲句子，避免音频中断。请独立测量首次有声、合成耗时和播放时长。

Windows x64 下，兼容的 NVIDIA 显卡有至少 4324 MiB 空闲显存时，尝试将单行投影矩阵计算交给 CUDA 驱动。首个矩阵会进行数值对照，检测到不支持时继续在 CPU 上用相同权重计算。设置环境变量 AWESOMEDIVE_VOICE_CUDA=0 可以关闭此加速路径。CPU 支持 AVX2 和 FMA 时使用向量化，其他设备走通用路径。驱动代码由系统提供，应用不安装驱动。上游 Candle 的本地改动见 vendor/candle-nn/README.md。主程序用 {"warm":true} 做无声校准，并保持模型驻留。语音生成与逐帧有因果上下文的解码并行运行，使用有界队列。音频流在用户打断时停止，后续请求不会沿用被打断的文本和语音状态。语速只在原有的时间伸缩模块调整一次。私有管道按原序传输每个 PCM16 块，前端按实际吞吐量自动调整缓冲。
