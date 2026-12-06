<#
.SYNOPSIS
  Builds the single-file installer dist\RevitMCPGraphQL-<version>-Setup.exe:
    1. the Revit add-in for each Revit version (dotnet build "Release R<yy>")
    2. revit-mcp.exe: the Python MCP server frozen with PyInstaller (users need no Python)
       2b. dist\RevitMCPGraphQL-<version>.mcpb: that exe as a Claude Desktop extension (npx @anthropic-ai/mcpb)
    3. makensis installer\RevitMCPGraphQL.nsi
  Used by .github/workflows/release.yml; works the same on a developer machine.

.EXAMPLE
  ./build/package.ps1 -Version 1.2.0
  ./build/package.ps1 -Version 1.2.0 -RevitVersions 2026,2027 -Python py
#>
param(
    [string]$Version = '0.0.0',
    [int[]]$RevitVersions = @(2024, 2025, 2026, 2027),
    [string]$Python = 'python',
    [string]$OutDir = 'dist',
    [string]$MakeNsis = '',
    [switch]$SkipMcpb      # skip the Claude Desktop extension (needs Node.js / npx)
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$Version = $Version.TrimStart('v')
# Windows file versions are 4 numbers: 1.2.3-beta.1 -> 1.2.3.0
$numeric = ($Version -split '[-+]')[0]
$parts = @($numeric.Split('.') | ForEach-Object { [int]$_ })
while ($parts.Count -lt 4) { $parts += 0 }
$fileVersion = ($parts[0..3] -join '.')

$out = Join-Path $root $OutDir
$stage = Join-Path $out 'stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $stage 'addin'), (Join-Path $stage 'mcp') | Out-Null

function Invoke-Checked([string]$what, [scriptblock]$cmd) {
    Write-Host "==> $what" -ForegroundColor Cyan
    # native tools log to stderr: judge them by exit code only (Windows PowerShell 5.1 would stop on stderr)
    $ErrorActionPreference = 'Continue'
    & $cmd 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)" }
}

# ---- 1. Revit add-in, one build per Revit version ------------------------------------------------------------
$project = Join-Path $root 'RevitMCPGraphQL\RevitMCPGraphQL.csproj'
foreach ($year in $RevitVersions) {
    $config = "Release R$($year % 100)"
    Invoke-Checked "Build add-in for Revit $year" {
        dotnet build $project -c $config -nologo -v:minimal `
            -p:DeployRevitAddin=false -p:PublishRevitAddin=true `
            -p:Version=$Version -p:FileVersion=$fileVersion -p:AssemblyVersion=$fileVersion
    }
    $published = Join-Path $root "RevitMCPGraphQL\bin\$config\publish\Revit $year $config addin"
    if (-not (Test-Path "$published\RevitMCPGraphQL.addin")) { throw "No published add-in in $published" }
    $dst = Join-Path $stage "addin\$year"
    Copy-Item $published $dst -Recurse
    Get-ChildItem $dst -Recurse -Include *.pdb | Remove-Item -Force
}

# Section list for the NSIS script (one component per Revit version)
$sections = $RevitVersions | ForEach-Object { "!insertmacro ADDIN_SECTION $_" }
Set-Content (Join-Path $stage 'addin\sections.nsh') $sections -Encoding ASCII
$desc = @('!macro REVIT_DESCRIPTIONS')
$desc += $RevitVersions | ForEach-Object { "  !insertmacro MUI_DESCRIPTION_TEXT `${SecRevit$_} `"Add-in for Autodesk Revit $_.`"" }
$desc += '!macroend', '!macro REVIT_DEFAULTS'
$desc += $RevitVersions | ForEach-Object { "  !insertmacro ADDIN_DEFAULT $_" }
$desc += '!macroend'
Set-Content (Join-Path $stage 'addin\descriptions.nsh') $desc -Encoding ASCII

# ---- 2. MCP server as a standalone exe ----------------------------------------------------------------------
$py = Join-Path $root 'python-mcp'
Invoke-Checked "Install Python build dependencies" {
    & $Python -m pip install --quiet --disable-pip-version-check -r (Join-Path $py 'requirements.txt') pyinstaller
}
$work = Join-Path $out 'pyinstaller'
Invoke-Checked "Freeze revit-mcp.exe" {
    & $Python -m PyInstaller --noconfirm --clean --onefile --console --name revit-mcp `
        --distpath (Join-Path $stage 'mcp') --workpath $work --specpath $work `
        --log-level WARN (Join-Path $py 'revit_mcp_server.py')
}
Set-Content (Join-Path $stage 'mcp\version.txt') $Version -Encoding ASCII
Copy-Item (Join-Path $root 'scripts') (Join-Path $stage 'mcp\scripts') -Recurse

$frozenVersion = & (Join-Path $stage 'mcp\revit-mcp.exe') --version
if ($frozenVersion -ne $Version) { throw "revit-mcp.exe --version printed '$frozenVersion', expected '$Version'" }

# ---- 2b. Claude Desktop extension (.mcpb): the same exe, installed with one click ---------------------------
if (-not $SkipMcpb) {
    $bundle = Join-Path $stage 'mcpb'
    New-Item -ItemType Directory -Force $bundle | Out-Null
    Copy-Item (Join-Path $stage 'mcp') (Join-Path $bundle 'server') -Recurse
    $manifest = Get-Content (Join-Path $root 'installer\mcpb\manifest.json') -Raw -Encoding UTF8
    $manifest = $manifest -replace '"version": "0\.0\.0"', "`"version`": `"$Version`""
    [IO.File]::WriteAllText((Join-Path $bundle 'manifest.json'), $manifest, (New-Object Text.UTF8Encoding $false))
    $mcpb = Join-Path $out "RevitMCPGraphQL-$Version.mcpb"
    Invoke-Checked "Pack Claude Desktop extension" { npx --yes @anthropic-ai/mcpb pack $bundle $mcpb }
    if (-not (Test-Path $mcpb)) { throw "mcpb pack did not write $mcpb" }
}

# ---- 3. Installer ------------------------------------------------------------------------------------------
if (-not $MakeNsis) {
    $MakeNsis = (Get-Command makensis -ErrorAction SilentlyContinue).Source
    if (-not $MakeNsis) {
        $MakeNsis = @("${env:ProgramFiles(x86)}\NSIS\makensis.exe", "$env:ProgramFiles\NSIS\makensis.exe") |
            Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $MakeNsis) { throw "makensis not found: install NSIS 3 (winget install NSIS.NSIS, or choco install nsis)" }
}
$setup = Join-Path $out "RevitMCPGraphQL-$Version-Setup.exe"
Invoke-Checked "Build installer" {
    & $MakeNsis /V2 /INPUTCHARSET UTF8 "/DVERSION=$Version" "/DVIVERSION=$fileVersion" "/DSTAGE=$stage" "/DOUTFILE=$setup" `
        (Join-Path $root 'installer\RevitMCPGraphQL.nsi')
}

$size = [math]::Round((Get-Item $setup).Length / 1MB, 1)
Write-Host "`nInstaller: $setup ($size MB)" -ForegroundColor Green
