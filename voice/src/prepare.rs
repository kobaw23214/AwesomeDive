//! Convert only the pinned MLX model used by Dive. The 4-bit affine groups
//! are decoded on installation, not each time a sentence is spoken.
use anyhow::{Context, Result, ensure};
use half::bf16;
use safetensors::tensor::{Dtype, SafeTensors, View, serialize_to_file};
use sha2::{Digest, Sha256};
use std::{borrow::Cow, fs, path::Path};

const MODEL: &str = "model.safetensors";
const CODEC: &str = "speech_tokenizer/model.safetensors";

// mlx-community/Qwen3-TTS-12Hz-1.7B-CustomVoice-4bit @ f35faf19b0cc2160865af64ecf0f22f83d335135
const FILES: [(&str, &str); 6] = [
    (
        "config.json",
        "5a1dd8d7c9f4d04d5bdac309e9e748f16a96b0724d9c4de4974982dd84078715",
    ),
    (
        "vocab.json",
        "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910",
    ),
    (
        "merges.txt",
        "599bab54075088774b1733fde865d5bd747cbcc7a547c5bc12610e874e26f5e3",
    ),
    (
        "tokenizer_config.json",
        "dc3c31c3bdaedd5016382bb3cbe07323026775ad51f5a4fb564505992ae4a670",
    ),
    (
        MODEL,
        "45a5b5ccd3cc473b9d3890ea922937036b56b948e8bd8c678e725329abdd1d00",
    ),
    (
        CODEC,
        "836b7b357f5ea43e889936a3709af68dfe3751881acefe4ecf0dbd30ba571258",
    ),
];

pub fn prepare(src: &Path, target: &Path) -> Result<()> {
    ensure!(!target.try_exists()?, "destination already exists");
    let parent = target
        .parent()
        .filter(|x| !x.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    let dir = tempfile::Builder::new()
        .prefix(".voice-")
        .tempdir_in(parent)?;
    fs::create_dir(dir.path().join("speech_tokenizer"))?;
    for (name, hash) in FILES {
        let file = src.join(name);
        let meta = file.symlink_metadata()?;
        ensure!(
            meta.is_file() && meta.len() <= 1750_000_000,
            "invalid source {name}"
        );
        let data = fs::read(file)?;
        ensure!(
            format!("{:x}", Sha256::digest(&data)) == hash,
            "unexpected digest for {name}"
        );
        let dest = dir.path().join(name);
        match name {
            "config.json" => {
                let mut cfg: serde_json::Map<String, serde_json::Value> =
                    serde_json::from_slice(&data)?;
                cfg.remove("quantization");
                cfg.remove("quantization_config");
                fs::write(dest, serde_json::to_vec_pretty(&cfg)?)?;
            }
            MODEL => convert(&data, &dest)?,
            CODEC => {
                // Preset voices use only the decoder, never the cloning encoder.
                let tensors = SafeTensors::deserialize(&data)?;
                let decoder = tensors
                    .tensors()
                    .into_iter()
                    .filter(|(k, _)| k.starts_with("decoder."));
                serialize_to_file(decoder, None, &dest)?;
            }
            _ => fs::write(dest, data)?,
        }
    }
    ensure!(!target.try_exists()?, "destination already exists");
    fs::rename(dir.path(), target)?;
    Ok(())
}

fn convert(data: &[u8], dest: &Path) -> Result<()> {
    let tensors = SafeTensors::deserialize(data)?;
    let mut converted = Vec::new();
    for (name, t) in tensors.tensors() {
        if name.ends_with(".biases") || name.ends_with(".scales") {
            continue;
        }
        let mut shape = t.shape().to_vec();
        let affine = if t.dtype() == Dtype::U32 {
            let prefix = name
                .strip_suffix(".weight")
                .context("unknown quantized tensor")?;
            let scales = tensors.tensor(&format!("{prefix}.scales"))?;
            let biases = tensors.tensor(&format!("{prefix}.biases"))?;
            ensure!(
                shape.len() == 2
                    && shape[1] % 8 == 0
                    && scales.shape() == [shape[0], shape[1] / 8]
                    && scales.shape() == biases.shape()
            );
            ensure!(scales.dtype() == Dtype::BF16 && biases.dtype() == Dtype::BF16);
            shape[1] *= 8;
            Some((scales.data(), biases.data()))
        } else {
            ensure!(t.dtype() == Dtype::BF16, "unexpected dtype for {name}");
            None
        };
        converted.push((
            name,
            Matrix {
                shape,
                values: t.data(),
                affine,
            },
        ));
    }
    serialize_to_file(converted, None, dest)?;
    Ok(())
}

struct Matrix<'a> {
    shape: Vec<usize>,
    values: &'a [u8],
    affine: Option<(&'a [u8], &'a [u8])>,
}
impl View for Matrix<'_> {
    fn shape(&self) -> &[usize] {
        &self.shape
    }
    fn dtype(&self) -> Dtype {
        Dtype::BF16
    }
    fn data_len(&self) -> usize {
        self.shape.iter().product::<usize>() * 2
    }
    fn data(&self) -> Cow<'_, [u8]> {
        let Some((scales, biases)) = self.affine else {
            return Cow::Borrowed(self.values);
        };
        let mut out = vec![0u8; self.data_len()];
        // Packing order on disk is low nibble first, 64 values per affine group.
        for (((block, bytes), scale), bias) in out
            .chunks_exact_mut(128)
            .zip(self.values.chunks_exact(32))
            .zip(scales.chunks_exact(2))
            .zip(biases.chunks_exact(2))
        {
            let s = bf16::from_le_bytes([scale[0], scale[1]]).to_f32();
            let b = bf16::from_le_bytes([bias[0], bias[1]]).to_f32();
            let table: [[u8; 2]; 16] =
                std::array::from_fn(|n| bf16::from_f32(s * n as f32 + b).to_le_bytes());
            for (pair, &v) in block.chunks_exact_mut(4).zip(bytes) {
                pair[..2].copy_from_slice(&table[(v & 15) as usize]);
                pair[2..].copy_from_slice(&table[(v >> 4) as usize]);
            }
        }
        Cow::Owned(out)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn group_order_and_sign() {
        let mut data = [0u8; 64];
        data[0] = 0x21;
        data[32] = 0xab;
        let scale = [
            bf16::from_f32(0.25).to_le_bytes(),
            bf16::from_f32(-1.).to_le_bytes(),
        ]
        .concat();
        let bias = [
            bf16::from_f32(-0.5).to_le_bytes(),
            bf16::from_f32(5.).to_le_bytes(),
        ]
        .concat();
        let tensor = Matrix {
            values: &data,
            shape: vec![1, 128],
            affine: Some((&scale, &bias)),
        };
        let values: Vec<f32> = tensor
            .data()
            .chunks_exact(2)
            .map(|pair| bf16::from_le_bytes([pair[0], pair[1]]).to_f32())
            .collect();
        assert_eq!(&values[..3], &[-0.25, 0., -0.5]);
        assert_eq!(&values[64..67], &[-6., -5., 5.]);
    }
}
