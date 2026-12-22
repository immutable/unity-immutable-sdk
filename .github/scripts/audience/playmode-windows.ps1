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
# until the 45 minute job limit. A Unity that does not start exits 1.
#
# The logs and artifacts are public, so Unity's license token and serial are
# masked and only this project's own Player.log is copied.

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

# These are started by whichever job needs them first and serve the other jobs
# on this runner too, so they are never stopped here.
$sharedServices = @('Unity.Licensing.Client.exe', 'mspdbsrv.exe')

# The test player is not reliably in Unity's process tree, so it is also found
# by its path inside this job's workspace. Other jobs on the runner are left alone.
function Get-WorkspaceProcessId {
    $all = @(Get-CimInstance Win32_Process -OperationTimeoutSec 30 -ErrorAction SilentlyContinue)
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
        if ($protected.ContainsKey($id) -or $proc.Name -in $sharedServices) { continue }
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
            if ($protected.ContainsKey($id) -or $child.Name -in $sharedServices -or $child.CreationDate -lt $parent.CreationDate) { continue }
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
$p = $null
try {
    $p = Start-Process -FilePath $env:UNITY_PATH -ArgumentList $unityArgs -PassThru -NoNewWindow -ErrorAction Stop
    # Reading Handle keeps ExitCode available after a PassThru start without -Wait.
    $null = $p.Handle
} catch {
    Write-Output "::error::Unity did not start: $($_.Exception.Message)"
    exit 1
}

$timedOut = $false
try {
    $timedOut = -not $p.WaitForExit($timeoutMs)
    if ($timedOut) {
        Write-Output "::error::PlayMode run timed out after $timeoutMin minutes and was killed"
    }
} finally {
    Invoke-WorkspaceCleanup
}
if ($timedOut) {
    # The process list can come back empty, so Unity itself is stopped directly too.
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
    $null = $p.WaitForExit(10000)
}

# Unity's license client prints an access token prefix and a partly hidden serial.
. "$PSScriptRoot\mask-license-token.ps1"
Hide-LicenseSecretInFile $logFile

Write-Output "::group::Unity log"
Get-Content $logFile -ErrorAction SilentlyContinue | ForEach-Object { Hide-LicenseSecret $_ } | Write-Output
Write-Output "::endgroup::"
Write-Output "Unity exited with code $($p.ExitCode)"

# Copy Player.log into artifacts so HTTP traces and OnError fires survive. Only
# this project's own folder: the runner is shared and the artifact is public.
# Unity rewrites some characters in these names, so a rename can miss the log,
# but it never copies another product's.
function Get-ProjectSetting {
    param([string]$Name)
    $hit = Select-String -Path 'examples/audience/ProjectSettings/ProjectSettings.asset' -Pattern "^  ${Name}: (.+)$" -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($hit) { $hit.Matches[0].Groups[1].Value.Trim() }
}
$company = Get-ProjectSetting 'companyName'
$product = Get-ProjectSetting 'productName'
if ($company -and $product) {
    $ownLog = "$env:USERPROFILE\AppData\LocalLow\$company\$product\Player.log"
    if (Test-Path -LiteralPath $ownLog) {
        Copy-Item -LiteralPath $ownLog -Destination "artifacts/Player-$product.log" -ErrorAction SilentlyContinue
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
$exitCode = $p.ExitCode
if ($null -eq $exitCode) {
    Write-Output "::error::Unity's exit code is not available"
    exit 1
}
exit $exitCode
