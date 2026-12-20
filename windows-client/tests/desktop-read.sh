#!/bin/sh
# Production session, privacy checks and capture thread with synthetic pixels
# and providers. Never open a display, a device connection or an application.
set -eu
cd "$(dirname "$0")/.."
python3 - <<'PY'
import pathlib, shutil, subprocess, tempfile
with tempfile.TemporaryDirectory(prefix='pogo-desktop-read-') as folder:
    root = pathlib.Path(folder)
    for name in ('FullDesktopSession.cs', 'LocalDesktop.cs', 'LocalForeground.cs', 'LocalGuideLayout.cs', 'LocalProtocol.cs', 'Network/DiveDisplay.cs', 'DiveOverlayState.cs', 'Protocol/Wire.cs', 'WindowTransition.cs', 'FullDesktopPrivacy.cs', 'FullDesktopCapture.cs', 'DesktopLocation.cs', 'DesktopInventory.cs', 'DesktopInventorySource.cs', 'VisibleWindowBatch.cs',
                 'FullDesktopLayout.cs', 'DesktopStatusCount.cs', 'DesktopZoom.cs', 'DesktopTyping.cs', 'GrantTrace.cs', 'Protocol/Contracts.cs'):
        shutil.copy(name, root)
    shutil.copyfile('tests/desktop-read.csx', root/'Test.cs')
    shutil.copyfile('tests/desktop-inventory.csx', root/'InventoryTest.cs')
    (root/'Test.csproj').write_text('''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>''')
    subprocess.run(['dotnet','run','--project',str(root/'Test.csproj'),'-c','Release'],check=True)
PY
