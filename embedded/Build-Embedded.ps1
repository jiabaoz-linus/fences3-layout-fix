#Requires -Version 7.2
[CmdletBinding()]
param(
    [string]$OriginalExe,
    [string]$IlspyCmd,
    [string]$Compiler,
    [string]$OutputDirectory = (Join-Path (Get-Location) 'build/embedded')
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Run this build on Windows.' }
if (-not $OriginalExe) {
    $OriginalExe = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Stardock/Fences/Fences.exe'
}
$original = Get-Item -LiteralPath $OriginalExe
$expectedHash = '63C2B5CF4FEB5155C675FAF4826A088368781ED2BB1E28B3B651F704C87B8545'
if ((Get-FileHash -LiteralPath $original.FullName).Hash -ne $expectedHash) {
    throw 'This builder supports the original Fences 3.1.8.5 executable with the SHA-256 listed in the README.'
}
$destination = [IO.Path]::GetFullPath($OutputDirectory)
$target = Join-Path $destination 'Fences.exe'
if ($destination -eq $original.DirectoryName -or (Test-Path -LiteralPath $target)) {
    throw 'Choose an output folder outside the installation with no existing Fences.exe.'
}

function Invoke-ManagedTool([string]$Path, [string[]]$Arguments) {
    if ([IO.Path]::GetExtension($Path) -eq '.dll') { & dotnet $Path @Arguments }
    else { & $Path @Arguments }
    if ($LASTEXITCODE -ne 0) { throw "Tool failed with exit code $LASTEXITCODE ($([IO.Path]::GetFileName($Path)))." }
}

if (-not $IlspyCmd) { $IlspyCmd = (Get-Command ilspycmd -CommandType Application -ErrorAction Stop).Source }
$IlspyCmd = (Get-Item -LiteralPath $IlspyCmd).FullName
$manifest = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $PSScriptRoot 'export-edits.json') | ConvertFrom-Json
$versionText = (Invoke-ManagedTool $IlspyCmd @('--version')) -join [Environment]::NewLine
if ($manifest.format -ne 1 -or $versionText -notmatch ('(?m)^ilspycmd:\s*' + [regex]::Escape($manifest.ilspyVersion) + '\s*$')) {
    throw "Install ilspycmd $($manifest.ilspyVersion) to reproduce the expected source export."
}
if (-not $Compiler) {
    $vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $Compiler = & $vswhere -latest -products '*' -find 'MSBuild\Current\Bin\Roslyn\csc.exe' | Select-Object -First 1
    }
    if (-not $Compiler) {
        $sdks = @(& dotnet --list-sdks)
        if ($sdks.Count -and $sdks[-1] -match '^(\S+)\s+\[(.+)\]$') {
            $Compiler = Join-Path $Matches[2] "$($Matches[1])/Roslyn/bincore/csc.dll"
        }
    }
}
if (-not $Compiler -or -not (Test-Path -LiteralPath $Compiler -PathType Leaf)) {
    throw 'Install Visual Studio C# build tools or the .NET SDK, or pass -Compiler with the Roslyn compiler path.'
}
$Compiler = (Get-Item -LiteralPath $Compiler).FullName
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$shared = Join-Path (Split-Path -Parent $PSScriptRoot) 'src'
$utf8 = [Text.UTF8Encoding]::new($false)

function TextHash([string]$Value) {
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes($Value)))
}

