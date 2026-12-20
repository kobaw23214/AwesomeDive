//! The UI can trigger a single pinned, public model install. It never
//! supplies a URL, a path, a token or an executable to this module.
use crate::{Result, os, pipe};
use reqwest::{Client, StatusCode, Url, redirect};
use sha2::{Digest, Sha256};
use std::{
    fs::{self, File},
    io::{ErrorKind, Write},
    path::Path,
    sync::Mutex,
    time::{Duration, Instant},
};

const MODEL: &str = "Qwen3-TTS-1.7B-CustomVoice-v1";
const REPO: &str = "https://huggingface.co/mlx-community/Qwen3-TTS-12Hz-1.7B-CustomVoice-4bit";
const COMMIT: &str = "f35faf19b0cc2160865af64ecf0f22f83d335135";
const NETWORK: &str = "无法从 Hugging Face 下载音色包，请检查网络或使用离线安装包。";
const INTEGRITY: &str = "音色包不完整或校验失败，已取消安装。";
const STORAGE: &str = "无法写入本机音色包，请确认目录可写且至少有 7 GB 可用空间。";
const PREPARE: &str = "音色包转换失败，请检查客户端安装、可用内存和磁盘空间。";
const EXISTS: &str = "已有音色目录，未覆盖原有文件。请先检查现有安装。";

// Exact sizes of the pinned sources and their prepared BF16 counterparts.
// The converter verifies the same source digests again before use.
struct Asset {
    path: &'static str,
    size: u64,
    prepared: u64,
    digest: &'static str,
}

const ASSETS: [Asset; 6] = [
    Asset {
        path: "config.json",
        size: 6058,
        prepared: 4881,
        digest: "5a1dd8d7c9f4d04d5bdac309e9e748f16a96b0724d9c4de4974982dd84078715",
    },
    Asset {
        path: "vocab.json",
        size: 2_776_833,
        prepared: 2_776_833,
        digest: "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910",
    },
    Asset {
        path: "merges.txt",
        size: 1_671_839,
        prepared: 1_671_839,
        digest: "599bab54075088774b1733fde865d5bd747cbcc7a547c5bc12610e874e26f5e3",
    },
    Asset {
        path: "tokenizer_config.json",
        size: 7344,
        prepared: 7344,
        digest: "dc3c31c3bdaedd5016382bb3cbe07323026775ad51f5a4fb564505992ae4a670",
    },
    Asset {
        path: "model.safetensors",
        size: 1_625_226_859,
        prepared: 3_833_402_520,
        digest: "45a5b5ccd3cc473b9d3890ea922937036b56b948e8bd8c678e725329abdd1d00",
    },
    Asset {
        path: "speech_tokenizer/model.safetensors",
        size: 682_293_092,
        prepared: 457_324_612,
        digest: "836b7b357f5ea43e889936a3709af68dfe3751881acefe4ecf0dbd30ba571258",
    },
];

fn metadata(path: &Path) -> Option<fs::Metadata> {
    let m = path.symlink_metadata().ok()?;
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        if m.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return None;
        }
    }
    (!m.is_symlink()).then_some(m)
}

fn directory(path: &Path) -> bool {
    metadata(path).is_some_and(|m| m.is_dir())
}

fn prepared(path: &Path) -> bool {
    directory(path)
        && directory(&path.join("speech_tokenizer"))
        && ASSETS.iter().all(|asset| {
            metadata(&path.join(asset.path))
                .is_some_and(|m| m.is_file() && m.len() == asset.prepared)
        })
}

pub fn installed() -> bool {
    os::data_dir().is_ok_and(|base| {
        let models = base.join("models");
        directory(&base) && directory(&models) && prepared(&models.join(MODEL))
    })
}

fn trusted(url: &Url) -> bool {
    url.scheme() == "https"
        && url.port_or_known_default() == Some(443)
        && url.username().is_empty()
        && url.password().is_none()
        && matches!(
            url.host_str(),
            Some(
                "huggingface.co"
                    | "cas-bridge.xethub.hf.co"
                    | "cdn-lfs.huggingface.co"
                    | "cdn-lfs.hf.co"
                    | "cdn-lfs-us-1.hf.co"
                    | "cdn-lfs-eu-1.hf.co"
                    | "us.aws.cdn.hf.co"
                    | "eu.aws.cdn.hf.co"
            )
        )
}

struct VerifiedFile<'a> {
    spec: &'a Asset,
    file: File,
    hash: Sha256,
    bytes: u64,
}

