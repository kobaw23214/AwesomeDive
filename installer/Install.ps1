# Windows PowerShell 5.1+ / per-user package. No elevation or autostart.
[CmdletBinding()]
param(
    [switch]$NoLaunch,
    [switch]$Silent,
    [switch]$Remove
)

function Assert-PogoPath([string]$Path) {
    # Walk even missing leaves so a junction in a parent cannot redirect writes.
    $part = [IO.Path]::GetFullPath($Path)
    while ($part) {
        try {
            if ([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint) {
                throw "路径包含重解析点，已停止操作。$part"
            }
        } catch [IO.FileNotFoundException] {
        } catch [IO.DirectoryNotFoundException] {
        }
        $part = [IO.Path]::GetDirectoryName($part)
    }
}

function Get-PogoDigest([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path -ErrorAction Stop).Hash.ToLowerInvariant()
}

function Get-PogoManifest([string]$Dir, [string]$ExpectedHash, [switch]$Legacy) {
    Assert-PogoPath $Dir
    $manifest = [IO.Path]::Combine($Dir, 'SHA256SUMS')
    Assert-PogoPath $manifest
    $hash = Get-PogoDigest $manifest
    if ($ExpectedHash -and $hash -ne $ExpectedHash) { throw '已安装的校验清单与登记信息不符。' }
    $files = @{}
    $folders = @{}
    foreach ($line in [IO.File]::ReadAllLines($manifest)) {
        if ($line -cnotmatch '^([0-9a-f]{64})  (Install\.ps1|Uninstall\.ps1|README\.md|PogoConnect\.exe|PogoDive\.exe|PogoDive\.ico|WebView2Loader\.dll|worker/(?:(?:[A-Za-z0-9_-]+|v2\.0\.4)/)*[A-Za-z0-9_-][A-Za-z0-9._-]*[A-Za-z0-9_-])$') {
            throw '安装清单包含不支持的文件名或哈希格式。'
        }
        $digest = $Matches[1]
        $name = $Matches[2]
        if ($files.ContainsKey($name) -or $name -match '(?:^|/)(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|/|$)') {
            throw "安装清单包含重复或保留的文件名。$name"
        }
        $files[$name] = $digest
        while ($name.Contains('/')) {
            $name = $name.Substring(0, $name.LastIndexOf('/'))
            $folders[$name] = $true
        }
    }
    foreach ($required in @('Install.ps1','Uninstall.ps1','README.md','PogoConnect.exe','worker/Pogo.WindowsClient.exe','worker/Pogo.WindowsClient.dll')) {
        if (!$files.ContainsKey($required)) { throw "安装清单缺少文件。$required" }
    }
    if (!($Legacy -and $ExpectedHash)) {
        foreach ($required in @('PogoDive.exe','PogoDive.ico')) {
            if (!$files.ContainsKey($required)) { throw "安装清单缺少文件。$required" }
        }
    }
    if (!$ExpectedHash) {
        foreach ($required in @('WebView2Loader.dll','worker/awesomedive-voice.exe','worker/dive-asr/v2.0.4/sherpa-onnx-wasm-main-vad-asr.data','worker/dive-asr/check.wav','worker/pogo_desktop.dll')) {
            if (!$files.ContainsKey($required)) { throw "安装清单缺少组件。$required" }
        }
    }
    $files['SHA256SUMS'] = $hash
    return @{ Files = $files; Folders = $folders; Hash = $hash }
}

function Test-PogoFiles([string]$Dir, $Package, [switch]$Partial) {
    # Never recurse into links, accept a user file as ours or remove unknown data.
    Assert-PogoPath $Dir
    $queue = [Collections.Generic.Queue[string]]::new()
    $queue.Enqueue('')
    $count = 0
    while ($queue.Count) {
        $prefix = $queue.Dequeue()
        $folder = [IO.Path]::Combine($Dir, $prefix)
        foreach ($entry in [IO.Directory]::GetFileSystemEntries($folder)) {
            $name = $prefix + [IO.Path]::GetFileName($entry)
            $attr = [IO.File]::GetAttributes($entry)
            if ($attr -band [IO.FileAttributes]::ReparsePoint) { throw "发现链接，已停止操作。$name" }
            if ($attr -band [IO.FileAttributes]::Directory) {
                if (!$Package.Folders.ContainsKey($name)) { throw "请先移出额外目录。$name" }
                $queue.Enqueue($name + '/')
                continue
            }
            if (!$Package.Files.ContainsKey($name)) { throw "请先移出额外文件。$name" }
            if ((Get-PogoDigest $entry) -ne $Package.Files[$name]) { throw "文件 SHA-256 校验失败。$name" }
            $count++
        }
    }
    if (!$Partial -and $count -ne $Package.Files.Count) { throw '安装文件不完整。' }
}

function Copy-PogoPackage([string]$From, [string]$To, $Package) {
    foreach ($name in $Package.Folders.Keys) { [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($To,$name)) }
    foreach ($name in $Package.Files.Keys) {
        [IO.File]::Copy([IO.Path]::Combine($From,$name), [IO.Path]::Combine($To,$name), $false)
    }
    Test-PogoFiles $To $Package
}

function Remove-PogoPackage([string]$Dir, $Package) {
    Test-PogoFiles $Dir $Package -Partial
    foreach ($name in $Package.Files.Keys) {
        $path = [IO.Path]::Combine($Dir,$name)
        if ([IO.File]::Exists($path)) { [IO.File]::Delete($path) }
    }
    foreach ($name in ($Package.Folders.Keys | Sort-Object Length -Descending)) {
        $folder = [IO.Path]::Combine($Dir,$name)
        if ([IO.Directory]::Exists($folder)) { [IO.Directory]::Delete($folder, $false) }
    }
    [IO.Directory]::Delete($Dir, $false)
}

function Get-PogoRegistration([string]$Key, [string]$Root) {
    $reg = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($Key)
    if (!$reg) { return $null }
    try {
        if ($reg.GetValue('PogoId') -ne 'B763D21A-2024-4517-B35D-B44D8388560A' -or
            $reg.GetValue('InstallLocation') -ne $Root -or $reg.GetValue('ManifestSha256') -notmatch '^[0-9a-f]{64}$' -or $reg.SubKeyCount) {
            throw '检测到其他应用占用当前用户的 AwesomeDive 登记项，已停止操作。'
        }
        $previous = @{}
        foreach ($name in $reg.GetValueNames()) { $previous[$name] = $reg.GetValue($name) }
        return $previous
    } finally { $reg.Close() }
}

function Set-PogoRegistration([string]$Key, $Values) {
    if (!$Values) {
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($Key, $false)
        return
    }
    $reg = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($Key)
    try {
        foreach ($name in $Values.Keys) { $reg.SetValue($name,$Values[$name]) }
    } finally { $reg.Close() }
}

function Test-PogoDefaultShortcut($Shortcut, [string]$Exe, [string]$Name) {
    $folder = [IO.Path]::GetDirectoryName($Exe)
    if ($Shortcut.TargetPath -ne $Exe -or $Shortcut.Arguments -or $Shortcut.Description -ne $Name -or
        $Shortcut.WorkingDirectory -ne $folder -or $Shortcut.Hotkey -or $Shortcut.WindowStyle -ne 1) { return $false }
    # WScript.Shell may normalize ",0" to ", 0".
    $file = ($Shortcut.IconLocation -replace ',\s*0$', '').Trim('"')
    return $file -eq $Exe -or ($Name -in @('Pogo Dive','AwesomeDive') -and $file -eq [IO.Path]::Combine($folder, 'PogoDive.ico'))
}

function Send-PogoShellUpdate([string]$Path, [int]$EventId) {
    # Refresh only our changed items. Never reset the user's icon cache.
    try {
        if (!('PogoDive.Shell' -as [type])) {
            Add-Type -Namespace PogoDive -Name Shell -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("shell32.dll", ExactSpelling=true, CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
public static extern void SHChangeNotify(int eventId, uint flags, string path, System.IntPtr unused);
'@
        }
        [PogoDive.Shell]::SHChangeNotify($EventId, 5, $Path, [IntPtr]::Zero) # SHCNF_PATHW
    } catch { Write-Warning 'Windows 未立即刷新图标，稍后请重新打开开始菜单。' }
}

function Remove-PogoLegacyShortcut($Shell, [string]$Menu, [string]$Launcher,
    [ValidateSet('Pogo Connect','Pogo Dive')][string]$Name = 'Pogo Connect') {
    # The two older installers used different names. A Pogo Dive shortcut
    # could point to either executable, depending on the installed release.
    $path = [IO.Path]::Combine($Menu,($Name + '.lnk'))
    if (![IO.File]::Exists($path)) { return }
    Assert-PogoPath $path
    $legacy = $Shell.CreateShortcut($path)
    $main = [IO.Path]::Combine([IO.Path]::GetDirectoryName($Launcher), 'PogoDive.exe')
    if ((Test-PogoDefaultShortcut $legacy $Launcher $Name) -or
        ($Name -eq 'Pogo Dive' -and (Test-PogoDefaultShortcut $legacy $main $Name))) {
        [IO.File]::Delete($path)
    }
}

function Invoke-PogoSetup {
    $ErrorActionPreference = 'Stop'
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or ![Environment]::Is64BitProcess) {
        throw '请使用 Windows 11 的 64 位 PowerShell。'
    }
    $base = [Environment]::GetFolderPath('LocalApplicationData')
    $menu = [Environment]::GetFolderPath('Programs')
    if (!$base -or !$menu) { throw '无法定位当前用户的程序目录或开始菜单。' }
    $root = [IO.Path]::Combine($base,'Programs','Pogo Connect')
    $exe = [IO.Path]::Combine($root,'PogoDive.exe')
    $launcher = [IO.Path]::Combine($root,'PogoConnect.exe')
    $icon = [IO.Path]::Combine($root,'PogoDive.ico')
    $link = [IO.Path]::Combine($menu,'AwesomeDive.lnk')
    $key = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\PogoConnect'
    $quiet = $Silent -or $NoLaunch
    $release = '0.41.0'
    $verb = if ($Remove) { '卸载' } else { '安装' }
    Assert-PogoPath $root
    Assert-PogoPath $link

    $previous = Get-PogoRegistration $key $root
    $old = $null
    if ($previous) {
        $legacy = [version]$previous.DisplayVersion -lt [version]'0.8.3'
        $old = Get-PogoManifest $root $previous.ManifestSha256 -Legacy:$legacy
        Test-PogoFiles $root $old
        if (!$Remove -and [version]$previous.DisplayVersion -gt [version]$release) { throw '不支持覆盖较新版本。' }
    } elseif ($Remove -or (Test-Path -LiteralPath $root)) {
        throw '无法确认安装目录归属。请核对当前账号和安装路径。'
    }

    if ($Remove) {
        if ($PSScriptRoot -ne $root) { throw '请从已安装目录或 Windows 设置中卸载。' }
    } else {
        if ($PSScriptRoot -eq $root) { throw '请从解压后的发布目录运行安装程序。' }
        $package = Get-PogoManifest $PSScriptRoot
        Test-PogoFiles $PSScriptRoot $package
    }

    $shell = New-Object -ComObject WScript.Shell
    $hasLink = Test-Path -LiteralPath $link
    $ownedLink = $false
    if ($hasLink) {
        $shortcut = $shell.CreateShortcut($link)
        if (!$previous -or $previous.DisplayName -ne 'AwesomeDive' -or $shortcut.TargetPath -notin @($exe,$launcher)) {
            throw '已存在其他同名快捷方式。请先检查开始菜单。'
        }
        $ownedLink = Test-PogoDefaultShortcut $shortcut $shortcut.TargetPath 'AwesomeDive'
    }

    if (!$quiet) {
        Add-Type -AssemblyName System.Windows.Forms
        $info = if ($Remove) { '保留用户设置和设备身份。若要解绑，请先在服务器及本机移除设备。' } elseif ($previous) { '原地升级并保留本机设置和设备身份。' } else { '仅为当前用户安装。安装后手动配对。' }
        $answer = [Windows.Forms.MessageBox]::Show("确认$verb AwesomeDive？`r`n$root`r`n`r`n$info", 'AwesomeDive', 'OKCancel', 'Question')
        if ($answer -ne 'OK') { return }
    }
    foreach ($p in (Get-Process -Name PogoDive,PogoConnect,Pogo.WindowsClient,awesomedive-voice -ErrorAction SilentlyContinue)) {
        if ($p.Path -in @($exe,$launcher,[IO.Path]::Combine($root,'worker','awesomedive-voice.exe')) -or $p.Path -eq [IO.Path]::Combine($root,'worker','Pogo.WindowsClient.exe')) {
            throw '请从系统托盘退出 AwesomeDive 或旧版客户端后重试。'
        }
    }

    $backup = $root + '.previous-' + [guid]::NewGuid().ToString('N')
    if ($Remove) {
        # Retire the whole verified tree first. A lock on the install path
        # must not leave a partial application or remove the menu entry.
        [IO.Directory]::Move($root, $backup)
        try {
            $run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run', $true)
            if ($run) {
                try {
                    if ($run.GetValue('PogoConnect') -in @(('"' + $launcher + '" --tray'),('"' + $exe + '" --tray'))) { $run.DeleteValue('PogoConnect') }
                } finally { $run.Close() }
            }
            Set-PogoRegistration $key $null
            if ($ownedLink) { [IO.File]::Delete($link) }
        } catch {
            [IO.Directory]::Move($backup, $root)
            Set-PogoRegistration $key $previous
            throw
        }
        Remove-PogoPackage $backup $old
        if ($ownedLink) { Send-PogoShellUpdate $link 4 } # SHCNE_DELETE
    } else {
        $stage = $root + '.stage-' + [guid]::NewGuid().ToString('N')
        $powershell = [IO.Path]::Combine([Environment]::SystemDirectory,'WindowsPowerShell','v1.0','powershell.exe')
        $command = '"' + $powershell + '" -NoProfile -ExecutionPolicy RemoteSigned -File "' + $root + '\Uninstall.ps1"'
        $values = @{
            PogoId = 'B763D21A-2024-4517-B35D-B44D8388560A'
            DisplayName = 'AwesomeDive'
            Publisher = 'Pogo'
            DisplayVersion = $release
            DisplayIcon = $icon + ',0'
            InstallLocation = $root
            ManifestSha256 = $package.Hash
            InstallDate = Get-Date -Format 'yyyyMMdd'
            UninstallString = $command
            QuietUninstallString = $command + ' -Silent'
            NoModify = 1
            NoRepair = 1
        }
        $replaced = $installed = $registered = $createdLink = $false
        [void][IO.Directory]::CreateDirectory($stage)
        try {
            Copy-PogoPackage $PSScriptRoot $stage $package
            if ($previous) {
                [IO.Directory]::Move($root, $backup)
                $replaced = $true
            }
            [IO.Directory]::Move($stage, $root)
            $installed = $true
            if (!$hasLink) {
                $shortcut = $shell.CreateShortcut($link)
                $shortcut.TargetPath = $exe
                $shortcut.WorkingDirectory = $root
                $shortcut.Description = 'AwesomeDive'
                $shortcut.IconLocation = $icon + ',0'
                $shortcut.Save()
                $createdLink = $true
            }
            $registered = $true
            Set-PogoRegistration $key $values
            if ($ownedLink) {
                $shortcut.TargetPath = $exe
                $shortcut.IconLocation = $icon + ',0'
                $shortcut.Save()
            }
            if ($previous -and $previous.DisplayName -in @('Pogo Connect','Pogo Dive')) {
                Remove-PogoLegacyShortcut $shell $menu $launcher $previous.DisplayName
            }
        } catch {
            if ($registered) { Set-PogoRegistration $key $previous }
            if ($createdLink) { [IO.File]::Delete($link) }
            if ($installed) { [IO.Directory]::Move($root, $stage) }
            if ($replaced) { [IO.Directory]::Move($backup, $root) }
            throw
        } finally {
            if ([IO.Directory]::Exists($stage)) { Remove-PogoPackage $stage $package }
        }
        if ($replaced) { Remove-PogoPackage $backup $old }
        # SHCNE_CREATE for new files and SHCNE_UPDATEITEM for replaced files.
        if ($old -and $old.Files.ContainsKey('PogoDive.ico')) { Send-PogoShellUpdate $icon 0x2000 }
        else { Send-PogoShellUpdate $icon 2 }
        if ($old -and $old.Files.ContainsKey('PogoDive.exe')) { Send-PogoShellUpdate $exe 0x2000 }
        else { Send-PogoShellUpdate $exe 2 }
        if ($replaced) { Send-PogoShellUpdate $launcher 0x2000 }
        if ($createdLink) { Send-PogoShellUpdate $link 2 }
        elseif ($ownedLink) { Send-PogoShellUpdate $link 0x2000 }
    }

    Write-Output ("AwesomeDive " + $release + " $verb" + "完成 " + $root)
    if (!$quiet) { [void][Windows.Forms.MessageBox]::Show("AwesomeDive 已$verb。", 'AwesomeDive') }
    if (!$Remove -and !$quiet) { Start-Process -FilePath $exe -WorkingDirectory $root }
}

if ($MyInvocation.InvocationName -ne '.') {
    $ErrorActionPreference = 'Stop'
    $mutex = [Threading.Mutex]::new($false, 'Local\Pogo.Connect.Setup')
    $locked = $false
    try {
        try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
        if (!$locked) { throw '已有安装或卸载操作正在进行。' }
        Invoke-PogoSetup
    } catch {
        if (!$Silent -and !$NoLaunch) {
            Add-Type -AssemblyName System.Windows.Forms
            [void][Windows.Forms.MessageBox]::Show($_.Exception.Message, 'AwesomeDive', 'OK', 'Error')
        }
        throw
    } finally {
        if ($locked) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
