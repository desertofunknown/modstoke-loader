[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$SourceRepository = (Join-Path $PSScriptRoot '..\..\Forks\Il2CppInterop'),
    [string]$MonoModReferenceRoot = (Join-Path $PSScriptRoot '..\.tools\modstoke-dependencies\managed'),
    [string]$DotNet = (Get-Command dotnet -ErrorAction Stop).Source
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$revision = '61f44a5801c28add90c541b162bdf7c9951f0026'
$suiteRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$recipeHash = (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory; existing builds are not overwritten.' }
if (!(Test-Path -LiteralPath $DotNet -PathType Leaf)) { throw "Missing .NET SDK host: $DotNet" }
$cmake = (Get-Command cmake-msvc -ErrorAction Stop).Source
& git -C $SourceRepository cat-file -e "$revision^{commit}"
if ($LASTEXITCODE -ne 0) { throw "Il2CppInterop $revision is not in $SourceRepository" }
$monoModReferences = @('MonoMod.RuntimeDetour.dll', 'MonoMod.Core.dll', 'MonoMod.Utils.dll') | ForEach-Object {
    $path = Join-Path $MonoModReferenceRoot $_
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing MonoMod reference: $path" }
    @{ name = $_; sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
}

New-Item -ItemType Directory -Path $output | Out-Null
$archive = Join-Path $output 'Il2CppInterop-source.zip'
& git -C $SourceRepository archive --format=zip "--output=$archive" $revision
if ($LASTEXITCODE -ne 0) { throw 'Cannot export Il2CppInterop.' }
$source = Join-Path $output 'Il2CppInterop'
Expand-Archive -LiteralPath $archive -DestinationPath $source

# A repository of its own, so the patches apply from the source root even when the output sits inside another work tree.
& git -C $source init --quiet
$patches = @(Get-ChildItem -LiteralPath (Join-Path $suiteRoot 'patches\il2cppinterop') -Filter '*.patch' | Sort-Object Name)
foreach ($patch in $patches) {
    & git -C $source apply --whitespace=nowarn $patch.FullName
    if ($LASTEXITCODE -ne 0) { throw "Cannot apply $($patch.Name)" }
}
Remove-Item -LiteralPath (Join-Path $source '.git') -Recurse -Force

# The suite's global.json selects the .NET 11 SDK, and the host reads it from the working directory. Without debug
# information the assemblies carry no build paths; the version names the upstream revision.
$managedBuild = Join-Path $output 'managed-build'
Push-Location $suiteRoot
try {
    & $DotNet build (Join-Path $source 'Il2CppInterop.HarmonySupport\Il2CppInterop.HarmonySupport.csproj') -c Release -o $managedBuild --nologo `
        "-p:MonoModReferenceRoot=$MonoModReferenceRoot" -p:GeneratePackageOnBuild=false -p:DebugType=none `
        -p:ContinuousIntegrationBuild=true -p:EnableSourceControlManagerQueries=false "-p:SourceRevisionId=$revision"
    if ($LASTEXITCODE -ne 0) { throw 'Il2CppInterop managed build failed.' }
}
finally { Pop-Location }
$managedOutput = Join-Path $output 'managed'
New-Item -ItemType Directory -Path $managedOutput | Out-Null
foreach ($name in 'Il2CppInterop.Common.dll', 'Il2CppInterop.Runtime.dll', 'Il2CppInterop.HarmonySupport.dll') {
    Copy-Item -LiteralPath (Join-Path $managedBuild $name) -Destination $managedOutput
}

$nativeBuild = Join-Path $output 'native-build'
& $cmake -S (Join-Path $source 'Il2CppInterop.Native') -B $nativeBuild -G 'Visual Studio 17 2022' -A x64
if ($LASTEXITCODE -ne 0) { throw 'Il2CppInterop.Native configuration failed.' }
& $cmake --build $nativeBuild --config Release --parallel 4
if ($LASTEXITCODE -ne 0) { throw 'Il2CppInterop.Native build failed.' }
$nativeOutput = Join-Path $output 'native\win-x64'
New-Item -ItemType Directory -Path $nativeOutput | Out-Null
Copy-Item -LiteralPath (Join-Path $nativeBuild 'Release\Il2CppInterop.Native.dll') -Destination $nativeOutput

$licenses = Join-Path $output 'licenses'
New-Item -ItemType Directory -Path $licenses | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $licenses 'Il2CppInterop-LGPL-3.0.txt')
$receipt = [ordered]@{
    schemaVersion = 1; createdUtc = [DateTime]::UtcNow.ToString('O'); status = 'staged-not-installed'
    source = @{ url = 'https://github.com/BepInEx/Il2CppInterop'; revision = $revision }
    patches = $patches | ForEach-Object { @{ name = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } }
    sdk = (& $DotNet --version)
    recipeSha256 = $recipeHash
    monoModReferences = $monoModReferences
    managedConfiguration = 'Release; DebugType=none; deterministic'
    nativeConfiguration = 'MSVC 2022 x64 Release; /W4 /WX, static runtime (Il2CppInterop.Native/CMakeLists.txt)'
    reproducibility = 'Managed outputs are deterministic for a given SDK; the native hash can change with the compiler version'
    binaries = @('managed\Il2CppInterop.Common.dll', 'managed\Il2CppInterop.Runtime.dll', 'managed\Il2CppInterop.HarmonySupport.dll',
        'native\win-x64\Il2CppInterop.Native.dll') | ForEach-Object {
        $path = Join-Path $output $_
        @{ path = $_; sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash; sizeBytes = (Get-Item -LiteralPath $path).Length }
    }
}
$receipt | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $output 'build-provenance.json') -Encoding utf8
Write-Output "Il2CppInterop staged at $output. No cache, installed files or packages changed."
