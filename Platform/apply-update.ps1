param(
    [Parameter(Mandatory)][int]$TargetPid,
    [Parameter(Mandatory)][string]$SourceDir,
    [Parameter(Mandatory)][string]$InstallDir,
    [Parameter(Mandatory)][string]$BackupDir,
    [Parameter(Mandatory)][string]$ResultFile,
    [Parameter(Mandatory)][string]$NewVersion,
    [Parameter(Mandatory)][string]$PreviousVersion,
    [ValidateRange(500,60000)][int]$StartupTimeoutMs = 20000
)
$ErrorActionPreference = 'Stop'
$manifestName = '.update-manifest.txt'
$encoding = New-Object System.Text.UTF8Encoding($false)
function Save-Result([bool]$success, [string]$message) {
    $data = @{ Success=$success; TargetVersion=$NewVersion; PreviousVersion=$PreviousVersion
        ErrorMessage=$message; RecordedAt=[DateTimeOffset]::UtcNow.ToString('o') } | ConvertTo-Json
    [IO.File]::WriteAllText("$ResultFile.tmp", $data, $encoding)
    Move-Item -LiteralPath "$ResultFile.tmp" -Destination $ResultFile -Force
}
function Safe-Path([string]$baseDir, [string]$relative) {
    $baseDir = [IO.Path]::GetFullPath($baseDir).TrimEnd('\')
    $full = [IO.Path]::GetFullPath([IO.Path]::Combine($baseDir, $relative))
    if ([IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or
        ($relative -split '[/\\]' | Where-Object { $_ -eq '' -or $_ -match '[. ]$|^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)' }) -or
        !$full.StartsWith($baseDir + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid update manifest path' }
    for ($part = $full; $part; $part = [IO.Path]::GetDirectoryName($part)) {
        $entry = Get-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        if ($entry -and ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Linked update path' }
    }
    return $full
}
function Copy-WithRetry([string]$from, [string]$to) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
    for ($attempt=0; ; $attempt++) {
        try { [IO.File]::Copy($from, $to, $true); return }
        catch { if ($attempt -ge 5) { throw }; Start-Sleep -Milliseconds 400 }
    }
}
function File-Digest([string]$path) {
    $stream = [IO.File]::OpenRead($path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [Convert]::ToBase64String($sha.ComputeHash($stream)) }
    finally { $sha.Dispose(); $stream.Dispose() }
}
$newFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$oldFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$touched = [Collections.Generic.List[string]]::new()
$canRestart = $false
$candidate = $ready = $committed = $null
try {
    $old = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
    if ($old -and !$old.WaitForExit(20000)) { throw 'Timed out waiting for QuotaMonitor to exit' }
    Start-Sleep -Milliseconds 300
    $canRestart = $true
    $source = [IO.Path]::GetFullPath($SourceDir).TrimEnd('\') + '\'
    $installRoot = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\') + '\'
    $backupRoot = [IO.Path]::GetFullPath($BackupDir).TrimEnd('\') + '\'
    if ($source.StartsWith($installRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $backupRoot.StartsWith($installRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $installRoot.StartsWith($backupRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Overlapping update directories' }
    $exe = Safe-Path $InstallDir 'QuotaMonitor.exe'
    if (![IO.File]::Exists((Safe-Path $source 'QuotaMonitor.exe'))) { throw 'Missing application executable' }
    $manifest = Safe-Path $InstallDir $manifestName
    $hasManifest = [IO.File]::Exists($manifest)
    if ($hasManifest) {
        foreach ($name in [IO.File]::ReadAllLines($manifest)) {
            if ($name -eq '') { continue }
            [void](Safe-Path $InstallDir $name)
            [void]$oldFiles.Add($name.Replace('/', '\'))
        }
    }
    foreach ($file in (Get-ChildItem -LiteralPath $source -Recurse -File -Force)) {
        $name = $file.FullName.Substring($source.Length)
        [void](Safe-Path $source $name)
        if ($name -ne $manifestName) { [void]$newFiles.Add($name) }
    }
    $affected = [Collections.Generic.HashSet[string]]::new($newFiles, [StringComparer]::OrdinalIgnoreCase)
    $affected.UnionWith($oldFiles)
    [void]$affected.Add($manifestName)
    foreach ($name in $affected) {
        $dest = Safe-Path $InstallDir $name
        if ([IO.File]::Exists($dest)) {
            if ($hasManifest -and !$oldFiles.Contains($name) -and $name -ne $manifestName) { throw "Existing unmanaged file: $name" }
        }
    }
    [void][IO.Directory]::CreateDirectory($BackupDir)
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($installRoot)
    while ($pending.Count) {
        foreach ($entry in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            if ($entry.PSIsContainer) { $pending.Push($entry.FullName); continue }
            $name = $entry.FullName.Substring($installRoot.Length)
            if ($entry.Extension -eq '.log' -and !$affected.Contains($name)) { continue }
            Copy-WithRetry (Safe-Path $installRoot $name) (Safe-Path $BackupDir $name)
        }
    }
    foreach ($name in $newFiles) {
        $dest = Safe-Path $InstallDir $name
        $touched.Add($name)
        Copy-WithRetry (Safe-Path $source $name) $dest
    }
    foreach ($name in $oldFiles) {
        if ($name -eq $manifestName -or $newFiles.Contains($name)) { continue }
        $dest = Safe-Path $InstallDir $name
        if ([IO.File]::Exists($dest)) { [IO.File]::Delete($dest); $touched.Add($name) }
    }
    $touched.Add($manifestName)
    [IO.File]::WriteAllLines($manifest, [string[]]($newFiles | Sort-Object), $encoding)

    # Only the new version, after creating its tray and entering the UI loop, can confirm this attempt.
    $ticket = [Guid]::NewGuid().ToString('N')
    $prefix = "Local\QuotaMonitor.Update.$ticket.$NewVersion"
    $ready = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, "$prefix.Ready")
    $committed = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, "$prefix.Committed")
    $candidate = Start-Process -FilePath $exe -WorkingDirectory $InstallDir -WindowStyle Hidden -PassThru -ArgumentList '--update-start',$ticket
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (!$ready.WaitOne(100)) {
        if ($candidate.HasExited) { throw 'New version exited before startup confirmation' }
        if ($watch.ElapsedMilliseconds -ge $StartupTimeoutMs) { throw 'Timed out waiting for new version startup' }
    }
    if ($candidate.WaitForExit(1500)) { throw 'New version exited immediately after startup' }
    Save-Result $true ''
    [void]$committed.Set()
} catch {
    $reason = $_.Exception.Message
    $rollbackOK = $true
    # Never overwrite a running image. Only stop the child created by this attempt.
    if ($candidate -and !$candidate.HasExited) {
        try {
            $candidate.Kill()
            if (!$candidate.WaitForExit(5000)) { throw 'New version is still running' }
        } catch {
            if (!$candidate.HasExited) {
                Save-Result $false "$reason; unable to stop new version; backup retained at $BackupDir"
                exit 1
            }
        }
    }
    $touched.Reverse()
    foreach ($name in $touched) {
        try {
            $saved = Safe-Path $BackupDir $name
            $dest = Safe-Path $InstallDir $name
            if ([IO.File]::Exists($saved)) {
                if (![IO.File]::Exists($dest) -or (File-Digest $saved) -ne (File-Digest $dest)) {
                    Copy-WithRetry $saved $dest
                }
            }
            elseif ([IO.File]::Exists($dest)) { [IO.File]::Delete($dest) }
        } catch {
            $rollbackOK = $false
            $reason += "; restoring $name failed: " + $_.Exception.Message
        }
    }
    if (!$rollbackOK) { $reason += "; backup retained at $BackupDir" }
    Save-Result $false $reason
    if ($canRestart -and $rollbackOK) {
        $original = Safe-Path $InstallDir 'QuotaMonitor.exe'
        if ([IO.File]::Exists($original)) { Start-Process -FilePath $original -WorkingDirectory $InstallDir -WindowStyle Hidden }
    }
    exit 1
} finally {
    if ($candidate) { $candidate.Dispose() }
    if ($ready) { $ready.Dispose() }
    if ($committed) { $committed.Dispose() }
}
