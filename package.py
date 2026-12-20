"""Assemble the Windows client. Model conversion is a one-time separate install."""
import hashlib
import sys
import shutil
import zipfile
from pathlib import Path

def digest(p):
    with p.open('rb') as f:
        return hashlib.file_digest(f,'sha256').hexdigest()

def bundle(stage, out):
    for name in ['Install.ps1','Uninstall.ps1','README.md']:
        shutil.copyfile(Path(__file__).parent/'installer'/name, stage/name)
    notice='worker/THIRD-PARTY-NOTICES.txt'
    shutil.copyfile(Path(__file__).parent/'installer'/'THIRD-PARTY-NOTICES.txt', stage/notice)
    allowed={'PogoDive.exe','PogoDive.ico','PogoConnect.exe','WebView2Loader.dll','README.md','Install.ps1','Uninstall.ps1'}
    allowed.add(notice)
    files=[]
    for p in sorted(stage.rglob('*')):
        if p.is_symlink():
            raise ValueError(p)
        if p.is_dir() or p==stage/'SHA256SUMS':
            continue
        name=p.relative_to(stage).as_posix()
        if name not in allowed and not (name.startswith('worker/') and (
            p.suffix.lower() in ('.dll','.exe') or name in ('worker/Pogo.WindowsClient.runtimeconfig.json','worker/Pogo.WindowsClient.deps.json') or
            name in ('worker/dive-asr/check.wav',) or (name.startswith('worker/dive-asr/v2.0.4/') and p.suffix in ('.txt','.js','.wasm','.data')))):
            raise ValueError(name)
        files.append((name,digest(p)))
    for name in allowed|{'worker/Pogo.WindowsClient.exe','worker/awesomedive-voice.exe','worker/pogo_desktop.dll','worker/dive-asr/check.wav'}:
        if not (stage/name).is_file():
            raise ValueError(name)
    if digest(stage/'PogoDive.exe').encode() not in (stage/'worker/Pogo.WindowsClient.dll').read_bytes().lower():
        raise ValueError('Incorrect Windows host digest')
    if (stage/'worker/dive-asr/v2.0.4/sherpa-onnx-wasm-main-vad-asr.data').stat().st_size!=240193589:
        raise ValueError('Unexpected speech model')
    (stage/'SHA256SUMS').write_text(''.join(f'{h}  {name}\n' for name,h in files),encoding='ascii')
    out.mkdir(exist_ok=True,parents=True)
    archive=out/'AwesomeDive-0.41.0-win-x64.zip'
    with zipfile.ZipFile(archive,'w',compression=zipfile.ZIP_DEFLATED,compresslevel=6) as z:
        for name,_ in files+[('SHA256SUMS','')]:
            z.write(stage/name,name)
    print('Packaged',len(files),'verified files',digest(archive),archive)
    (out/'SHA256SUMS').write_text(''.join(f'{digest(p)}  {p.name}\n' for p in sorted(out.glob('*.zip'))))
if __name__=='__main__':
    bundle(*[Path(s).resolve() for s in sys.argv[1:]])
