param(
    [string]$TargetPath = "C:\acad_temp\P3D\Drawings",
    [switch]$All,
    [switch]$NoBackup
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$lspPath = Join-Path $scriptDir "AlignIsoDims.lsp"
if (-not (Test-Path $lspPath)) {
    throw "Cannot find AutoLISP file: $lspPath"
}

$consoles = Get-ChildItem "C:\Program Files\Autodesk\AutoCAD *\accoreconsole.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending
if (-not $consoles -or $consoles.Count -eq 0) {
    throw "Could not find accoreconsole.exe under C:\Program Files\Autodesk\AutoCAD *"
}
$accore = $consoles[0].FullName

if (-not (Test-Path $TargetPath)) {
    throw "TargetPath does not exist: $TargetPath"
}

$item = Get-Item $TargetPath
if (-not $item.PSIsContainer) {
    if ($item.Extension -ine ".dwg") {
        throw "Target file is not a .dwg: $TargetPath"
    }
    $dwgFiles = @($item)
} else {
    $allDwgs = Get-ChildItem -Path $TargetPath -Filter "*.dwg" -File | Sort-Object LastWriteTime -Descending
    if (-not $allDwgs -or $allDwgs.Count -eq 0) {
        Write-Host "No .dwg files found in $TargetPath"
        exit 0
    }
    if ($All) {
        $dwgFiles = $allDwgs
    } else {
        $newestTime = $allDwgs[0].LastWriteTime
        $cutoff = $newestTime.AddMinutes(-1)
        $dwgFiles = @($allDwgs | Where-Object { $_.LastWriteTime -ge $cutoff })
    }
}

# Strip comment lines and embed LISP directly across multiple lines so
# accoreconsole.exe executes it without SECURELOAD or line-length limits.
$lspLines = Get-Content -Path $lspPath | ForEach-Object { $_.Trim() } | Where-Object {
    $_ -ne "" -and -not $_.StartsWith(";")
}
$lspBody = $lspLines -join "`r`n"
$scrContent = "$lspBody`r`n(align-iso-dims)`r`n_.QSAVE`r`n"

$tempScr = Join-Path ([IO.Path]::GetTempPath()) ("AlignIsoDims_" + [Guid]::NewGuid().ToString("N") + ".scr")
[IO.File]::WriteAllText($tempScr, $scrContent, (New-Object Text.ASCIIEncoding))

$failed = 0
try {
    Write-Host "Using: $accore"
    Write-Host "Processing $($dwgFiles.Count) drawing(s)..."
    foreach ($dwg in $dwgFiles) {
        if (-not $NoBackup) {
            $bakPath = "$($dwg.FullName).bak"
            if (-not (Test-Path $bakPath)) {
                Copy-Item -Path $dwg.FullName -Destination $bakPath
            }
        }

        $output = & $accore /i $dwg.FullName /s $tempScr /l en-US 2>&1
        $exitCode = $LASTEXITCODE
        $cleanOut = (($output -join "`n") -replace "`0", "")
        $summaryLine = ($cleanOut -split "`r?`n" | Where-Object { $_ -match "ALIGNISODIM:" } | Select-Object -Last 1)

        if ($exitCode -eq 0) {
            if ($summaryLine) {
                Write-Host "OK: $($dwg.Name) -> $($summaryLine.Trim())"
            } else {
                Write-Host "OK: $($dwg.Name)"
            }
        } else {
            $failed++
            Write-Warning "FAILED ($exitCode): $($dwg.Name)"
        }
    }
} finally {
    if (Test-Path $tempScr) {
        Remove-Item $tempScr -Force -ErrorAction SilentlyContinue
    }
}

if ($failed -gt 0) {
    exit 1
}
