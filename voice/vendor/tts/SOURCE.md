# Upstream source

Imported from https://github.com/TrevorS/qwen3-tts-rs at fixed revision
`711ceee07cad92673f86de8997bdf54c30caa49f`.

The upstream Rust implementation is MIT licensed; LICENSE retains its notice.
Talechime inherits the local device, cancellation and streaming adaptations
from TRNovel, whose extraction commit is recorded in the root SOURCE.md.
Model weights are downloaded separately and retain their own licenses.

AwesomeDive changes to talechime-qwen3-tts 0.4.1: omit examples, pipeline
generation with an ordered per-session decoder (synthesis/streaming.rs), and
reuse the constant voice-conditioning prefix without retaining the first text
token or audio (models/talker.rs). See LICENSE for upstream licensing.
CPU-only F32 fast paths for convolution packing and per-channel SnakeBeta
in models/codec/causal_conv.rs and models/codec/snake_beta.rs preserve
the upstream operator sequence and fall back for unsupported layouts.
