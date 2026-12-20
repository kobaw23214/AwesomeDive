#!/bin/sh
# Parent protocol, admission, and transition state machine. No UI or network.
set -eu
cd "$(dirname "$0")/.."
python3 - <<'PY'
import pathlib, shutil, subprocess, tempfile
with tempfile.TemporaryDirectory(prefix='awesomedive-worker-') as folder:
    root = pathlib.Path(folder)
    for name in ('LocalProtocol.cs', 'NativeText.cs', 'DiveMarkdown.cs', 'Network/DiveDisplay.cs', 'DiveOverlayState.cs', 'WindowTransition.cs', 'Protocol/Wire.cs', 'Protocol/Contracts.cs'):
        shutil.copy(name, root)
    shutil.copyfile('tests/local-worker.csx',root/'Test.cs')
    (root/'Test.csproj').write_text('''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
</Project>''')
    subprocess.run(['dotnet','run','--project',str(root/'Test.csproj'),'-c','Release'],check=True)
PY
