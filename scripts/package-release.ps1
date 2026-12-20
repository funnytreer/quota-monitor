[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')][string]$Version,
    [string]$OutputDir = 'artifacts'
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$output = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir))
[void][IO.Directory]::CreateDirectory($output)
$workRoot = [IO.Path]::GetFullPath((Join-Path $repo 'obj\release-packaging'))
$work = Join-Path $workRoot ([Guid]::NewGuid().ToString('N'))
$publish = Join-Path $work 'publish'
[void][IO.Directory]::CreateDirectory($publish)
try {
    $project = Join-Path $repo 'QuotaMonitor.csproj'
    $build = (Join-Path $work 'bin') + [IO.Path]::DirectorySeparatorChar
    & dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false "-p:Version=$Version" -p:IncludeSourceRevisionInInformationalVersion=false -p:DebugSymbols=false -p:DebugType=None "-p:BaseOutputPath=$build" -o $publish
    if ($LASTEXITCODE) { throw "dotnet publish failed ($LASTEXITCODE)" }
    foreach ($required in 'QuotaMonitor.exe','QuotaMonitor.dll','coreclr.dll','PresentationFramework.dll','WebView2Loader.dll') {
        if (!(Get-ChildItem -LiteralPath $publish -Recurse -File -Filter $required)) { throw "Missing $required" }
    }
    $files = Get-ChildItem -LiteralPath $publish -File -Force -Recurse | ForEach-Object { $_.FullName.Substring($publish.Length + 1) } | Sort-Object
    $encoding = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllLines((Join-Path $publish '.update-manifest.txt'), [string[]]$files, $encoding)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $name = "QuotaMonitor-win-x64-v$Version.zip"
    $zip = Join-Path $work $name
    [IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $work 'SHA256SUMS.txt'), "$hash  $name" + [Environment]::NewLine, $encoding)
    Copy-Item -LiteralPath $zip -Destination (Join-Path $output $name) -Force
    Copy-Item -LiteralPath (Join-Path $work 'SHA256SUMS.txt') -Destination (Join-Path $output 'SHA256SUMS.txt') -Force
    Write-Output "$hash  $name"
} finally {
    $resolved = (Resolve-Path -LiteralPath $work).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $workRoot -and [IO.Path]::GetFileName($resolved) -match '^[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
