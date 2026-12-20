# Build AwesomeDive · 构建客户端

[English README](../README.md) · [中文介绍](../README.zh-CN.md)

## Windows 11 x64

The package is cross-compiled on macOS. Use Rust with the Windows GNU and Wasm targets, MinGW-w64 (including `windres`), wasm-bindgen CLI 0.2.130, Node.js 24 and npm, .NET SDK 10, Python 3.11+ and a POSIX shell. The release build used Rust 1.98.1. The independent client does not need a Pogo checkout or a Go toolchain.

以下命令在 macOS 上交叉编译 Windows 11 x64 客户端。请先准备上述工具。无需另行下载 Pogo 源码。构建时会获取依赖和离线语音识别资源。可选的语音合成权重由使用者单独下载。

```sh
git clone https://github.com/kobaw23214/AwesomeDive.git
cd AwesomeDive
rustup target add x86_64-pc-windows-gnu wasm32-unknown-unknown
cargo install --locked wasm-bindgen-cli --version 0.2.130
cargo fetch --locked --manifest-path connect/native-desktop/Cargo.toml
sh package.sh ./out
(cd out && shasum -a 256 -c SHA256SUMS)
```

The desktop capture library builds offline, hence the explicit fetch. The build verifies the pinned sherpa-onnx v2.0.4 assets. To reuse an existing set, set `AWESOMEDIVE_ASR_DIR` to the directory containing the `v2.0.4` folder. The Windows worker is bound to the hash of its matching host. Rebuild the complete package after changing the host.

桌面采集库离线构建，因此需要上面的依赖预取步骤。已有语音识别资源时，将 `AWESOMEDIVE_ASR_DIR` 指向包含 `v2.0.4` 的目录。执行器会核验配套主程序的哈希，改动主程序后请重新构建完整安装包。

## Tests · 测试

```sh
(cd engine && cargo test --locked)
(cd voice && cargo test --locked)
(cd host && cargo test --locked)
(cd ui && cargo test --locked --lib)
sh ui/build.sh
for suite in local-worker desktop-read desktop-input desktop-hints
do
  sh "windows-client/tests/$suite.sh"
done
```

`ui/build.sh` compiles Leptos to Wasm, installs locked JS dependencies, checks types and runs the audio tests. These checks and the simulated worker tests do not establish Windows desktop accuracy. For a live trial, use a separate Windows test account with a blank desktop and a disposable test window. Start in **Guide only**, then use **Confirm steps**. Check the target and result independently.

自动测试覆盖引擎、界面、音频和执行器模拟。真机验收请使用独立测试账户和测试窗口。先用「仅指导」，再用「逐步确认」，独立核对目标和实际结果。

## Speech output · 语音播报

An OpenAI-compatible speech endpoint must return mono 24 kHz signed 16-bit little-endian PCM. The local [Qwen3-TTS renderer](../voice/README.md) is optional. Its weights have separate terms. See the [recognition notices](../scripts/dive-asr-NOTICE.txt) and [dependency notices](../installer/THIRD-PARTY-NOTICES.txt).

语音 API 需支持 `/v1/audio/speech` 及 `response_format=pcm`，返回 24 kHz 单声道有符号 16 位小端 PCM。本机合成可选，模型权重单独获取。