impl<'a> VerifiedFile<'a> {
    fn create(dir: &Path, spec: &'a Asset) -> Result<Self> {
        Ok(Self {
            spec,
            file: File::create_new(dir.join(spec.path)).map_err(|_| STORAGE)?,
            hash: Sha256::new(),
            bytes: 0,
        })
    }
    fn append(&mut self, chunk: &[u8]) -> Result<()> {
        if chunk.len() as u64 > self.spec.size - self.bytes {
            return Err(INTEGRITY.into());
        }
        self.file.write_all(chunk).map_err(|_| STORAGE)?;
        self.hash.update(chunk);
        self.bytes += chunk.len() as u64;
        Ok(())
    }
    fn verify(self) -> Result<()> {
        if self.bytes != self.spec.size || format!("{:x}", self.hash.finalize()) != self.spec.digest
        {
            return Err(INTEGRITY.into());
        }
        self.file.sync_all().map_err(|_| STORAGE.to_owned())
    }
}

async fn fetch(dir: &Path, progress: &impl Fn(u8)) -> Result<()> {
    // Dedicated HTTP client. No model authorization, cookies or Referer.
    // Never include a signed redirect URL or provider response in diagnostics.
    let client = Client::builder()
        .https_only(true)
        .referer(false)
        .redirect(redirect::Policy::custom(|attempt| {
            if attempt.previous().len() > 6 || !trusted(attempt.url()) {
                attempt.stop()
            } else {
                attempt.follow()
            }
        }))
        .connect_timeout(Duration::from_secs(25))
        .read_timeout(Duration::from_secs(90))
        .timeout(Duration::from_secs(7200))
        .build()
        .map_err(|_| NETWORK)?;
    let total: u64 = ASSETS.iter().map(|a| a.size).sum();
    let (mut sent, mut percent) = (0_u64, 0_u8);
    for asset in &ASSETS {
        let url = format!("{REPO}/resolve/{COMMIT}/{}", asset.path);
        let mut response = client
            .get(url)
            .header(reqwest::header::ACCEPT_ENCODING, "identity")
            .send()
            .await
            .map_err(|_| NETWORK)?;
        if response.status() != StatusCode::OK || !trusted(response.url()) {
            return Err(NETWORK.into());
        }
        if response
            .content_length()
            .is_some_and(|size| size != asset.size)
        {
            return Err(INTEGRITY.into());
        }
        let mut sink = VerifiedFile::create(dir, asset)?;
        while let Some(chunk) = response.chunk().await.map_err(|_| NETWORK)? {
            sink.append(&chunk)?;
            sent += chunk.len() as u64;
            let next = (sent * 94 / total) as u8;
            if next != percent {
                percent = next;
                progress(next);
            }
        }
        sink.verify()?;
    }
    Ok(())
}

fn convert(src: &Path, dest: &Path) -> Result<()> {
    let worker = os::app_dir()?.join("worker");
    let exe = worker.join("awesomedive-voice.exe");
    if !directory(&worker) || !metadata(&exe).is_some_and(|m| m.is_file()) {
        return Err(PREPARE.into());
    }
    let mut process = pipe::spawn(
        &exe,
        &[
            "--prepare-mlx",
            src.to_str().ok_or(PREPARE)?,
            dest.to_str().ok_or(PREPARE)?,
        ],
    )
    .map_err(|_| PREPARE)?;
    drop(process.stdin.take());
    let start = Instant::now();
    loop {
        match process.try_wait() {
            Ok(Some(code)) if code.success() && prepared(dest) => return Ok(()),
            Ok(None) if start.elapsed() < Duration::from_secs(1800) => {
                std::thread::sleep(Duration::from_millis(250));
            }
            _ => {
                let _ = process.kill();
                let _ = process.wait();
                return Err(PREPARE.into());
            }
        }
    }
}

fn vacant(dest: &Path) -> Result<()> {
    match dest.symlink_metadata() {
        Err(e) if e.kind() == ErrorKind::NotFound => Ok(()),
        _ => Err(EXISTS.into()),
    }
}

