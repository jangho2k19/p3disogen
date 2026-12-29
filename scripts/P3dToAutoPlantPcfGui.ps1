[CmdletBinding()]
param(
    [switch]$TestInitOnly
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ConverterScript = Join-Path $ScriptDir 'Convert-P3dPcfToAutoPlant.ps1'
$SettingsPath = Join-Path $ScriptDir 'p3d_to_ap_gui.json'

$DefaultProjRoot = 'L:\VICAN\PROJECT_3D_NEW\MACKAYRIVER\MK'
if (-not (Test-Path -LiteralPath (Join-Path $DefaultProjRoot 'Config\Isogen'))) {
    $DefaultProjRoot = 'C:\ACAD_TEMP\Suncor\OS_MM'
}

$DefaultSettings = [ordered]@{
    OutputDir        = 'C:\ACAD_TEMP\Suncor\OS_MM\pcf'
    DwgDir           = 'C:\ACAD_TEMP\Suncor\OS_MM\DWG'
    IsogenFls        = 'isogen.fls'
    Area             = ''
    ProjectRoot      = $DefaultProjRoot
    UserPrefPath     = 'C:\ProgramData\Bentley\Plant V8i\xchg\userpref.ini'
    AtIgenPath       = 'C:\Program Files (x86)\Bentley\Plant V8i\Bin\at_igen.exe'
    Overwrite        = $true
    AutoLaunchIsogen = $false
    LastInputDir     = 'D:\VS\ISO'
}

function Load-GuiSettings {
    $cfg = [ordered]@{}
    foreach ($k in $DefaultSettings.Keys) {
        $cfg[$k] = $DefaultSettings[$k]
    }
    if (Test-Path -LiteralPath $SettingsPath) {
        try {
            $raw = Get-Content -LiteralPath $SettingsPath -Raw | ConvertFrom-Json
            foreach ($k in $DefaultSettings.Keys) {
                $prop = $raw.PSObject.Properties[$k]
                if ($null -ne $prop -and $null -ne $prop.Value) {
                    $cfg[$k] = $prop.Value
                }
            }
        } catch {
            # Keep defaults if settings file is unreadable.
        }
    }
    return $cfg
}

function Save-GuiSettings {
    param([hashtable]$Cfg)
    try {
        $json = $Cfg | ConvertTo-Json -Depth 3
        [System.IO.File]::WriteAllText($SettingsPath, $json, [System.Text.Encoding]::UTF8)
    } catch {
        # Ignore settings write failures.
    }
}

$cfg = Load-GuiSettings

# --- Main Form ---
$form = New-Object System.Windows.Forms.Form
$form.Text = 'Plant 3D PCF -> AutoPLANT ISOGEN Batch Converter'
$form.Size = New-Object System.Drawing.Size(790, 710)
$form.MinimumSize = New-Object System.Drawing.Size(720, 620)
$form.StartPosition = 'CenterScreen'
$form.Font = New-Object System.Drawing.Font('Segoe UI', 9)

# --- Group 1: Input Files ---
$grpInput = New-Object System.Windows.Forms.GroupBox
$grpInput.Text = '1. Input Plant 3D PCF Files (drag && drop .pcf files or folders here)'
$grpInput.Location = New-Object System.Drawing.Point(12, 10)
$grpInput.Size = New-Object System.Drawing.Size(750, 178)
$grpInput.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Left, Right'
$form.Controls.Add($grpInput)

$lstFiles = New-Object System.Windows.Forms.ListBox
$lstFiles.Location = New-Object System.Drawing.Point(12, 22)
$lstFiles.Size = New-Object System.Drawing.Size(590, 122)
$lstFiles.SelectionMode = 'MultiExtended'
$lstFiles.HorizontalScrollbar = $true
$lstFiles.AllowDrop = $true
$lstFiles.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Bottom, Left, Right'
$grpInput.Controls.Add($lstFiles)

$lblCount = New-Object System.Windows.Forms.Label
$lblCount.Text = '0 file(s) queued'
$lblCount.Location = New-Object System.Drawing.Point(12, 150)
$lblCount.Size = New-Object System.Drawing.Size(400, 20)
$lblCount.Anchor = [System.Windows.Forms.AnchorStyles]'Bottom, Left'
$grpInput.Controls.Add($lblCount)

$btnAddFiles = New-Object System.Windows.Forms.Button
$btnAddFiles.Text = 'Add PCF Files...'
$btnAddFiles.Location = New-Object System.Drawing.Point(612, 22)
$btnAddFiles.Size = New-Object System.Drawing.Size(126, 28)
$btnAddFiles.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpInput.Controls.Add($btnAddFiles)

$btnAddFolder = New-Object System.Windows.Forms.Button
$btnAddFolder.Text = 'Add Folder...'
$btnAddFolder.Location = New-Object System.Drawing.Point(612, 54)
$btnAddFolder.Size = New-Object System.Drawing.Size(126, 28)
$btnAddFolder.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpInput.Controls.Add($btnAddFolder)

$btnRemove = New-Object System.Windows.Forms.Button
$btnRemove.Text = 'Remove Selected'
$btnRemove.Location = New-Object System.Drawing.Point(612, 86)
$btnRemove.Size = New-Object System.Drawing.Size(126, 28)
$btnRemove.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpInput.Controls.Add($btnRemove)

$btnClear = New-Object System.Windows.Forms.Button
$btnClear.Text = 'Clear All'
$btnClear.Location = New-Object System.Drawing.Point(612, 118)
$btnClear.Size = New-Object System.Drawing.Size(126, 28)
$btnClear.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpInput.Controls.Add($btnClear)

# --- Group 2: Output & Options ---
$grpOut = New-Object System.Windows.Forms.GroupBox
$grpOut.Text = '2. Output && Options'
$grpOut.Location = New-Object System.Drawing.Point(12, 196)
$grpOut.Size = New-Object System.Drawing.Size(750, 206)
$grpOut.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Left, Right'
$form.Controls.Add($grpOut)

$lblOutDir = New-Object System.Windows.Forms.Label
$lblOutDir.Text = 'Output PCF Folder:'
$lblOutDir.Location = New-Object System.Drawing.Point(12, 26)
$lblOutDir.Size = New-Object System.Drawing.Size(122, 20)
$grpOut.Controls.Add($lblOutDir)

$txtOutDir = New-Object System.Windows.Forms.TextBox
$txtOutDir.Text = [string]$cfg['OutputDir']
$txtOutDir.Location = New-Object System.Drawing.Point(138, 23)
$txtOutDir.Size = New-Object System.Drawing.Size(362, 23)
$txtOutDir.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Left, Right'
$grpOut.Controls.Add($txtOutDir)

$btnBrowseOut = New-Object System.Windows.Forms.Button
$btnBrowseOut.Text = 'Browse...'
$btnBrowseOut.Location = New-Object System.Drawing.Point(506, 22)
$btnBrowseOut.Size = New-Object System.Drawing.Size(68, 25)
$btnBrowseOut.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpOut.Controls.Add($btnBrowseOut)

$btnPresetOut = New-Object System.Windows.Forms.Button
$btnPresetOut.Text = 'OUT'
$btnPresetOut.Location = New-Object System.Drawing.Point(580, 22)
$btnPresetOut.Size = New-Object System.Drawing.Size(44, 25)
$btnPresetOut.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpOut.Controls.Add($btnPresetOut)

$btnPresetOsMm = New-Object System.Windows.Forms.Button
$btnPresetOsMm.Text = 'OS_MM'
$btnPresetOsMm.Location = New-Object System.Drawing.Point(628, 22)
$btnPresetOsMm.Size = New-Object System.Drawing.Size(62, 25)
$btnPresetOsMm.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpOut.Controls.Add($btnPresetOsMm)

$btnOpenOutInline = New-Object System.Windows.Forms.Button
$btnOpenOutInline.Text = 'Open'
$btnOpenOutInline.Location = New-Object System.Drawing.Point(694, 22)
$btnOpenOutInline.Size = New-Object System.Drawing.Size(44, 25)
$btnOpenOutInline.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpOut.Controls.Add($btnOpenOutInline)

$lblFls = New-Object System.Windows.Forms.Label
$lblFls.Text = 'ISOGEN-FILES:'
$lblFls.Location = New-Object System.Drawing.Point(12, 56)
$lblFls.Size = New-Object System.Drawing.Size(122, 20)
$grpOut.Controls.Add($lblFls)

$txtFls = New-Object System.Windows.Forms.TextBox
$txtFls.Text = [string]$cfg['IsogenFls']
$txtFls.Location = New-Object System.Drawing.Point(138, 53)
$txtFls.Size = New-Object System.Drawing.Size(220, 23)
$grpOut.Controls.Add($txtFls)

$lblArea = New-Object System.Windows.Forms.Label
$lblArea.Text = 'AREA Override (optional):'
$lblArea.Location = New-Object System.Drawing.Point(378, 56)
$lblArea.Size = New-Object System.Drawing.Size(148, 20)
$grpOut.Controls.Add($lblArea)

$txtArea = New-Object System.Windows.Forms.TextBox
$txtArea.Text = [string]$cfg['Area']
$txtArea.Location = New-Object System.Drawing.Point(528, 53)
$txtArea.Size = New-Object System.Drawing.Size(210, 23)
$txtArea.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Left, Right'
$grpOut.Controls.Add($txtArea)

$lblAtIgen = New-Object System.Windows.Forms.Label
$lblAtIgen.Text = 'AutoPLANT ISOGEN:'
$lblAtIgen.Location = New-Object System.Drawing.Point(12, 86)
$lblAtIgen.Size = New-Object System.Drawing.Size(122, 20)
$grpOut.Controls.Add($lblAtIgen)

$txtAtIgen = New-Object System.Windows.Forms.TextBox
$txtAtIgen.Text = [string]$cfg['AtIgenPath']
$txtAtIgen.Location = New-Object System.Drawing.Point(138, 83)
$txtAtIgen.Size = New-Object System.Drawing.Size(526, 23)
$txtAtIgen.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Left, Right'
$grpOut.Controls.Add($txtAtIgen)

$btnBrowseAtIgen = New-Object System.Windows.Forms.Button
$btnBrowseAtIgen.Text = 'Browse...'
$btnBrowseAtIgen.Location = New-Object System.Drawing.Point(670, 82)
$btnBrowseAtIgen.Size = New-Object System.Drawing.Size(68, 25)
$btnBrowseAtIgen.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpOut.Controls.Add($btnBrowseAtIgen)

$lblProjRoot = New-Object System.Windows.Forms.Label
$lblProjRoot.Text = 'Project Root:'
$lblProjRoot.Location = New-Object System.Drawing.Point(12, 116)
$lblProjRoot.Size = New-Object System.Drawing.Size(122, 20)
$grpOut.Controls.Add($lblProjRoot)

$txtProjRoot = New-Object System.Windows.Forms.TextBox
$txtProjRoot.Text = [string]$cfg['ProjectRoot']
$txtProjRoot.Location = New-Object System.Drawing.Point(138, 113)
$txtProjRoot.Size = New-Object System.Drawing.Size(526, 23)
$txtProjRoot.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Left, Right'
$grpOut.Controls.Add($txtProjRoot)

$btnBrowseProjRoot = New-Object System.Windows.Forms.Button
$btnBrowseProjRoot.Text = 'Browse...'
$btnBrowseProjRoot.Location = New-Object System.Drawing.Point(670, 112)
$btnBrowseProjRoot.Size = New-Object System.Drawing.Size(68, 25)
$btnBrowseProjRoot.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpOut.Controls.Add($btnBrowseProjRoot)

$lblUserPref = New-Object System.Windows.Forms.Label
$lblUserPref.Text = 'UserPref INI:'
$lblUserPref.Location = New-Object System.Drawing.Point(12, 146)
$lblUserPref.Size = New-Object System.Drawing.Size(122, 20)
$grpOut.Controls.Add($lblUserPref)

$txtUserPref = New-Object System.Windows.Forms.TextBox
$txtUserPref.Text = [string]$cfg['UserPrefPath']
$txtUserPref.Location = New-Object System.Drawing.Point(138, 143)
$txtUserPref.Size = New-Object System.Drawing.Size(526, 23)
$txtUserPref.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Left, Right'
$grpOut.Controls.Add($txtUserPref)

$btnBrowseUserPref = New-Object System.Windows.Forms.Button
$btnBrowseUserPref.Text = 'Browse...'
$btnBrowseUserPref.Location = New-Object System.Drawing.Point(670, 142)
$btnBrowseUserPref.Size = New-Object System.Drawing.Size(68, 25)
$btnBrowseUserPref.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$grpOut.Controls.Add($btnBrowseUserPref)

$chkOverwrite = New-Object System.Windows.Forms.CheckBox
$chkOverwrite.Text = 'Overwrite existing PCF files'
$chkOverwrite.Checked = [bool]$cfg['Overwrite']
$chkOverwrite.Location = New-Object System.Drawing.Point(138, 174)
$chkOverwrite.Size = New-Object System.Drawing.Size(220, 22)
$grpOut.Controls.Add($chkOverwrite)

$chkAutoLaunch = New-Object System.Windows.Forms.CheckBox
$chkAutoLaunch.Text = 'Launch AutoPLANT ISOGEN (at_igen.exe) after batch convert'
$chkAutoLaunch.Checked = [bool]$cfg['AutoLaunchIsogen']
$chkAutoLaunch.Location = New-Object System.Drawing.Point(378, 174)
$chkAutoLaunch.Size = New-Object System.Drawing.Size(360, 22)
$grpOut.Controls.Add($chkAutoLaunch)

# --- Group 3: Actions & Progress ---
$btnConvert = New-Object System.Windows.Forms.Button
$btnConvert.Text = 'Convert Batch'
$btnConvert.Font = New-Object System.Drawing.Font('Segoe UI', 9.5, [System.Drawing.FontStyle]::Bold)
$btnConvert.Location = New-Object System.Drawing.Point(12, 410)
$btnConvert.Size = New-Object System.Drawing.Size(140, 34)
$btnConvert.BackColor = [System.Drawing.Color]::FromArgb(0, 120, 212)
$btnConvert.ForeColor = [System.Drawing.Color]::White
$btnConvert.FlatStyle = 'Flat'
$form.Controls.Add($btnConvert)

$btnLaunchIsogen = New-Object System.Windows.Forms.Button
$btnLaunchIsogen.Text = 'Open AutoPLANT ISOGEN'
$btnLaunchIsogen.Location = New-Object System.Drawing.Point(160, 410)
$btnLaunchIsogen.Size = New-Object System.Drawing.Size(172, 34)
$form.Controls.Add($btnLaunchIsogen)

$btnOpenPcf = New-Object System.Windows.Forms.Button
$btnOpenPcf.Text = 'Open PCF Folder'
$btnOpenPcf.Location = New-Object System.Drawing.Point(340, 410)
$btnOpenPcf.Size = New-Object System.Drawing.Size(124, 34)
$form.Controls.Add($btnOpenPcf)

$btnOpenDwg = New-Object System.Windows.Forms.Button
$btnOpenDwg.Text = 'Open DWG Folder'
$btnOpenDwg.Location = New-Object System.Drawing.Point(472, 410)
$btnOpenDwg.Size = New-Object System.Drawing.Size(128, 34)
$form.Controls.Add($btnOpenDwg)

$btnClearLog = New-Object System.Windows.Forms.Button
$btnClearLog.Text = 'Clear Log'
$btnClearLog.Location = New-Object System.Drawing.Point(674, 410)
$btnClearLog.Size = New-Object System.Drawing.Size(88, 34)
$btnClearLog.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Right'
$form.Controls.Add($btnClearLog)

$progressBar = New-Object System.Windows.Forms.ProgressBar
$progressBar.Location = New-Object System.Drawing.Point(12, 452)
$progressBar.Size = New-Object System.Drawing.Size(750, 18)
$progressBar.Minimum = 0
$progressBar.Value = 0
$progressBar.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Left, Right'
$form.Controls.Add($progressBar)

# --- Group 4: Live Log ---
$grpLog = New-Object System.Windows.Forms.GroupBox
$grpLog.Text = 'Conversion Log'
$grpLog.Location = New-Object System.Drawing.Point(12, 476)
$grpLog.Size = New-Object System.Drawing.Size(750, 184)
$grpLog.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Bottom, Left, Right'
$form.Controls.Add($grpLog)

$txtLog = New-Object System.Windows.Forms.TextBox
$txtLog.Multiline = $true
$txtLog.ReadOnly = $true
$txtLog.ScrollBars = 'Both'
$txtLog.WordWrap = $false
$txtLog.Font = New-Object System.Drawing.Font('Consolas', 8.75)
$txtLog.Location = New-Object System.Drawing.Point(10, 20)
$txtLog.Size = New-Object System.Drawing.Size(730, 154)
$txtLog.Anchor = [System.Windows.Forms.AnchorStyles]'Top, Bottom, Left, Right'
$grpLog.Controls.Add($txtLog)

# --- Helpers ---
function Append-Log {
    param([string]$Message)
    $stamp = (Get-Date).ToString('HH:mm:ss')
    $txtLog.AppendText("[$stamp] $Message`r`n")
    $txtLog.SelectionStart = $txtLog.TextLength
    $txtLog.ScrollToCaret()
    [System.Windows.Forms.Application]::DoEvents()
}

function Update-Count {
    $lblCount.Text = "$($lstFiles.Items.Count) file(s) queued"
}

function Add-PcfPaths {
    param([string[]]$Paths)
    $existing = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($it in $lstFiles.Items) {
        [void]$existing.Add([string]$it)
    }

    $added = 0
    foreach ($p in $Paths) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        if (-not (Test-Path -LiteralPath $p)) { continue }
        $it = Get-Item -LiteralPath $p
        if ($it.PSIsContainer) {
            $found = Get-ChildItem -LiteralPath $it.FullName -Filter '*.pcf' -File -ErrorAction SilentlyContinue | Sort-Object Name
            foreach ($f in $found) {
                if ($existing.Add($f.FullName)) {
                    [void]$lstFiles.Items.Add($f.FullName)
                    $added++
                }
            }
        } elseif ($it.Extension -ieq '.pcf') {
            if ($existing.Add($it.FullName)) {
                [void]$lstFiles.Items.Add($it.FullName)
                $added++
            }
        }
    }

    Update-Count
    if ($added -gt 0) {
        Append-Log "Added $added PCF file(s) to queue."
    }
}

