#Requires -Version 7.0
param([Parameter(Mandatory)][string]$Executable)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
if ((Split-Path -Leaf $exe) -ne 'GameCloudSync.exe') { throw 'Expected a published GameCloudSync.exe' }
if (Get-Process -Name GameCloudSync -ErrorAction SilentlyContinue) {
    throw 'GameCloudSync is already running. Skipping to avoid waking up a different instance.'
}
$base = Join-Path $PSScriptRoot '../build'
$test = New-Item -ItemType Directory -Path (Join-Path $base "portable-test-$([guid]::NewGuid().ToString('N'))")
$dir = $test.FullName
Write-Output "Isolated test data in $dir"
$copy = Join-Path $dir 'GameCloudSync.exe'
Copy-Item -LiteralPath $exe -Destination $copy
$save = Join-Path $dir 'save'
$cloud = Join-Path $dir 'cloud'
$game = '样例游戏'
$versions = Join-Path $cloud $game
$remote = Join-Path $versions 'save_20261201_101010'
$nested = Join-Path $dir 'other/profile'
$rollback = Join-Path $dir 'rollback'
$latest = Join-Path $cloud 'rollback/save_20261201_102020'
foreach ($folder in @($save, $remote, $nested, $rollback, $latest)) {
    New-Item -ItemType Directory -Path $folder | Out-Null
}
$localSlot = Join-Path $save 'slot'
$remoteSlot = Join-Path $remote 'slot'
$nestedSlot = Join-Path $nested 'keep'
$before = [DateTimeOffset]::UtcNow.AddHours(-2)
[IO.File]::WriteAllText($localSlot, 'local')
[IO.File]::SetLastWriteTimeUtc($localSlot, $before.UtcDateTime)
[IO.File]::WriteAllText($remoteSlot, 'remote')
[IO.File]::SetLastWriteTimeUtc($remoteSlot, $before.AddHours(1).UtcDateTime)
[IO.File]::WriteAllText($nestedSlot, 'keep')
[IO.File]::WriteAllText("$rollback/slot", 'chapter 1')
[IO.File]::SetLastWriteTimeUtc("$rollback/slot", $before.UtcDateTime)
[IO.File]::WriteAllText("$latest/slot", 'chapter 9')
@{
    language = 'zh-CN'
    cloud_root = $cloud
    auto_sync_on_startup = $true
    auto_check_updates = $false
    webdav_password = 'isolated-test-only'
    auto_backup_config_to_cloud = $false
    autostart = $false
    background_mode = $false
    games = @(
        @{ name = $game; save = $save; max_backups = 1; backup_methods = @('onedrive') }
        @{ name = 'outer'; save = (Split-Path -Parent $nested) }
        @{ name = 'inner'; save = $nested; paused = $true }
        @{ name = 'rollback'; save = $rollback }
    )
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$dir/config.json" -Encoding utf8
@{ $game = $before.ToUnixTimeSeconds(); rollback = -1 } | ConvertTo-Json | Set-Content -LiteralPath "$dir/sync-state.json" -Encoding utf8
function Wait-TestState([scriptblock]$Check, [string]$Label) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if ($proc.HasExited -or (Test-Path -LiteralPath "$dir/crash.log")) { throw "Startup failed during $Label" }
        if (& $Check) { Write-Output "PASS $Label"; return }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out during $Label"
}
$proc = Start-Process -FilePath $copy -ArgumentList '--minimized' -WorkingDirectory $dir -WindowStyle Hidden -PassThru
try {
    Wait-TestState { (Test-Path -LiteralPath $localSlot) -and [IO.File]::ReadAllText($localSlot) -eq 'remote' } 'startup restore'
    $original = @(Get-ChildItem -LiteralPath "$dir/restore-snapshots/$game" -File -Recurse -Filter slot)
    if ($original.Count -ne 1 -or [IO.File]::ReadAllText($original[0].FullName) -ne 'local') { throw 'Incorrect snapshot' }
    Write-Output 'PASS snapshot before restore'
    Start-Sleep -Milliseconds 800
    [IO.File]::WriteAllText($localSlot, 'next')
    Wait-TestState {
        $dirs = @(Get-ChildItem -LiteralPath $versions -Directory -Filter 'save_*')
        $dirs.Count -eq 1 -and $dirs[0].FullName -ne $remote -and
            [IO.File]::ReadAllText((Join-Path $dirs[0].FullName 'slot')) -eq 'next'
    } 'monitoring resumed and retention enforced'
    if ((Test-Path -LiteralPath "$cloud/outer") -or [IO.File]::ReadAllText($nestedSlot) -ne 'keep' -or
        !(Select-String -LiteralPath "$dir/logs/gamecloudsync.log" -SimpleMatch 'inner' -Quiet)) {
        throw 'Nested save protection failed'
    }
    Write-Output 'PASS nested save blocked'
    if ([IO.File]::ReadAllText("$rollback/slot") -ne 'chapter 1' -or
        [IO.File]::ReadAllText("$latest/slot") -ne 'chapter 9' -or
        (Get-Content -LiteralPath "$dir/sync-state.json" -Raw | ConvertFrom-Json).rollback -ne -1) {
        throw 'The rollback was not preserved'
    }
    Write-Output 'PASS rollback survives startup'
    if (!(Test-Path -LiteralPath "$dir/.gcs_webdav.cred") -or
        (Select-String -LiteralPath "$dir/config.json","$dir/config.json.bak" -SimpleMatch 'isolated-test-only' -Quiet)) {
        throw 'Legacy credential migration did not complete'
    }
    Write-Output 'PASS isolated legacy password migration'
} finally {
    if (!$proc.HasExited -and $proc.Path -eq $copy) {
        $proc.Kill()
        $proc.WaitForExit()
    }
}
