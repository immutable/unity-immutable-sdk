# Runs the audience PlayMode tests on Windows. Captures Player.log into artifacts/.
# Surfaces Unity compile errors as ::error:: annotations.
# Workflow caller: .github/workflows/test-audience-sample-app.yml (playmode job).
#
# Inputs (env): UNITY_PATH (set by install-unity-windows.ps1), TARGET,
# PLAYMODE_TIMEOUT_MINUTES (optional, default 16).
#
# A run that outlives the timeout is killed and the script exits 124. The pwsh
# step turns any code other than 0 or 1 into 1, so the step shows 1 and the
# ::error:: line is the signal.
# A passing run takes 2 to 7 minutes, so 16 leaves a safe margin. Unity logs its
# own player timeout but then never exits, so a hung run would otherwise sit
# until the 45 minute job limit.

$ErrorActionPreference = 'Continue'
$workspace = "$pwd"
$logFile = "$workspace\artifacts\unity.log"
$resultsFile = "$workspace\artifacts\test-results.xml"

New-Item -ItemType Directory -Force -Path artifacts | Out-Null

$timeoutMin = 16.0
if ($env:PLAYMODE_TIMEOUT_MINUTES -match '^\d+(\.\d+)?$' -and [double]$env:PLAYMODE_TIMEOUT_MINUTES -gt 0) {
    $timeoutMin = [double]$env:PLAYMODE_TIMEOUT_MINUTES
}
$timeoutMs = [int][math]::Max(1000, $timeoutMin * 60 * 1000)

# The test player is not reliably in Unity's process tree, so it is also found
# by its path inside this job's workspace. Other jobs on the runner are left alone.
function Get-WorkspaceProcessId {
    $all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)
    $byId = @{}
    $children = @{}
    foreach ($proc in $all) {
        $byId[[int]$proc.ProcessId] = $proc
        $parentId = [int]$proc.ParentProcessId
        if (-not $children.ContainsKey($parentId)) { $children[$parentId] = @() }
        $children[$parentId] += $proc
    }

    # Never stop this shell or the runner processes above it.
    $protected = @{}
    $id = $PID
    while ($id -gt 0 -and $byId.ContainsKey($id) -and -not $protected.ContainsKey($id)) {
        $protected[$id] = $true
        $id = [int]$byId[$id].ParentProcessId
    }

    $found = [System.Collections.Generic.HashSet[int]]::new()
    $queue = [System.Collections.Generic.Queue[object]]::new()
    foreach ($proc in $all) {
        $id = [int]$proc.ProcessId
        if ($protected.ContainsKey($id)) { continue }
        $inWorkspace = $proc.ExecutablePath -and
            $proc.ExecutablePath.StartsWith("$workspace\", [System.StringComparison]::OrdinalIgnoreCase)
        $ownsResults = $proc.CommandLine -and $proc.CommandLine.Contains($resultsFile)
        if (($inWorkspace -or $ownsResults) -and $found.Add($id)) { $queue.Enqueue($proc) }
    }
    while ($queue.Count -gt 0) {
        $parent = $queue.Dequeue()
        foreach ($child in $children[[int]$parent.ProcessId]) {
            $id = [int]$child.ProcessId
            # A child older than its parent is a reused PID, not a descendant.
            if ($protected.ContainsKey($id) -or $child.CreationDate -lt $parent.CreationDate) { continue }
            if ($found.Add($id)) { $queue.Enqueue($child) }
        }
    }
    $found
}

function Invoke-WorkspaceCleanup {
    $ids = @(Get-WorkspaceProcessId)
    if ($ids.Count -eq 0) { return }
    Write-Output "stopping $($ids.Count) process(es) left in this workspace"
    foreach ($id in $ids) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
}

# A cancelled run never reaches its own cleanup, so stop what it left behind.
Invoke-WorkspaceCleanup

$unityArgs = @(
    '-batchmode','-nographics',
    '-projectPath','examples/audience',
    '-runTests',
    '-testPlatform',$env:TARGET,
    '-testResults',$resultsFile,
    '-logFile',$logFile
)
Write-Output "Launching Unity: $env:UNITY_PATH $($unityArgs -join ' ')"
$p = Start-Process -FilePath $env:UNITY_PATH -ArgumentList $unityArgs -PassThru -NoNewWindow
# Reading Handle keeps ExitCode available after a PassThru start without -Wait.
$null = $p.Handle

$timedOut = $false
try {
    $timedOut = -not $p.WaitForExit($timeoutMs)
    if ($timedOut) {
        Write-Output "::error::PlayMode run timed out after $timeoutMin minutes and was killed"
    }
} finally {
    Invoke-WorkspaceCleanup
}
if ($timedOut) { $null = $p.WaitForExit(10000) }

Write-Output "::group::Unity log"
Get-Content $logFile -ErrorAction SilentlyContinue | Write-Output
Write-Output "::endgroup::"
Write-Output "Unity exited with code $($p.ExitCode)"

# Copy Player.log files into artifacts so HTTP traces and OnError fires survive.
$src = "$env:USERPROFILE\AppData\LocalLow"
if (Test-Path $src) {
    Get-ChildItem -Path $src -Recurse -Filter "Player.log" -ErrorAction SilentlyContinue |
        ForEach-Object {
            $name = $_.Directory.Name
            Copy-Item -Path $_.FullName -Destination "artifacts/Player-$name.log" -ErrorAction SilentlyContinue
        }
}

# Promote Unity compile errors to ::error:: annotations. Sanitize '::' so log
# lines containing workflow commands cannot terminate the annotation early.
if (Test-Path $logFile) {
    Get-Content $logFile |
        Select-String -Pattern '(error CS\d+:|Compilation failed:)' |
        ForEach-Object { $_.Line.Trim() } |
        Sort-Object -Unique |
        ForEach-Object {
            $sanitized = $_ -replace '::', '%3A%3A'
            Write-Output "::error::$sanitized"
        }
}

if ($timedOut) { exit 124 }
exit $p.ExitCode