function Open-FolderSafe {
    param([string]$Path, [string]$Label)
    if ([string]::IsNullOrWhiteSpace($Path)) {
        [System.Windows.Forms.MessageBox]::Show("$Label path is empty.", 'Folder Not Set', 'OK', 'Warning') | Out-Null
        return
    }
    if (-not (Test-Path -LiteralPath $Path)) {
        try {
            New-Item -ItemType Directory -Force -Path $Path | Out-Null
        } catch {
            [System.Windows.Forms.MessageBox]::Show("Cannot open or create $Label folder:`n$Path", 'Error', 'OK', 'Error') | Out-Null
            return
        }
    }
    Start-Process explorer.exe -ArgumentList "`"$Path`""
}

function Launch-AutoPlantIsogen {
    $exe = $txtAtIgen.Text.Trim()
    if ([string]::IsNullOrWhiteSpace($exe) -or -not (Test-Path -LiteralPath $exe)) {
        [System.Windows.Forms.MessageBox]::Show("AutoPLANT ISOGEN executable not found:`n$exe", 'Not Found', 'OK', 'Error') | Out-Null
        return
    }
    $projRoot = $txtProjRoot.Text.Trim().TrimEnd('\')
    if ([string]::IsNullOrWhiteSpace($projRoot) -or -not (Test-Path -LiteralPath (Join-Path $projRoot 'Config\Isogen'))) {
        [System.Windows.Forms.MessageBox]::Show("Project Root does not contain Config\Isogen:`n$projRoot", 'Invalid Project Root', 'OK', 'Warning') | Out-Null
        return
    }
    try {
        $configDir = Join-Path $projRoot 'Config'
        $argList = "-r`"$projRoot`" -p`"$configDir`" -n`"Isogen`""
        $userPref = $txtUserPref.Text.Trim()
        if (-not [string]::IsNullOrWhiteSpace($userPref)) {
            if (-not (Test-Path -LiteralPath $userPref -PathType Leaf)) {
                [System.Windows.Forms.MessageBox]::Show("UserPref INI file not found:`n$userPref", 'Invalid UserPref INI', 'OK', 'Warning') | Out-Null
                return
            }
            $argList += " -i`"$userPref`""
        }
        Start-Process -FilePath $exe -ArgumentList $argList -WorkingDirectory (Split-Path -Parent $exe)
        Append-Log "Launched: $exe $argList"
    } catch {
        Append-Log "ERROR launching AutoPLANT ISOGEN: $($_.Exception.Message)"
        [System.Windows.Forms.MessageBox]::Show("Failed to launch:`n$($_.Exception.Message)", 'Error', 'OK', 'Error') | Out-Null
    }
}

function Save-CurrentSettings {
    $newCfg = [ordered]@{
        OutputDir        = $txtOutDir.Text.Trim()
        DwgDir           = [string]$cfg['DwgDir']
        IsogenFls        = $txtFls.Text.Trim()
        Area             = $txtArea.Text.Trim()
        ProjectRoot      = $txtProjRoot.Text.Trim()
        UserPrefPath     = $txtUserPref.Text.Trim()
        AtIgenPath       = $txtAtIgen.Text.Trim()
        Overwrite        = $chkOverwrite.Checked
        AutoLaunchIsogen = $chkAutoLaunch.Checked
        LastInputDir     = [string]$cfg['LastInputDir']
    }
    Save-GuiSettings -Cfg $newCfg
}

function Set-ControlsEnabled {
    param([bool]$Enabled)
    $btnAddFiles.Enabled = $Enabled
    $btnAddFolder.Enabled = $Enabled
    $btnRemove.Enabled = $Enabled
    $btnClear.Enabled = $Enabled
    $btnBrowseOut.Enabled = $Enabled
    $btnPresetOut.Enabled = $Enabled
    $btnPresetOsMm.Enabled = $Enabled
    $btnBrowseAtIgen.Enabled = $Enabled
    $btnBrowseProjRoot.Enabled = $Enabled
    $btnBrowseUserPref.Enabled = $Enabled
    $btnConvert.Enabled = $Enabled
    $btnLaunchIsogen.Enabled = $Enabled
    $lstFiles.Enabled = $Enabled
    $txtOutDir.Enabled = $Enabled
    $txtFls.Enabled = $Enabled
    $txtArea.Enabled = $Enabled
    $txtProjRoot.Enabled = $Enabled
    $txtUserPref.Enabled = $Enabled
    $txtAtIgen.Enabled = $Enabled
    $chkOverwrite.Enabled = $Enabled
    $chkAutoLaunch.Enabled = $Enabled
}

# --- Events ---
$lstFiles.Add_DragEnter({
    param($s, $e)
    if ($e.Data.GetDataPresent([System.Windows.Forms.DataFormats]::FileDrop)) {
        $e.Effect = [System.Windows.Forms.DragDropEffects]::Copy
    } else {
        $e.Effect = [System.Windows.Forms.DragDropEffects]::None
    }
})

$lstFiles.Add_DragDrop({
    param($s, $e)
    $dropped = $e.Data.GetData([System.Windows.Forms.DataFormats]::FileDrop)
    if ($null -ne $dropped) {
        Add-PcfPaths -Paths ([string[]]$dropped)
    }
})

$btnAddFiles.Add_Click({
    $dlg = New-Object System.Windows.Forms.OpenFileDialog
    $dlg.Filter = 'PCF files (*.pcf)|*.pcf|All files (*.*)|*.*'
    $dlg.Multiselect = $true
    $dlg.Title = 'Select Plant 3D PCF file(s)'
    if (Test-Path -LiteralPath ([string]$cfg['LastInputDir'])) {
        $dlg.InitialDirectory = [string]$cfg['LastInputDir']
    }
    if ($dlg.ShowDialog($form) -eq [System.Windows.Forms.DialogResult]::OK) {
        if ($dlg.FileNames.Count -gt 0) {
            $cfg['LastInputDir'] = Split-Path -Parent $dlg.FileNames[0]
            Save-CurrentSettings
        }
        Add-PcfPaths -Paths $dlg.FileNames
    }
})

$btnAddFolder.Add_Click({
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = 'Select folder containing Plant 3D .pcf files'
    if (Test-Path -LiteralPath ([string]$cfg['LastInputDir'])) {
        $dlg.SelectedPath = [string]$cfg['LastInputDir']
    }
    if ($dlg.ShowDialog($form) -eq [System.Windows.Forms.DialogResult]::OK) {
        $cfg['LastInputDir'] = $dlg.SelectedPath
        Save-CurrentSettings
        Add-PcfPaths -Paths @($dlg.SelectedPath)
    }
})

$btnRemove.Add_Click({
    $sel = @($lstFiles.SelectedItems)
    foreach ($it in $sel) {
        $lstFiles.Items.Remove($it)
    }
    Update-Count
})

$btnClear.Add_Click({
    $lstFiles.Items.Clear()
    Update-Count
})

$btnBrowseOut.Add_Click({
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = 'Select AutoPLANT ISOGEN output PCF folder'
    if (Test-Path -LiteralPath $txtOutDir.Text.Trim()) {
        $dlg.SelectedPath = $txtOutDir.Text.Trim()
    }
    if ($dlg.ShowDialog($form) -eq [System.Windows.Forms.DialogResult]::OK) {
        $txtOutDir.Text = $dlg.SelectedPath
        Save-CurrentSettings
    }
})

$btnPresetOut.Add_Click({
    $txtOutDir.Text = 'D:\VS\ISO\AUTOPLANT\OUT'
    Save-CurrentSettings
})

$btnPresetOsMm.Add_Click({
    $txtOutDir.Text = 'C:\ACAD_TEMP\Suncor\OS_MM\pcf'
    Save-CurrentSettings
})

$btnOpenOutInline.Add_Click({ Open-FolderSafe -Path $txtOutDir.Text.Trim() -Label 'Output PCF' })
$btnOpenPcf.Add_Click({ Open-FolderSafe -Path $txtOutDir.Text.Trim() -Label 'Output PCF' })
$btnOpenDwg.Add_Click({ Open-FolderSafe -Path ([string]$cfg['DwgDir']) -Label 'Output DWG' })

$btnBrowseAtIgen.Add_Click({
    $dlg = New-Object System.Windows.Forms.OpenFileDialog
    $dlg.Filter = 'Executable (*.exe)|*.exe|All files (*.*)|*.*'
    $dlg.Title = 'Locate at_igen.exe'
    $cur = $txtAtIgen.Text.Trim()
    if (-not [string]::IsNullOrWhiteSpace($cur) -and (Test-Path -LiteralPath (Split-Path -Parent $cur))) {
        $dlg.InitialDirectory = Split-Path -Parent $cur
    }
    if ($dlg.ShowDialog($form) -eq [System.Windows.Forms.DialogResult]::OK) {
        $txtAtIgen.Text = $dlg.FileName
        Save-CurrentSettings
    }
})

$btnBrowseProjRoot.Add_Click({
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = 'Select AutoPLANT Project Root folder (containing Config\Isogen)'
    if (Test-Path -LiteralPath $txtProjRoot.Text.Trim()) {
        $dlg.SelectedPath = $txtProjRoot.Text.Trim()
    }
    if ($dlg.ShowDialog($form) -eq [System.Windows.Forms.DialogResult]::OK) {
        $txtProjRoot.Text = $dlg.SelectedPath
        Save-CurrentSettings
    }
})

$btnBrowseUserPref.Add_Click({
    $dlg = New-Object System.Windows.Forms.OpenFileDialog
    $dlg.Filter = 'INI files (*.ini)|*.ini|All files (*.*)|*.*'
    $dlg.Title = 'Locate userpref.ini'
    $cur = $txtUserPref.Text.Trim()
    if (-not [string]::IsNullOrWhiteSpace($cur)) {
        $parent = Split-Path -Parent $cur
        if (-not [string]::IsNullOrWhiteSpace($parent) -and (Test-Path -LiteralPath $parent)) {
            $dlg.InitialDirectory = $parent
        }
    }
    if ($dlg.ShowDialog($form) -eq [System.Windows.Forms.DialogResult]::OK) {
        $txtUserPref.Text = $dlg.FileName
        Save-CurrentSettings
    }
})

$btnLaunchIsogen.Add_Click({ Launch-AutoPlantIsogen })
$btnClearLog.Add_Click({ $txtLog.Clear() })

$btnConvert.Add_Click({
    if ($lstFiles.Items.Count -eq 0) {
        [System.Windows.Forms.MessageBox]::Show('Please add at least one Plant 3D .pcf file first.', 'No Input Files', 'OK', 'Warning') | Out-Null
        return
    }
    if (-not (Test-Path -LiteralPath $ConverterScript)) {
        [System.Windows.Forms.MessageBox]::Show("Converter script not found:`n$ConverterScript", 'Missing Script', 'OK', 'Error') | Out-Null
        return
    }
    $outDir = $txtOutDir.Text.Trim()
    if ([string]::IsNullOrWhiteSpace($outDir)) {
        [System.Windows.Forms.MessageBox]::Show('Please specify an Output PCF Folder.', 'Missing Output Folder', 'OK', 'Warning') | Out-Null
        return
    }
    $fls = $txtFls.Text.Trim()
    if ([string]::IsNullOrWhiteSpace($fls)) { $fls = 'isogen.fls' }
    $areaVal = $txtArea.Text.Trim()

    Save-CurrentSettings
    Set-ControlsEnabled -Enabled $false
    $form.Cursor = [System.Windows.Forms.Cursors]::WaitCursor

    $total = $lstFiles.Items.Count
    $okInputs = 0
    $failInputs = 0
    $totalOutPcfs = 0

    $progressBar.Minimum = 0
    $progressBar.Maximum = $total
    $progressBar.Value = 0

    Append-Log "=== Starting batch conversion ($total input file(s)) -> $outDir ==="
    try {
        if (-not (Test-Path -LiteralPath $outDir)) {
            New-Item -ItemType Directory -Force -Path $outDir | Out-Null
        }

        $logCallback = {
            param($m)
            Append-Log $m
        }

        for ($i = 0; $i -lt $total; $i++) {
            $inFile = [string]$lstFiles.Items[$i]
            try {
                $params = @{
                    InputPcf  = $inFile
                    OutputDir = $outDir
                    IsogenFls = $fls
                    Area      = $areaVal
                    OnLog     = $logCallback
                }
                if (-not $chkOverwrite.Checked) {
                    $params['NoOverwrite'] = $true
                }
                $res = & $ConverterScript @params
                $okInputs++
                if ($null -ne $res) {
                    $totalOutPcfs += @($res).Count
                }
            } catch {
                $failInputs++
                Append-Log "ERROR on $([System.IO.Path]::GetFileName($inFile)): $($_.Exception.Message)"
            }
            $progressBar.Value = $i + 1
            [System.Windows.Forms.Application]::DoEvents()
        }

        Append-Log "=== Finished: Converted $okInputs/$total input(s) -> $totalOutPcfs output PCF(s) (Errors: $failInputs) ==="

        if ($chkAutoLaunch.Checked -and $okInputs -gt 0) {
            Launch-AutoPlantIsogen
        }
    } finally {
        $form.Cursor = [System.Windows.Forms.Cursors]::Default
        Set-ControlsEnabled -Enabled $true
    }
})

$form.Add_FormClosing({
    Save-CurrentSettings
})

if ($TestInitOnly) {
    Write-Output "TEST_INIT_OK: OutDir=$($txtOutDir.Text) | Fls=$($txtFls.Text) | ProjRoot=$($txtProjRoot.Text) | AtIgen=$($txtAtIgen.Text) | Overwrite=$($chkOverwrite.Checked) | AutoLaunch=$($chkAutoLaunch.Checked) | UserPref=$($txtUserPref.Text)"
    $form.Dispose()
    exit 0
}

[void]$form.ShowDialog()
$form.Dispose()
