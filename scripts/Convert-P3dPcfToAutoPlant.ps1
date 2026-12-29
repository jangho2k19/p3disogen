[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$InputPcf,

    [string]$OutputDir = 'D:\VS\ISO\AUTOPLANT\OUT',

    [string]$IsogenFls = 'isogen.fls',

    [string]$Area = '',

    [string]$DataDir = 'D:\VS\ISO\DATA',

    [switch]$NoOverwrite,

    [scriptblock]$OnLog = $null
)

$ErrorActionPreference = 'Stop'

function Write-ConvLog {
    param([string]$Message)
    if ($null -ne $OnLog) {
        & $OnLog $Message
    } else {
        Write-Host $Message
    }
}

function Load-TokenSet {
    param(
        [string]$FileName,
        [string[]]$Defaults
    )
    $set = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($d in $Defaults) {
        if (-not [string]::IsNullOrWhiteSpace($d)) {
            [void]$set.Add($d.Trim())
        }
    }
    $path = Join-Path $DataDir $FileName
    if (Test-Path -LiteralPath $path) {
        foreach ($line in (Get-Content -LiteralPath $path)) {
            $t = $line.Trim()
            if ($t.Length -gt 0 -and -not $t.StartsWith('#')) {
                [void]$set.Add($t)
            }
        }
    }
    return $set
}

$Codes = Load-TokenSet -FileName 'codes.txt' -Defaults @(
    'BD','BR','C','CA','CD','CHD','CMR','CMS','DB','DF','DL','DMW',
    'DR','DW','EC','EF','ER','EV','FG','FPF','FW','HMR','HMS','HS',
    'IA','K','KA','KC','KS','LO','LS','MS','N','OWS','P','PG','PO',
    'PW','RF','RV','SL','SSW','SW','TW','UA','UW','V','WW'
)
$Specs = Load-TokenSet -FileName 'specs.txt' -Defaults @(
    'AA','AAA1','AAB1','AAC2','AC','ACQ','AE','AF','AG','AL','AP','AS',
    'AS1','BA','BA2','BB','BBK','BL','BPZ','BS','BSZ','CA','CB','CE',
    'CL','CR','DB','DL','ER','KA','PFA','RUB','AD','CBA1','CS','CSA',
    'CSZ','DBZ','DS','EA','KB'
)
$Insulations = Load-TokenSet -FileName 'insulations.txt' -Defaults @(
    'N','NI','PP','IH','ET'
)

function Get-SanitizedSegment {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return '' }
    $s = $Value.Trim().Replace('"', '')
    $invalid = [System.IO.Path]::GetInvalidFileNameChars()
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $s.ToCharArray()) {
        if ([Array]::IndexOf($invalid, $ch) -ge 0) {
            [void]$sb.Append('-')
        } else {
            [void]$sb.Append($ch)
        }
    }
    $res = [regex]::Replace($sb.ToString(), '-{2,}', '-')
    return $res.Trim('-').Trim()
}