$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$workName = 'fences-layout-build-' + [Guid]::NewGuid().ToString('N')
$work = Join-Path $tempRoot $workName
$null = New-Item -ItemType Directory -Path $work
try {
    $project = Join-Path $work 'export'
    Invoke-ManagedTool $IlspyCmd @('--disable-updatecheck','--nested-directories','-lv','CSharp7_3','-p',
        '-r',$original.DirectoryName,'-o',$project,$original.FullName)
    foreach ($file in $manifest.files) {
        $path = [IO.Path]::GetFullPath((Join-Path $project $file.path))
        if (-not $path.StartsWith($project + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid export path.' }
        $source = [IO.File]::ReadAllText($path)
        # Normalize actual CRLF characters to LF. Offsets address UTF-16 code units in the original export.
        $source = $source.Replace([string][char]13 + [char]10, [string][char]10).Replace([char]13,[char]10)
        if ((TextHash $source) -ne $file.before) { throw "Unexpected source export for $($file.path)." }
        for ($i = $file.edits.Count - 1; $i -ge 0; $i--) {
            $edit = $file.edits[$i]
            $source = $source.Remove([int]$edit[0],[int]$edit[1]).Insert([int]$edit[0],[string]$edit[2])
        }
        if ((TextHash $source) -ne $file.after) { throw "Edit verification failed for $($file.path)." }
        [IO.File]::WriteAllText($path,$source,$utf8)
    }

    $compiled = Join-Path $work 'Fences.exe'
    $rsp = [Collections.Generic.List[string]]::new()
    $rsp.AddRange([string[]]@('/nologo','/target:winexe','/platform:anycpu','/nostdlib+','/unsafe',
        '/optimize+','/langversion:7.3','/warn:0','/utf8output','/deterministic+'))
    $rsp.Add('/out:"' + $compiled + '"')
    $rsp.Add('/win32icon:"' + (Join-Path $project 'app.ico') + '"')
    $rsp.Add('/win32manifest:"' + (Join-Path $project 'app.manifest') + '"')
    $rsp.Add('/reference:"' + (Join-Path $framework 'System.Core.dll') + '"')

    $stream = [IO.File]::OpenRead($original.FullName)
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        foreach ($handle in $metadata.AssemblyReferences) {
            $name = $metadata.GetString($metadata.GetAssemblyReference($handle).Name) + '.dll'
            $path = Join-Path $framework $name
            if (-not (Test-Path -LiteralPath $path)) { $path = Join-Path $original.DirectoryName $name }
            if (-not (Test-Path -LiteralPath $path)) { throw "Missing installation dependency $name." }
            $rsp.Add('/reference:"' + $path + '"')
        }
        $data = $pe.GetSectionData($pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress)
        $index = 0
        foreach ($handle in $metadata.ManifestResources) {
            $resource = $metadata.GetManifestResource($handle)
            if (-not $resource.Implementation.IsNil) { throw 'Unexpected linked resource.' }
            $length = [BitConverter]::ToInt32([byte[]]$data.GetContent([int]$resource.Offset,4),0)
            $path = Join-Path $work ('resource-{0:D3}.bin' -f $index++)
            [IO.File]::WriteAllBytes($path,[byte[]]$data.GetContent(4 + [int]$resource.Offset,$length))
            $visibility = if ($resource.Attributes.ToString() -eq 'Private') { 'private' } else { 'public' }
            $rsp.Add('/resource:"' + $path + '",' + $metadata.GetString($resource.Name) + ',' + $visibility)
        }
    } finally { $pe.Dispose(); $stream.Dispose() }
    foreach ($file in (Get-ChildItem -LiteralPath $project -Recurse -File -Filter '*.cs' | Sort-Object FullName)) {
        $rsp.Add('"' + $file.FullName + '"')
    }
    foreach ($name in 'Layout.cs','Desktop.cs','IconRows.cs') { $rsp.Add('"' + (Join-Path $shared $name) + '"') }
    $rsp.Add('"' + (Join-Path $PSScriptRoot 'PrimaryScreenLayout.cs') + '"')
    $response = Join-Path $work 'compile.rsp'
    [IO.File]::WriteAllLines($response,$rsp,[Text.UTF8Encoding]::new($true))
    Invoke-ManagedTool $Compiler @('/noconfig',('@'+$response))
    $null = [IO.Directory]::CreateDirectory($destination)
    [IO.File]::Copy($compiled,$target,$false)
    Get-FileHash -LiteralPath $target -Algorithm SHA256
} finally {
    $owned = Get-Item -LiteralPath $work
    if ($owned.Parent.FullName -eq $tempRoot -and $owned.Name -eq $workName -and
        -not $owned.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        [IO.Directory]::Delete($owned.FullName,$true)
    }
}
