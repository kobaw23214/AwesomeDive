[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$base = Join-Path $env:LOCALAPPDATA 'Pogo\Connect'
$models = Join-Path $base 'models'
$out = Join-Path $models 'Qwen3-TTS-1.7B-CustomVoice-v1'
$app = Join-Path $env:LOCALAPPDATA 'Programs\Pogo Connect\worker\awesomedive-voice.exe'
if (!(Test-Path -LiteralPath $app)) { throw 'Install AwesomeDive 0.33.0 first.' }
foreach ($p in @($base,$models,$app,$out)) {
    if ((Test-Path -LiteralPath $p) -and ((Get-Item -LiteralPath $p).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected redirected path' }
}
if (Test-Path -LiteralPath $out) { throw 'The model folder already exists. Existing files were left unchanged.' }
[void][IO.Directory]::CreateDirectory($models)
& $app --prepare-mlx (Join-Path $PSScriptRoot 'mlx') $out
if ($LASTEXITCODE -ne 0) { throw 'Audio model installation failed. Check the original model archive and the available disk space.' }
