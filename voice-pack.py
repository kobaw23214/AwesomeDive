"""Pack just the public pinned model tensors, never the server environment."""
from pathlib import Path
import sys,zipfile,hashlib,re
base=Path(__file__).parent
model=Path(sys.argv[1])
dest=Path(sys.argv[2])
names=['config.json','vocab.json','merges.txt','tokenizer_config.json','model.safetensors','speech_tokenizer/model.safetensors']
digests=re.findall('"([a-f0-9]{64})"',(base/'voice/src/prepare.rs').read_text())
assert len(digests)>=len(names)
with zipfile.ZipFile(dest,'x',compression=zipfile.ZIP_STORED,allowZip64=True) as z:
    for name,h in zip(names,digests):
        f=model/name
        with f.open('rb') as src:
            assert hashlib.file_digest(src,'sha256').hexdigest()==h
        z.write(f,'mlx/'+name)
    z.write(base/'installer/Install-Voice.ps1','Install-Voice.ps1')
    z.writestr('MODEL.txt','Qwen3-TTS-12Hz-1.7B-CustomVoice-4bit\nhttps://huggingface.co/mlx-community/Qwen3-TTS-12Hz-1.7B-CustomVoice-4bit/tree/f35faf19b0cc2160865af64ecf0f22f83d335135\nApache-2.0\nOriginal model https://huggingface.co/Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice\n')
    z.write(base/'installer/LICENSE-Apache-2.0.txt','LICENSE.txt')
