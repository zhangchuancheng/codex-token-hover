# Installs only the current user's hover tool and the desktop app activation trigger.
$ErrorActionPreference = 'Stop'
$binary = Join-Path $PSScriptRoot 'artifacts\CodexTokenHover.exe'
if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) {
    throw '请先运行 build.ps1。'
}
$package = Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1
if (-not $package) { throw '找不到 Windows 版 Codex 桌面应用。' }
$application = $package.PackageFamilyName + '!App'
$log = 'Microsoft-Windows-AppModel-Runtime/Admin'
$condition = "*[System[EventID=201] and EventData[Data[@Name='ApplicationName']='$application']]"
$scheduler = New-Object -ComObject Schedule.Service
$scheduler.Connect()
$folder = $scheduler.GetFolder('\')
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$task = "CodexTokenHover-$sid"
$dir = Join-Path $env:LOCALAPPDATA 'CodexTokenHover'
$exe = Join-Path $dir 'CodexTokenHover.exe'
$existing = $folder.GetTasks(1) | Where-Object { $_.Name -eq $task }
if ($existing -and ($existing.Definition.Actions.Count -ne 1 -or $existing.Definition.Actions.Item(1).Path -ne $exe)) {
    throw '同名计划任务指向了其他程序，已停止安装。'
}
if ((Test-Path -LiteralPath $dir) -and ((Get-Item -LiteralPath $dir).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw '安装位置是链接，已停止安装。'
}
New-Item -Path $dir -ItemType Directory -Force | Out-Null
$definition = $scheduler.NewTask(0)
$definition.RegistrationInfo.Description = 'Codex 用量悬停提示。打开桌面应用时读取本机用量，应用退出后自动停止。'
$definition.Principal.UserId = $sid
$definition.Principal.LogonType = 3 # Interactive user
$definition.Principal.RunLevel = 0
$definition.Settings.ExecutionTimeLimit = 'PT0S'
$definition.Settings.StopIfGoingOnBatteries = $false
$definition.Settings.DisallowStartIfOnBatteries = $false
$definition.Settings.AllowDemandStart = $true
$definition.Settings.MultipleInstances = 2 # Ignore new activations while running
$definition.Settings.Enabled = $true
$trigger = $definition.Triggers.Create(0)
$trigger.Subscription = "<QueryList><Query Id='0' Path='$log'><Select Path='$log'>$condition</Select></Query></QueryList>"
$trigger.Enabled = $true
$action = $definition.Actions.Create(0)
$action.Path = $exe
$action.WorkingDirectory = $dir
$action.Arguments = '--follow'

if ($existing -and $existing.State -eq 4) {
    $old = @(Get-Process -Name CodexTokenHover -ErrorAction SilentlyContinue | Where-Object Path -eq $exe)
    $existing.Stop(0)
    # The scheduler can report "Ready" before the process has released its image.
    foreach ($instance in $old) {
        if (-not $instance.WaitForExit(5000)) { throw '旧版尚未退出。' }
    }
    for ($i=0; $i -lt 50 -and $existing.State -eq 4; $i++) { Start-Sleep -Milliseconds 100 }
    if ($existing.State -eq 4) { throw '旧版仍在运行。' }
}
for ($attempt=0; $attempt -lt 20; $attempt++) {
    try {
        Copy-Item -LiteralPath $binary -Destination $exe -Force
        break
    } catch [System.IO.IOException] {
        if ($attempt -eq 19) { throw }
        Start-Sleep -Milliseconds 150
    }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination $dir -Force
if ((Get-FileHash -LiteralPath $exe).Hash -ne (Get-FileHash -LiteralPath $binary).Hash) { throw '文件校验失败。' }
$job = $folder.RegisterTaskDefinition($task, $definition, 6, $sid, $null, 3, $null)
# The desktop may be running in the tray. Exclude the bundled resources\codex.exe CLI.
$sessionId = (Get-Process -Id $PID).SessionId
$running = Get-Process -Name ChatGPT,Codex,ChatGPT-Desktop -ErrorAction SilentlyContinue |
    Where-Object { $_.SessionId -eq $sessionId -and $_.Path -like ($package.InstallLocation + '\*') -and
        $_.Path -notlike '*\resources\codex.exe' }
if ($running -and $job.State -ne 4) { $null = $job.Run($null) }
Write-Output "Installed $exe"
Write-Output "Trigger $application, enabled=$($job.Enabled)"
