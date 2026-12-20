[CmdletBinding()]
param([switch]$Silent)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'), 'Programs', 'Pogo Connect')
if ($PSScriptRoot -ne $root) { throw '请从 Windows 设置的已安装应用中卸载 AwesomeDive。' }
& ([IO.Path]::Combine($root, 'Install.ps1')) -Remove -Silent:$Silent
