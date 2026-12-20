#!/bin/sh
# Exercise the production cache query against a deterministic UIA provider.
set -eu
cd "$(dirname "$0")/.."
python3 - <<'PY'
import pathlib, shutil, subprocess, tempfile
with tempfile.TemporaryDirectory(prefix='pogo-desktop-hints-') as folder:
    root = pathlib.Path(folder)
    for name in ('FullDesktopHints.cs', 'FullDesktopLayout.cs', 'DesktopAnchors.cs'):
        shutil.copy(name, root)
    shutil.copyfile('tests/desktop-hints.csx', root/'Test.cs')
    (root/'Test.csproj').write_text('''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <NuGetAudit>false</NuGetAudit>
    <RestoreSources>$(MSBuildProjectDirectory)</RestoreSources>
  </PropertyGroup>
</Project>''')
    subprocess.run(['dotnet','run','--project',str(root/'Test.csproj'),'-c','Release'],check=True)
PY
