#Requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')]
    [string[]] $Runtime = @('win-x64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64'),
    [string] $OutputDirectory = '',
    [switch] $SkipPublish
)
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repository '.llm-huddle/releases' }
$releaseRoot = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($releaseRoot) | Out-Null
$project = Join-Path $repository 'src/LlmHuddle.Cli/LlmHuddle.Cli.csproj'
$metadata = @()

function Test-NativeArchitecture([string] $File, [string] $Rid) {
    $stream = [IO.File]::OpenRead($File)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        if ($Rid.StartsWith('win-')) {
            if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Not a PE executable: $Rid" }
            $stream.Position = 0x3c
            $peOffset = $reader.ReadInt32()
            $stream.Position = $peOffset
            if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) { throw "Incorrect PE x64 architecture: $Rid" }
        }
        elseif ($Rid.StartsWith('linux-')) {
            if ($reader.ReadUInt32() -ne 0x464c457f -or $reader.ReadByte() -ne 2 -or $reader.ReadByte() -ne 1) { throw "Not a little-endian ELF64 executable: $Rid" }
            $stream.Position = 18
            $expected = if ($Rid.EndsWith('arm64')) { 183 } else { 62 }
            if ($reader.ReadUInt16() -ne $expected) { throw "Incorrect ELF architecture: $Rid" }
        }
        else {
            if ($reader.ReadUInt32() -ne 0xfeedfacfL) { throw "Not a 64-bit Mach-O executable: $Rid" }
            $expected = if ($Rid.EndsWith('arm64')) { 0x0100000c } else { 0x01000007 }
            if ($reader.ReadUInt32() -ne $expected) { throw "Incorrect Mach-O architecture: $Rid" }
        }
    }
    finally { $reader.Dispose(); $stream.Dispose() }
}

function Test-EmbeddedTerminalAssets([string] $Assembly) {
    $stream = [IO.File]::OpenRead($Assembly)
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $names = @($reader.ManifestResources | ForEach-Object { $reader.GetString($reader.GetManifestResource($_).Name) })
        $requiredAssets = @('xterm.js', 'xterm.css', 'xterm-LICENSE.txt', 'managed-sessions.js', 'connected-chats.js', 'planning-huddles.js', 'workspace-refresh.js')
        if (Test-Path -LiteralPath (Join-Path $repository 'src/LlmHuddle.Cli/Server/DashboardAssets/dashboard.css')) { $requiredAssets += 'dashboard.css' }
        foreach ($asset in $requiredAssets) {
            if (!@($names | Where-Object { $_.EndsWith(".DashboardAssets.$asset", [StringComparison]::Ordinal) }).Count) {
                throw "Missing embedded terminal UI asset: $asset"
            }
        }
    }
    finally { $pe.Dispose(); $stream.Dispose() }
}