// Called only by the host's dedicated background thread. The whole staging
// tree is owned by TempDir, including the converter's own scratch directory.
pub fn install(progress: impl Fn(u8) + Send + 'static) -> Result<()> {
    static INSTALLING: Mutex<()> = Mutex::new(());
    let _lock = INSTALLING.try_lock().map_err(|_| "本机音色包正在安装。")?;
    let base = os::data_dir()?;
    if !directory(&base) || !base.parent().is_some_and(directory) {
        return Err(STORAGE.into());
    }
    let models = base.join("models");
    if !directory(&models) {
        fs::create_dir(&models).map_err(|_| STORAGE)?;
    }
    let dest = models.join(MODEL);
    vacant(&dest)?;
    let staging = tempfile::Builder::new()
        .prefix(".download-")
        .tempdir_in(&models)
        .map_err(|_| STORAGE)?;
    let src = staging.path().join("mlx");
    let ready = staging.path().join("ready");
    fs::create_dir(&src).map_err(|_| STORAGE)?;
    fs::create_dir(src.join("speech_tokenizer")).map_err(|_| STORAGE)?;
    progress(0);
    tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|_| NETWORK)?
        .block_on(fetch(&src, &progress))?;
    progress(95);
    convert(&src, &ready)?;
    vacant(&dest)?;
    // Windows does not replace existing directories on rename. Stage on
    // the same volume, so readers never see a partially converted model.
    fs::rename(&ready, &dest).map_err(|_| STORAGE)?;
    drop(staging);
    progress(100);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pinned_sources_match_offline_pack_and_converter() {
        let pack = include_str!("../../voice-pack.py");
        let converter = include_str!("../../voice/src/prepare.rs");
        assert!(pack.contains(&format!("{REPO}/tree/{COMMIT}")));
        let names = pack
            .lines()
            .find(|line| line.starts_with("names="))
            .unwrap();
        let names: Vec<_> = names.split('\'').skip(1).step_by(2).collect();
        assert_eq!(names, ASSETS.iter().map(|a| a.path).collect::<Vec<_>>());
        let sha: Vec<_> = converter
            .split('"')
            .filter(|s| s.len() == 64 && s.bytes().all(|b| b.is_ascii_hexdigit()))
            .collect();
        assert_eq!(sha, ASSETS.iter().map(|a| a.digest).collect::<Vec<_>>());
        assert!(ASSETS.iter().all(|a| a.size <= 1_750_000_000));
        assert!(trusted(&Url::parse(REPO).unwrap()));
    }

    #[test]
    fn rejects_untrusted_redirect_destinations() {
        for url in [
            "https://huggingface.co/api/resolve-cache/models/example",
            "https://cas-bridge.xethub.hf.co/xet-bridge-us/object?signature=value",
            "https://us.aws.cdn.hf.co/file",
        ] {
            assert!(trusted(&Url::parse(url).unwrap()));
        }
        for url in [
            "http://huggingface.co/path",
            "https://huggingface.co:444/",
            "https://huggingface.co.evil.invalid/",
            "https://evil.invalid@huggingface.co/",
            "https://huggingface.co@evil.invalid/",
            "https://127.0.0.1/",
            "file:///example",
        ] {
            assert!(!trusted(&Url::parse(url).unwrap()));
        }
    }

    #[test]
    fn streamed_bytes_are_bounded_and_verified_before_use() {
        const SPEC: Asset = Asset {
            path: "part",
            size: 3,
            prepared: 3,
            digest: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
        };
        let temp = tempfile::tempdir().unwrap();
        let part = temp.path().join(SPEC.path);
        let mut ok = VerifiedFile::create(temp.path(), &SPEC).unwrap();
        ok.append(b"a").unwrap();
        ok.append(b"bc").unwrap();
        ok.verify().unwrap();
        assert_eq!(fs::read(&part).unwrap(), b"abc");
        assert!(VerifiedFile::create(temp.path(), &SPEC).is_err());
        for bad in [b"a".as_slice(), b"abd"] {
            fs::remove_file(&part).unwrap();
            let mut input = VerifiedFile::create(temp.path(), &SPEC).unwrap();
            input.append(bad).unwrap();
            assert_eq!(input.verify().unwrap_err(), INTEGRITY);
        }
        fs::remove_file(&part).unwrap();
        let mut long = VerifiedFile::create(temp.path(), &SPEC).unwrap();
        long.append(b"ab").unwrap();
        assert_eq!(long.append(b"cd").unwrap_err(), INTEGRITY);
        drop(long);
        assert_eq!(fs::read(part).unwrap(), b"ab");
    }

    #[test]
    fn an_incomplete_or_existing_voice_is_never_replaced() {
        let temp = tempfile::tempdir().unwrap();
        let voice = temp.path().join(MODEL);
        vacant(&voice).unwrap();
        fs::create_dir(&voice).unwrap();
        assert_eq!(vacant(&voice).unwrap_err(), EXISTS);
        fs::write(voice.join("model.safetensors"), b"keep").unwrap();
        assert!(!prepared(&voice));
        assert_eq!(vacant(&voice).unwrap_err(), EXISTS);
        assert_eq!(fs::read(voice.join("model.safetensors")).unwrap(), b"keep");
        #[cfg(unix)]
        {
            let link = temp.path().join("dangling");
            std::os::unix::fs::symlink("missing", &link).unwrap();
            assert_eq!(vacant(&link).unwrap_err(), EXISTS);
        }
    }
}
