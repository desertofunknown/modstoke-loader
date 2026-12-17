# Precompiles managed assemblies in place with crossgen2 (ReadyToRun), so the game's start compiles about half as many
# methods: on 12-13 the Loader was ready 0.4 s sooner. The IL stays in each file, so code the runtime can't use (a
# changed reference, an older CPU) is compiled at run time as before. Nothing is downloaded: crossgen2 comes from the
# NuGet cache or -Crossgen2Path, and without it the files are left as they are.
function Find-ModstokeCrossgen2 {
    param(
        [Parameter(Mandatory = $true)][string]$RuntimeVersion,
        [string]$Crossgen2Path
    )

    if (-not [string]::IsNullOrWhiteSpace($Crossgen2Path)) {
        if (-not (Test-Path -LiteralPath $Crossgen2Path -PathType Leaf)) {
            throw "crossgen2 was not found at $Crossgen2Path"
        }
        return (Resolve-Path -LiteralPath $Crossgen2Path).Path
    }

    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME ".nuget\packages" }
    $root = Join-Path $packages "microsoft.netcore.app.crossgen2.win-x64"
    $exact = Join-Path $root "$RuntimeVersion\tools\crossgen2.exe"
    if (Test-Path -LiteralPath $exact -PathType Leaf) {
        return $exact
    }

    # Code compiled for one runtime release is kept by later patches of the same major.
    $major = $RuntimeVersion.Split('.')[0]
    if (Test-Path -LiteralPath $root) {
        $match = Get-ChildItem -LiteralPath $root -Directory |
            Where-Object { $_.Name -like "$major.*" -and $_.Name -notmatch '-' -and (Test-Path -LiteralPath (Join-Path $_.FullName "tools\crossgen2.exe")) } |
            Sort-Object { [version]$_.Name } -Descending |
            Select-Object -First 1
        if ($match) {
            return Join-Path $match.FullName "tools\crossgen2.exe"
        }
    }
    return $null
}

function Invoke-ModstokeReadyToRun {
    param(
        [Parameter(Mandatory = $true)][string]$Crossgen2,
        [Parameter(Mandatory = $true)][string[]]$Files,
        # Folders whose assemblies the files may reference, first match wins by name.
        [Parameter(Mandatory = $true)][string[]]$ReferenceRoots
    )

    $references = [ordered]@{}
    foreach ($root in $ReferenceRoots) {
        if ([string]::IsNullOrWhiteSpace($root) -or -not (Test-Path -LiteralPath $root -PathType Container)) {
            continue
        }
        foreach ($dll in Get-ChildItem -LiteralPath $root -Filter "*.dll" -File) {
            if (-not $references.Contains($dll.BaseName)) {
                $references[$dll.BaseName] = $dll.FullName
            }
        }
    }

    $before = 0L
    $after = 0L
    foreach ($file in $Files) {
        $source = (Resolve-Path -LiteralPath $file).Path
        $name = [IO.Path]::GetFileNameWithoutExtension($source)
        $output = "$source.r2r"
        $responseFile = "$source.rsp"
        $lines = New-Object System.Collections.Generic.List[string]
        foreach ($entry in $references.GetEnumerator()) {
            if ($entry.Key -ne $name) {
                $lines.Add("-r:$($entry.Value)")
            }
        }
        $lines.Add("--targetos:windows")
        $lines.Add("--targetarch:x64")
        $lines.Add("-O")
        $lines.Add("--out:$output")
        $lines.Add($source)
        Set-Content -LiteralPath $responseFile -Value $lines -Encoding UTF8
        try {
            $log = & $Crossgen2 "@$responseFile" 2>&1
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $output)) {
                throw "crossgen2 failed for ${source}: $($log | Select-Object -Last 3 | Out-String)"
            }
        }
        finally {
            Remove-Item -LiteralPath $responseFile -ErrorAction SilentlyContinue
        }
        $before += (Get-Item -LiteralPath $source).Length
        $after += (Get-Item -LiteralPath $output).Length
        Move-Item -LiteralPath $output -Destination $source -Force
    }

    return [pscustomobject]@{
        files = $Files.Count
        ilBytes = $before
        readyToRunBytes = $after
    }
}