function Copy-ReleaseNotices([string] $Publish, [string] $Rid, $RuntimeConfig) {
    $destination = Join-Path $Publish 'licenses'
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    foreach ($notice in @('Porta.Pty-LICENSE.txt', 'SOURCES.txt')) {
        Copy-Item -LiteralPath (Join-Path $repository "tools/release-assets/licenses/$notice") -Destination (Join-Path $destination $notice)
    }
    if ($Rid.StartsWith('win-')) {
        foreach ($notice in @('ConPTY-LICENSE.txt', 'ConPTY-NOTICE.md')) {
            Copy-Item -LiteralPath (Join-Path $repository "tools/release-assets/licenses/$notice") -Destination (Join-Path $destination $notice)
        }
    }
    Copy-Item -LiteralPath (Join-Path $repository 'src/LlmHuddle.Cli/Server/DashboardAssets/xterm-LICENSE.txt') -Destination (Join-Path $destination 'xterm-LICENSE.txt')
    $assets = Get-Content -LiteralPath (Join-Path $releaseRoot '.build/obj/LlmHuddle.Cli/project.assets.json') -Raw | ConvertFrom-Json
    foreach ($framework in $RuntimeConfig.runtimeOptions.includedFrameworks) {
        $package = $framework.name.ToLowerInvariant() + '.runtime.' + $Rid
        $pack = @($assets.packageFolders.PSObject.Properties.Name | ForEach-Object {
            $candidate = Join-Path $_ "$package/$($framework.version)"
            if (Test-Path -LiteralPath $candidate) { $candidate }
        }) | Select-Object -First 1
        if (!$pack) { throw "Cannot locate exact runtime pack notices: $package/$($framework.version)" }
        $prefix = if ($framework.name -eq 'Microsoft.NETCore.App') { 'dotnet-runtime' } else { 'aspnetcore' }
        foreach ($filename in @('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) {
            $source = Get-ChildItem -LiteralPath $pack -File | Where-Object Name -IEQ $filename | Select-Object -First 1
            if (!$source) { throw "Runtime pack notice missing: $package/$filename" }
            Copy-Item -LiteralPath $source.FullName -Destination (Join-Path $destination "$prefix-$filename")
        }
    }
}

function New-UnixArchive([string] $Source, [string] $Destination, [string] $Name) {
    $stream = [IO.File]::Create($Destination)
    $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionLevel]::Optimal)
    $writer = [System.Formats.Tar.TarWriter]::new($gzip, [System.Formats.Tar.TarEntryFormat]::Pax, $true)
    try {
        $directories = @((Get-Item -LiteralPath $Source)) + @(Get-ChildItem -LiteralPath $Source -Directory -Recurse | Sort-Object FullName)
        foreach ($directory in $directories) {
            $relative = [IO.Path]::GetRelativePath($Source, $directory.FullName).Replace('\', '/')
            $entryName = if ($relative -eq '.') { "$Name/" } else { "$Name/$relative/" }
            $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, $entryName)
            $entry.Mode = [IO.UnixFileMode]493 # 0755, including when packaging on Windows
            $writer.WriteEntry($entry)
        }
        foreach ($file in Get-ChildItem -LiteralPath $Source -File -Recurse | Sort-Object FullName) {
            $relative = [IO.Path]::GetRelativePath($Source, $file.FullName).Replace('\', '/')
            $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, "$Name/$relative")
            $entry.Mode = [IO.UnixFileMode]$(if ($file.Name -in @('llm-huddle', 'createdump', 'add-to-path.sh')) { 493 } else { 420 })
            $inputStream = [IO.File]::OpenRead($file.FullName)
            try { $entry.DataStream = $inputStream; $writer.WriteEntry($entry) }
            finally { $inputStream.Dispose() }
        }
    }
    finally { $writer.Dispose(); $gzip.Dispose(); $stream.Dispose() }
}

