Candle NN 0.11.0 from https://crates.io/crates/candle-nn/0.11.0.
Source archive SHA-256 eaa10b6ccc365b33210ce404fbf45e60d3e0bdac1004463cf1052e6ee1c1739a.
Copyright the Hugging Face Candle contributors. Distributed under Apache-2.0.
The client builds only the library. Benchmarks, examples and tests from the upstream crate are omitted.
AwesomeDive adds optional x86_64 AVX2/FMA and NVIDIA acceleration for
single-row linear inference with immutable local speech model weights.
Modified files are Cargo.toml, src/lib.rs and src/linear.rs.
The new code is in src/voice_cpu.rs, src/voice_gpu.rs and src/voice.ptx.
No additional drivers are installed. With no compatible device, normal CPU inference remains available.