function Get-ParsedCodeAndNumber {
    param([string]$LineNumber)
    if ([string]::IsNullOrWhiteSpace($LineNumber)) { return $null }

    $raw = $LineNumber.Trim()
    if ($raw.StartsWith('ISO-L-', [System.StringComparison]::OrdinalIgnoreCase)) {
        $raw = $raw.Substring(6)
    }

    $tokens = @($raw.Split('-') | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })
    if ($tokens.Count -lt 2) { return $null }

    for ($i = 0; $i -lt $tokens.Count - 1; $i++) {
        if ($Codes.Contains($tokens[$i]) -and ($tokens[$i + 1] -match '^\d+$')) {
            return @{ Code = $tokens[$i].ToUpperInvariant(); Number = $tokens[$i + 1] }
        }
    }

    for ($i = 0; $i -lt $tokens.Count - 1; $i++) {
        if (($tokens[$i] -match '^[A-Za-z]{1,5}$') `
            -and (-not $Specs.Contains($tokens[$i])) `
            -and (-not $Insulations.Contains($tokens[$i])) `
            -and ($tokens[$i + 1] -match '^\d+$')) {
            return @{ Code = $tokens[$i].ToUpperInvariant(); Number = $tokens[$i + 1] }
        }
    }

    return $null
}

function Format-IsoLineRef {
    param(
        [string]$LineNumber,
        [string]$ShtNo = ''
    )
    $parsed = Get-ParsedCodeAndNumber -LineNumber $LineNumber
    if ($null -ne $parsed) {
        $core = "ISO-L-$($parsed.Code)-$($parsed.Number)"
    } else {
        $clean = Get-SanitizedSegment -Value $LineNumber
        if ([string]::IsNullOrEmpty($clean)) { return '' }
        if ($clean.StartsWith('ISO-L-', [System.StringComparison]::OrdinalIgnoreCase)) {
            $core = $clean
        } else {
            $core = "ISO-L-$clean"
        }
    }

    $cleanSht = Get-SanitizedSegment -Value $ShtNo
    if (-not [string]::IsNullOrEmpty($cleanSht)) {
        return "$core-$cleanSht"
    }
    return $core
}

function Format-ContinuationRef {
    param([string]$Ref)
    if ([string]::IsNullOrWhiteSpace($Ref)) { return '' }
    $trimmed = $Ref.Trim()

    $trailingSht = ''
    if ($trimmed -match '-(\d+)$') {
        $parsedCheck = Get-ParsedCodeAndNumber -LineNumber $trimmed
        if ($null -ne $parsedCheck) {
            # Preserve trailing sheet number only if it is not the line number itself.
            $lastNum = $Matches[1]
            if ($lastNum -ne $parsedCheck.Number) {
                $trailingSht = $lastNum
            }
        }
    }

    return Format-IsoLineRef -LineNumber $trimmed -ShtNo $trailingSht
}

function Get-MappedItemCode {
    param(
        [string]$OriginalCode,
        [bool]$IsBolt,
        [hashtable]$CodeMap,
        [System.Collections.Generic.HashSet[string]]$UsedShortCodes,
        [ref]$ItemCounter,
        [ref]$BoltCounter
    )
    if ([string]::IsNullOrWhiteSpace($OriginalCode)) { return '' }
    $key = $OriginalCode.Trim()
    if ($CodeMap.ContainsKey($key)) {
        return $CodeMap[$key]
    }

    if (($key.Length -le 16) -and ($key -notmatch '\s')) {
        $CodeMap[$key] = $key
        [void]$UsedShortCodes.Add($key)
        return $key
    }

    if ($IsBolt) {
        do {
            $BoltCounter.Value++
            $candidate = ('_B{0:D2}' -f $BoltCounter.Value)
        } while ($UsedShortCodes.Contains($candidate))
    } else {
        do {
            $ItemCounter.Value++
            $candidate = ('IC{0:D3}' -f $ItemCounter.Value)
        } while ($UsedShortCodes.Contains($candidate))
    }

    $CodeMap[$key] = $candidate
    [void]$UsedShortCodes.Add($candidate)
    return $candidate
}

function Convert-SinglePcfFile {
    param([string]$SourcePath)

    Write-ConvLog "Converting: $SourcePath"
    $lines = Get-Content -LiteralPath $SourcePath

    $pipelines = New-Object System.Collections.ArrayList
    $globalMaterials = @{}
    $globalMatDescs = @{}

    $curPipeline = $null
    $curComp = $null
    $inMaterials = $false
    $curMatCode = $null

    foreach ($rawLine in $lines) {
        if ($rawLine.Length -gt 0 -and (-not [char]::IsWhiteSpace($rawLine[0]))) {
            $trimmed = $rawLine.Trim()

            if ($null -ne $curComp) {
                if ($null -ne $curPipeline) {
                    [void]$curPipeline.Components.Add($curComp)
                }
                $curComp = $null
            }

            if ($trimmed -eq 'MATERIALS') {
                $inMaterials = $true
                $curMatCode = $null
                continue
            }

            if ($inMaterials) {
                if ($trimmed -match '^ITEM-CODE\s+(.+)$') {
                    $curMatCode = $Matches[1].Trim()
                    if (-not $globalMaterials.ContainsKey($curMatCode)) {
                        $globalMaterials[$curMatCode] = @{ Descriptions = (New-Object System.Collections.ArrayList); TagNumber = '' }
                    }
                    continue
                } elseif ($trimmed -match '^PIPELINE-REFERENCE\s+(.+)$') {
                    $inMaterials = $false
                    $curMatCode = $null
                } else {
                    continue
                }
            }

            if ($trimmed -match '^(ISOGEN-FILES|UNITS-)') {
                continue
            }

            if ($trimmed -match '^PIPELINE-REFERENCE\s+(.+)$') {
                $curPipeline = [ordered]@{
                    RawRef     = $Matches[1].Trim()
                    Header     = @{}
                    Components = (New-Object System.Collections.ArrayList)
                }
                [void]$pipelines.Add($curPipeline)
                continue
            }

            if ($null -eq $curPipeline) {
                $curPipeline = [ordered]@{
                    RawRef     = [System.IO.Path]::GetFileNameWithoutExtension($SourcePath)
                    Header     = @{}
                    Components = (New-Object System.Collections.ArrayList)
                }
                [void]$pipelines.Add($curPipeline)
            }

            $curComp = [ordered]@{
                Type  = $trimmed
                Lines = (New-Object System.Collections.ArrayList)
            }
        } else {
            $t = $rawLine.Trim()
            if ($t.Length -eq 0) { continue }

            if ($inMaterials) {
                if ($null -ne $curMatCode) {
                    if ($t -match '^DESCRIPTION\s+(.+)$') {
                        [void]$globalMaterials[$curMatCode].Descriptions.Add($Matches[1])
                    } elseif ($t -match '^TAGNUMBER\s+(.+)$') {
                        $globalMaterials[$curMatCode].TagNumber = $Matches[1].Trim()
                    }
                }
            } elseif ($null -ne $curComp) {
                [void]$curComp.Lines.Add($t)
                if ($t -match '^ITEM-DESCRIPTION\s+(.+)$') {
                    $descText = $Matches[1].Trim()
                    # Capture untruncated component description keyed later when we know ITEM-CODE/BOLT-ITEM-CODE.
                    $curComp['_ItemDesc'] = $descText
                } elseif ($t -match '^(?:ITEM-CODE|BOLT-ITEM-CODE)\s+(.+)$') {
                    $curComp['_ItemCode'] = $Matches[1].Trim()
                }
            } elseif ($null -ne $curPipeline) {
                if ($t -match '^([A-Za-z0-9-]+)\s*(.*)$') {
                    $k = $Matches[1].ToUpperInvariant()
                    $v = $Matches[2].Trim()
                    $curPipeline.Header[$k] = $v
                }
            }
        }
    }

    if ($null -ne $curComp -and $null -ne $curPipeline) {
        [void]$curPipeline.Components.Add($curComp)
    }

    # Build untruncated descriptions map from components (avoids P3D MATERIALS 60-char mid-word splits).
    foreach ($pl in $pipelines) {
        foreach ($c in $pl.Components) {
            if ($c.Contains('_ItemCode') -and $c.Contains('_ItemDesc')) {
                $ic = $c['_ItemCode']
                $ds = $c['_ItemDesc']
                if (-not [string]::IsNullOrWhiteSpace($ic) -and -not [string]::IsNullOrWhiteSpace($ds)) {
                    if (-not $globalMatDescs.ContainsKey($ic) -or $ds.Length -gt $globalMatDescs[$ic].Length) {
                        $globalMatDescs[$ic] = $ds
                    }
                }
            }
        }
    }

    if (-not (Test-Path -LiteralPath $OutputDir)) {
        New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    }

    $createdFiles = New-Object System.Collections.ArrayList

    foreach ($pl in $pipelines) {
        # Determine SHT_NO from most frequent non-continuation BOMCOLUMN_SHT/NO_<val>.
        $shtCounts = @{}
        foreach ($c in $pl.Components) {
            $isCont = $false
            $compSht = ''
            foreach ($ln in $c.Lines) {
                if ($ln -ieq 'CONTINUATION') { $isCont = $true }
                elseif ($ln -match 'BOMCOLUMN_SHT/NO_(.+)$') {
                    $val = $Matches[1].Trim()
                    if ($val.Length -gt 0) { $compSht = $val }
                }
            }
            if (-not $isCont -and $compSht.Length -gt 0) {
                if (-not $shtCounts.ContainsKey($compSht)) { $shtCounts[$compSht] = 0 }
                $shtCounts[$compSht]++
            }
        }

        $shtNo = ''
        if ($shtCounts.Count -gt 0) {
            $shtNo = ($shtCounts.GetEnumerator() | Sort-Object -Property Value -Descending | Select-Object -First 1).Key
        }

        $rawLineNum = $pl.RawRef
        if ($pl.Header.ContainsKey('ATTRIBUTE1') -and -not [string]::IsNullOrWhiteSpace($pl.Header['ATTRIBUTE1'])) {
            $attr1 = $pl.Header['ATTRIBUTE1'].Trim()
            if (-not $attr1.StartsWith('UserDefinedLine', [System.StringComparison]::OrdinalIgnoreCase)) {
                $rawLineNum = $attr1
            }
        }
        if ($rawLineNum.StartsWith('UserDefinedLine', [System.StringComparison]::OrdinalIgnoreCase)) {
            $srcStem = [System.IO.Path]::GetFileNameWithoutExtension($SourcePath)
            if ($null -ne (Get-ParsedCodeAndNumber -LineNumber $srcStem)) {
                $rawLineNum = $srcStem
            }
        }

        $drawingRef = Format-IsoLineRef -LineNumber $rawLineNum -ShtNo $shtNo
        if ([string]::IsNullOrEmpty($drawingRef)) {
            $drawingRef = Get-SanitizedSegment -Value ([System.IO.Path]::GetFileNameWithoutExtension($SourcePath))
        }

        $pipingSpec = if ($pl.Header.ContainsKey('PIPING-SPEC')) { $pl.Header['PIPING-SPEC'] } else { '' }
        $hdrArea = if (-not [string]::IsNullOrWhiteSpace($Area)) { $Area.Trim() } elseif ($pl.Header.ContainsKey('AREA')) { $pl.Header['AREA'] } else { '' }
        $service = if ($pl.Header.ContainsKey('ATTRIBUTE2') -and $pl.Header['ATTRIBUTE2'].Length -gt 0) { $pl.Header['ATTRIBUTE2'] } else {
            $p = Get-ParsedCodeAndNumber -LineNumber $rawLineNum
            if ($null -ne $p) { $p.Code } else { '' }
        }
        $rev = if ($pl.Header.ContainsKey('REVISION')) { $pl.Header['REVISION'] } else { '' }
        $insulSpec = if ($pl.Header.ContainsKey('INSULATION-SPEC')) { $pl.Header['INSULATION-SPEC'] } else { '' }

        $outLines = New-Object System.Collections.Generic.List[string]
        $outLines.Add("ISOGEN-FILES $IsogenFls")
        $outLines.Add('UNITS-BORE INCH')
        $outLines.Add('UNITS-CO-ORDS MM')
        $outLines.Add('UNITS-BOLT-DIA MM')
        $outLines.Add('UNITS-BOLT-LENGTH MM')
        $outLines.Add('UNITS-WEIGHT KGS')
        $outLines.Add("PIPELINE-REFERENCE $drawingRef")
        if (-not [string]::IsNullOrWhiteSpace($pipingSpec)) {
            $outLines.Add("PIPING-SPEC $pipingSpec")
        }
        if (-not [string]::IsNullOrWhiteSpace($hdrArea)) {
            $outLines.Add("    AREA $hdrArea")
        }
        $outLines.Add("    ATTRIBUTE1  $rawLineNum")
        if (-not [string]::IsNullOrWhiteSpace($service)) {
            $outLines.Add("    ATTRIBUTE2  $service")
        }
        if (-not [string]::IsNullOrWhiteSpace($pipingSpec)) {
            $outLines.Add("    ATTRIBUTE3  $pipingSpec")
        }
        if (-not [string]::IsNullOrWhiteSpace($rev)) {
            $outLines.Add("    ATTRIBUTE4  $rev")
        }
        if (-not [string]::IsNullOrWhiteSpace($insulSpec)) {
            $outLines.Add("    ATTRIBUTE18 $insulSpec")
        }
        if (-not [string]::IsNullOrWhiteSpace($rev)) {
            $outLines.Add("    ATTRIBUTE57 $rev")
        }
        $outLines.Add('    ATTRIBUTE99 END')

        $codeMap = @{}
        $usedShortCodes = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        $itemCounter = 0
        $boltCounter = 0
        $usedItems = New-Object System.Collections.Generic.List[string]
        $usedItemsSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        $origByMapped = @{}
        $tagByMapped = @{}

        $allowedKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($ak in @(
            'END-POINT','CENTRE-POINT','BRANCH1-POINT','CO-ORDS','SKEY',
            'FABRICATION-ITEM','ERECTION-ITEM','CONTINUATION','ITEM-CODE',
            'BOLT-ITEM-CODE','BOLT-DIA','BOLT-LENGTH','BOLT-QUANTITY',
            'WEIGHT','PIPING-SPEC','INSULATION-ON','ANGLE','TAG','TEXT',
            'UNDIMENSIONED','SPINDLE-DIRECTION','DIRECTION','SUPPORT-DIRECTION',
            'STATUS','MATERIAL-LIST','PIPELINE-REFERENCE','TAP-CONNECTION'
        )) { [void]$allowedKeys.Add($ak) }

        # Build endpoint/connectivity lookup to relocate junction-placed END-CONNECTION-* CO-ORDS
        # to an open far end of their connected CONTINUATION component chain.
        $skipGeomTypes = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($st in @(
            'WELD','BOLT','SUPPORT','MESSAGE','MESSAGE-CIRCLE','MESSAGE-SQUARE',
            'END-CONNECTION-PIPELINE','END-CONNECTION-EQUIPMENT','END-POSITION-OPEN',
            'END-POSITION-CLOSED','END-POSITION-VENT','END-POSITION-DRAIN','FLOW-ARROW'
        )) { [void]$skipGeomTypes.Add($st) }

        $mainPts = New-Object System.Collections.ArrayList
        $contComps = New-Object System.Collections.ArrayList

        foreach ($c in $pl.Components) {
            if ($skipGeomTypes.Contains($c.Type)) { continue }
            $isCont = $false
            $eps = New-Object System.Collections.ArrayList
            $bps = New-Object System.Collections.ArrayList
            foreach ($ln in $c.Lines) {
                $kw = ($ln -split '\s+', 2)[0].ToUpperInvariant()
                $val = if ($ln.Length -gt $kw.Length) { $ln.Substring($kw.Length).Trim() } else { '' }
                if ($kw -eq 'CONTINUATION') {
                    $isCont = $true
                } elseif ($kw -eq 'END-POINT') {
                    $toks = @($val -split '\s+')
                    if ($toks.Count -ge 3) {
                        [void]$eps.Add([double[]]@(
                            [double]::Parse($toks[0], [System.Globalization.CultureInfo]::InvariantCulture),
                            [double]::Parse($toks[1], [System.Globalization.CultureInfo]::InvariantCulture),
                            [double]::Parse($toks[2], [System.Globalization.CultureInfo]::InvariantCulture)
                        ))
                    }
                } elseif ($kw -eq 'BRANCH1-POINT') {
                    $toks = @($val -split '\s+')
                    if ($toks.Count -ge 3) {
                        [void]$bps.Add([double[]]@(
                            [double]::Parse($toks[0], [System.Globalization.CultureInfo]::InvariantCulture),
                            [double]::Parse($toks[1], [System.Globalization.CultureInfo]::InvariantCulture),
                            [double]::Parse($toks[2], [System.Globalization.CultureInfo]::InvariantCulture)
                        ))
                    }
                }
            }
            if ($isCont) {
                $allPts = New-Object System.Collections.ArrayList
                foreach ($pt in $eps) { [void]$allPts.Add($pt) }
                foreach ($pt in $bps) { [void]$allPts.Add($pt) }
                [void]$contComps.Add(@{ Comp = $c; EndPoints = $eps; BranchPoints = $bps; AllPoints = $allPts })
            } else {
                foreach ($pt in $eps) { [void]$mainPts.Add($pt) }
                foreach ($pt in $bps) { [void]$mainPts.Add($pt) }
            }
        }

        $ptDist = {
            param([double[]]$a, [double[]]$b)
            $dx = $a[0] - $b[0]; $dy = $a[1] - $b[1]; $dz = $a[2] - $b[2]
            return [math]::Sqrt($dx * $dx + $dy * $dy + $dz * $dz)
        }
        $nearAny = {
            param([double[]]$p, $ptList, [double]$tol)
            foreach ($q in $ptList) {
                if ((& $ptDist $p $q) -le $tol) { return $true }
            }
            return $false
        }

        $relocatedCoords = @{}
        $endConnTol = 1.5
        for ($ci = 0; $ci -lt $pl.Components.Count; $ci++) {
            $ec = $pl.Components[$ci]
            if ($ec.Type -ine 'END-CONNECTION-PIPELINE' -and $ec.Type -ine 'END-CONNECTION-EQUIPMENT') { continue }
            $ecPt = $null
            foreach ($ln in $ec.Lines) {
                if ($ln -match '^CO-ORDS\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)') {
                    $ecPt = [double[]]@(
                        [double]::Parse($Matches[1], [System.Globalization.CultureInfo]::InvariantCulture),
                        [double]::Parse($Matches[2], [System.Globalization.CultureInfo]::InvariantCulture),
                        [double]::Parse($Matches[3], [System.Globalization.CultureInfo]::InvariantCulture)
                    )
                    break
                }
            }
            if ($null -eq $ecPt) { continue }
            if (-not (& $nearAny $ecPt $mainPts $endConnTol)) { continue }

            $seedIdx = -1
            for ($k = 0; $k -lt $contComps.Count; $k++) {
                if (& $nearAny $ecPt $contComps[$k].AllPoints $endConnTol) {
                    $seedIdx = $k
                    break
                }
            }
            if ($seedIdx -lt 0) { continue }

            # BFS across connected CONTINUATION components
            $visited = New-Object 'System.Collections.Generic.HashSet[int]'
            $queue = New-Object System.Collections.Queue
            [void]$visited.Add($seedIdx)
            $queue.Enqueue($seedIdx)
            while ($queue.Count -gt 0) {
                $u = $queue.Dequeue()
                for ($v = 0; $v -lt $contComps.Count; $v++) {
                    if ($visited.Contains($v)) { continue }
                    $linked = $false
                    foreach ($pu in $contComps[$u].AllPoints) {
                        if (& $nearAny $pu $contComps[$v].AllPoints $endConnTol) {
                            $linked = $true
                            break
                        }
                    }
                    if ($linked) {
                        [void]$visited.Add($v)
                        $queue.Enqueue($v)
                    }
                }
            }

            $chainIdx = @($visited)
            $bestEp = $null; $bestEpDist = -1.0
            $bestBp = $null; $bestBpDist = -1.0

            foreach ($u in $chainIdx) {
                $cu = $contComps[$u]
                foreach ($pt in $cu.EndPoints) {
                    if (& $nearAny $pt $mainPts $endConnTol) { continue }
                    $shared = $false
                    foreach ($v in $chainIdx) {
                        if ($v -eq $u) { continue }
                        if (& $nearAny $pt $contComps[$v].AllPoints $endConnTol) { $shared = $true; break }
                    }
                    if ($shared) { continue }
                    $d = & $ptDist $ecPt $pt
                    if ($d -gt $bestEpDist) { $bestEpDist = $d; $bestEp = $pt }
                }
                foreach ($pt in $cu.BranchPoints) {
                    if (& $nearAny $pt $mainPts $endConnTol) { continue }
                    $shared = $false
                    foreach ($v in $chainIdx) {
                        if ($v -eq $u) { continue }
                        if (& $nearAny $pt $contComps[$v].AllPoints $endConnTol) { $shared = $true; break }
                    }
                    if ($shared) { continue }
                    $d = & $ptDist $ecPt $pt
                    if ($d -gt $bestBpDist) { $bestBpDist = $d; $bestBp = $pt }
                }
            }

            $targetPt = if ($null -ne $bestEp) { $bestEp } else { $bestBp }
            if ($null -ne $targetPt) {
                $inv = [System.Globalization.CultureInfo]::InvariantCulture
                $relocatedCoords[$ci] = ('{0} {1} {2}' -f $targetPt[0].ToString('0.0000', $inv), $targetPt[1].ToString('0.0000', $inv), $targetPt[2].ToString('0.0000', $inv))
                Write-ConvLog ("     RELOCATE {0}: ({1:F4}, {2:F4}, {3:F4}) -> ({4})" -f $ec.Type, $ecPt[0], $ecPt[1], $ecPt[2], $relocatedCoords[$ci].Replace(' ', ', '))
            }
        }

        for ($ci = 0; $ci -lt $pl.Components.Count; $ci++) {
            $c = $pl.Components[$ci]
            $type = $c.Type

            # Check whether this component is marked CONTINUATION.
            $isContComp = $false
            foreach ($ln in $c.Lines) {
                if ($ln -ieq 'CONTINUATION') { $isContComp = $true; break }
            }

            # Drop WELD blocks with SKEY SC or FL (threaded/flanged non-welds).
            if ($type -ieq 'WELD') {
                $weldSkey = ''
                foreach ($ln in $c.Lines) {
                    if ($ln -match '^SKEY\s+(.+)$') {
                        $weldSkey = $Matches[1].Trim().ToUpperInvariant()
                        break
                    }
                }
                if ($weldSkey -eq 'SC' -or $weldSkey -eq 'FL') {
                    continue
                }
            }

            $compLines = New-Object System.Collections.Generic.List[string]
            $epCount = 0
            $compMappedCode = ''
            $compTag = ''

            foreach ($ln in $c.Lines) {
                $keyword = ($ln -split '\s+', 2)[0].ToUpperInvariant()
                $rest = if ($ln.Length -gt $keyword.Length) { $ln.Substring($keyword.Length).Trim() } else { '' }

                if (-not $allowedKeys.Contains($keyword)) {
                    continue
                }

                # AutoPLANT CONTINUATION components omit FABRICATION-ITEM / ERECTION-ITEM / STATUS / MATERIAL-LIST.
                if ($isContComp -and ($keyword -eq 'FABRICATION-ITEM' -or $keyword -eq 'ERECTION-ITEM' -or $keyword -eq 'STATUS' -or $keyword -eq 'MATERIAL-LIST')) {
                    continue
                }

                # Apply relocated CO-ORDS for junction-placed END-CONNECTION-* components.
                if ($keyword -eq 'CO-ORDS' -and $relocatedCoords.ContainsKey($ci)) {
                    $compLines.Add("    CO-ORDS $($relocatedCoords[$ci])")
                    continue
                }

                # Drop empty PIPING-SPEC values if any.
                if ($keyword -eq 'PIPING-SPEC' -and $rest.Length -eq 0) {
                    continue
                }

                if ($type -ieq 'INSTRUMENT-DIAL') {
                    if ($keyword -eq 'END-POINT') {
                        $epCount++
                        $parts = @($rest -split '\s+')
                        if ($epCount -ge 2 -and $parts.Count -eq 3) {
                            $compLines.Add("    CO-ORDS $rest")
                            continue
                        }
                    } elseif ($keyword -eq 'SKEY' -and $rest -ieq 'IDSC') {
                        $compLines.Add('    SKEY IDPL')
                        continue
                    }
                }

                if ($type -ieq 'BOLT') {
                    if ($keyword -eq 'CO-ORDS') {
                        $parts = @($rest -split '\s+')
                        if ($parts.Count -ge 3) {
                            $compLines.Add("    CO-ORDS $($parts[0]) $($parts[1]) $($parts[2])")
                            continue
                        }
                    } elseif ($keyword -eq 'BOLT-ITEM-CODE') {
                        $mapped = Get-MappedItemCode -OriginalCode $rest -IsBolt $true -CodeMap $codeMap -UsedShortCodes $usedShortCodes -ItemCounter ([ref]$itemCounter) -BoltCounter ([ref]$boltCounter)
                        $compMappedCode = $mapped
                        $origByMapped[$mapped] = $rest
                        if ($usedItemsSet.Add($mapped)) { $usedItems.Add($mapped) }
                        $compLines.Add("    BOLT-ITEM-CODE $mapped")
                        continue
                    }
                }

                if ($type -ieq 'SUPPORT') {
                    if ($keyword -eq 'SKEY' -and $rest -ieq 'SUPP') {
                        $compLines.Add('    SKEY 01HG')
                        continue
                    } elseif ($keyword -eq 'TAG') {
                        $compTag = $rest
                    }
                }

                if (($type -ieq 'MESSAGE' -or $type -ieq 'MESSAGE-CIRCLE' -or $type -ieq 'MESSAGE-SQUARE') -and $keyword -eq 'TEXT') {
                    $cleanText = $rest.Replace('@', ' ')
                    $compLines.Add("    TEXT $cleanText")
                    continue
                }

                if ($type -ieq 'END-CONNECTION-PIPELINE' -and $keyword -eq 'PIPELINE-REFERENCE') {
                    $contRef = Format-ContinuationRef -Ref $rest
                    $compLines.Add("    PIPELINE-REFERENCE $contRef")
                    continue
                }

                if ($keyword -eq 'ITEM-CODE') {
                    $mapped = Get-MappedItemCode -OriginalCode $rest -IsBolt $false -CodeMap $codeMap -UsedShortCodes $usedShortCodes -ItemCounter ([ref]$itemCounter) -BoltCounter ([ref]$boltCounter)
                    $compMappedCode = $mapped
                    $origByMapped[$mapped] = $rest
                    if ($usedItemsSet.Add($mapped)) { $usedItems.Add($mapped) }
                    $compLines.Add("    ITEM-CODE $mapped")
                    continue
                }

                if ($rest.Length -gt 0) {
                    $compLines.Add("    $keyword $rest")
                } else {
                    $compLines.Add("    $keyword")
                }
            }

            if ($type -ieq 'SUPPORT' -and $compMappedCode.Length -gt 0) {
                if ($compTag.Length -eq 0) {
                    $compTag = $origByMapped[$compMappedCode]
                }
                if (-not $tagByMapped.ContainsKey($compMappedCode) -and $compTag.Length -gt 0) {
                    $tagByMapped[$compMappedCode] = $compTag
                }
            }

            $outLines.Add($type)
            foreach ($cl in $compLines) {
                $outLines.Add($cl)
            }
        }

        if ($usedItems.Count -gt 0) {
            $outLines.Add('MATERIALS')
            foreach ($mapped in $usedItems) {
                $orig = $origByMapped[$mapped]
                $outLines.Add("ITEM-CODE $mapped")

                $desc = ''
                if ($globalMatDescs.ContainsKey($orig)) {
                    $desc = $globalMatDescs[$orig]
                } elseif ($globalMaterials.ContainsKey($orig) -and $globalMaterials[$orig].Descriptions.Count -gt 0) {
                    $merged = ''
                    foreach ($dPart in $globalMaterials[$orig].Descriptions) {
                        if ($merged.Length -eq 0) {
                            $merged = $dPart
                        } elseif ($merged.EndsWith(' ') -or $dPart.StartsWith(' ')) {
                            $merged += $dPart
                        } elseif ($merged.Length -ge 58) {
                            $merged += $dPart
                        } else {
                            $merged += ' ' + $dPart
                        }
                    }
                    $desc = [regex]::Replace($merged, '\s{2,}', ' ').Trim()
                }

                if (-not [string]::IsNullOrWhiteSpace($desc)) {
                    $outLines.Add("    DESCRIPTION $desc")
                }

                $tagNum = ''
                if ($tagByMapped.ContainsKey($mapped)) {
                    $tagNum = $tagByMapped[$mapped]
                } elseif ($globalMaterials.ContainsKey($orig) -and -not [string]::IsNullOrWhiteSpace($globalMaterials[$orig].TagNumber)) {
                    $tagNum = $globalMaterials[$orig].TagNumber
                }
                if (-not [string]::IsNullOrWhiteSpace($tagNum)) {
                    $outLines.Add("    TAGNUMBER $tagNum")
                }
            }
        }

        $safeFileName = (Get-SanitizedSegment -Value $drawingRef) + '.pcf'
        $outPath = Join-Path $OutputDir $safeFileName

        if ($NoOverwrite -and (Test-Path -LiteralPath $outPath)) {
            Write-ConvLog "  -> SKIPPED (exists): $outPath"
            continue
        }

        $content = ($outLines -join "`r`n") + "`r`n"
        [System.IO.File]::WriteAllText($outPath, $content, [System.Text.Encoding]::ASCII)
        [void]$createdFiles.Add($outPath)

        Write-ConvLog "  -> $outPath ($($usedItems.Count) material(s), $($codeMap.Count) code mapping(s))"
        foreach ($kv in ($codeMap.GetEnumerator() | Sort-Object -Property Value)) {
            if ($kv.Key -ne $kv.Value) {
                Write-ConvLog "     MAP: $($kv.Key) -> $($kv.Value)"
            }
        }
    }

    return $createdFiles
}

if (-not (Test-Path -LiteralPath $InputPcf)) {
    throw "Input path not found: $InputPcf"
}

$item = Get-Item -LiteralPath $InputPcf
$allOut = New-Object System.Collections.ArrayList
if ($item.PSIsContainer) {
    $files = Get-ChildItem -LiteralPath $InputPcf -Filter '*.pcf' | Sort-Object Name
    foreach ($f in $files) {
        $res = Convert-SinglePcfFile -SourcePath $f.FullName
        foreach ($r in $res) { [void]$allOut.Add($r) }
    }
} else {
    $res = Convert-SinglePcfFile -SourcePath $item.FullName
    foreach ($r in $res) { [void]$allOut.Add($r) }
}

Write-ConvLog "Done. Created $($allOut.Count) AutoPLANT PCF file(s) in $OutputDir"
return $allOut.ToArray()