function Test-Archive([string] $Archive, [string] $Rid, [string] $Name) {
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if ($Rid.StartsWith('win-')) {
        $zip = [IO.Compression.ZipFile]::OpenRead($Archive)
        try { foreach ($entry in $zip.Entries) { [void]$names.Add($entry.FullName.Replace('\', '/')) } }
        finally { $zip.Dispose() }
    }
    else {
        $stream = [IO.File]::OpenRead($Archive)
        $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionMode]::Decompress)
        $reader = [System.Formats.Tar.TarReader]::new($gzip)
        try {
            while ($entry = $reader.GetNextEntry()) {
                [void]$names.Add($entry.Name)
                if ($entry.Name -in @("$Name/llm-huddle", "$Name/add-to-path.sh") -and [int]$entry.Mode -ne 493) { throw "Executable mode missing: $Rid" }
                if ($entry.Name.StartsWith('/') -or $entry.Name.Split('/') -contains '..') { throw "Unsafe archive path: $Rid" }
            }
        }
        finally { $reader.Dispose(); $gzip.Dispose(); $stream.Dispose() }
    }
    $native = if ($Rid.StartsWith('win-')) { @('llm-huddle.exe', 'hostfxr.dll', 'coreclr.dll', 'e_sqlite3.dll', 'conpty.dll', 'x64/OpenConsole.exe', 'add-to-path.ps1') }
        elseif ($Rid.StartsWith('linux-')) { @('llm-huddle', 'libhostfxr.so', 'libcoreclr.so', 'libe_sqlite3.so', 'libporta_pty.so', 'add-to-path.sh') }
        else { @('llm-huddle', 'libhostfxr.dylib', 'libcoreclr.dylib', 'libe_sqlite3.dylib', 'libporta_pty.dylib', 'add-to-path.sh') }
    $notices = @('licenses/Porta.Pty-LICENSE.txt', 'licenses/xterm-LICENSE.txt', 'licenses/dotnet-runtime-LICENSE.TXT',
        'licenses/dotnet-runtime-THIRD-PARTY-NOTICES.TXT', 'licenses/aspnetcore-LICENSE.TXT', 'licenses/aspnetcore-THIRD-PARTY-NOTICES.TXT', 'licenses/SOURCES.txt')
    if ($Rid.StartsWith('win-')) { $notices += @('licenses/ConPTY-LICENSE.txt', 'licenses/ConPTY-NOTICE.md') }
    foreach ($required in @('llm-huddle.dll', 'llm-huddle.runtimeconfig.json', 'llm-huddle.deps.json', 'Microsoft.AspNetCore.dll', 'DEPLOYMENT.md', 'getting-started.md', 'managed-sessions.md', 'connect-chats.md', 'start-a-huddle.md', 'automatic-replies.md') + $native + $notices) {
        if (!$names.Contains("$Name/$required")) { throw "Archive is missing required self-contained file '$required': $Rid" }
    }
    return $names.Count
}

foreach ($rid in $Runtime) {
    $name = "llm-huddle-$rid"
    $publish = Join-Path $releaseRoot "publish/$name"
    if (!$SkipPublish) {
        Write-Host "Publishing self-contained $rid..."
        & dotnet publish $project --configuration Release --runtime $rid --self-contained true `
            --artifacts-path (Join-Path $releaseRoot '.build') --output $publish `
            -p:PublishSingleFile=false -p:PublishTrimmed=false -p:UseAppHost=true -p:DebugType=None -p:DebugSymbols=false `
            -m:1 -nr:false --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid" }
    }
    Copy-Item -LiteralPath (Join-Path $repository 'docs/binary-releases.md') -Destination (Join-Path $publish 'DEPLOYMENT.md')
    foreach ($guide in @('getting-started.md', 'managed-sessions.md', 'connect-chats.md', 'start-a-huddle.md', 'automatic-replies.md')) {
        Copy-Item -LiteralPath (Join-Path $repository "docs/$guide") -Destination (Join-Path $publish $guide)
    }
    $pathInstaller = if ($rid.StartsWith('win-')) { 'add-to-path.ps1' } else { 'add-to-path.sh' }
    Copy-Item -LiteralPath (Join-Path $repository "tools/release-assets/$pathInstaller") -Destination (Join-Path $publish $pathInstaller)
    $apphost = if ($rid.StartsWith('win-')) { 'llm-huddle.exe' } else { 'llm-huddle' }
    $coreclr = if ($rid.StartsWith('win-')) { 'coreclr.dll' } elseif ($rid.StartsWith('linux-')) { 'libcoreclr.so' } else { 'libcoreclr.dylib' }
    Test-NativeArchitecture (Join-Path $publish $apphost) $rid
    Test-NativeArchitecture (Join-Path $publish $coreclr) $rid
    $pty = if ($rid.StartsWith('win-')) { 'conpty.dll' } elseif ($rid.StartsWith('linux-')) { 'libporta_pty.so' } else { 'libporta_pty.dylib' }
    Test-NativeArchitecture (Join-Path $publish $pty) $rid
    if ($rid.StartsWith('win-')) { Test-NativeArchitecture (Join-Path $publish 'x64/OpenConsole.exe') $rid }
    Test-EmbeddedTerminalAssets (Join-Path $publish 'llm-huddle.dll')
    $runtimeConfig = Get-Content -LiteralPath (Join-Path $publish 'llm-huddle.runtimeconfig.json') -Raw | ConvertFrom-Json
    if (!$runtimeConfig.runtimeOptions.includedFrameworks -or $runtimeConfig.runtimeOptions.frameworks) { throw "Publish is not self-contained: $rid" }
    Copy-ReleaseNotices $publish $rid $runtimeConfig
    # A previous local run may have initialized this publish directory as a workspace.
    # Check before overwriting a good archive, including when -SkipPublish is used.
    $privateEntry = Get-ChildItem -LiteralPath $publish -Force -Recurse | Where-Object {
        ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $_.Name -match '^(\.llm-huddle|\.git|\.env(\..*)?|config\.json|.*\.(db|sqlite|sqlite3)(-(wal|shm|journal))?|.*\.(key|log|pfx|pem))$'
    } | Select-Object -First 1
    if ($privateEntry) { throw 'Publish directory contains local data or a linked file. Package into a fresh -OutputDirectory.' }
    $extension = if ($rid.StartsWith('win-')) { '.zip' } else { '.tar.gz' }
    $archive = Join-Path $releaseRoot ($name + $extension)
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
    if ($rid.StartsWith('win-')) { [IO.Compression.ZipFile]::CreateFromDirectory($publish, $archive, [IO.Compression.CompressionLevel]::Optimal, $true) }
    else { New-UnixArchive $publish $archive $name }
    $entries = Test-Archive $archive $rid $name
    $metadata += [ordered]@{ runtime = $rid; archive = [IO.Path]::GetFileName($archive); bytes = (Get-Item -LiteralPath $archive).Length;
        sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant(); entries = $entries;
        frameworks = @($runtimeConfig.runtimeOptions.includedFrameworks | Select-Object name, version) }
    Write-Host "Verified $name$extension ($entries archive entries)."
}
$metadata | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $releaseRoot 'manifest.json') -Encoding utf8NoBOM
$metadata | ForEach-Object { "$($_.sha256)  $($_.archive)" } | Set-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS') -Encoding ascii
Write-Host "Archives and checksums: $releaseRoot"
