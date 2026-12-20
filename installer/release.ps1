# Build a release: .\installer\release.ps1 -Version 1.0.1 [-Publish]
# Produces dist\QuickEncode.exe and dist\QuickEncode.exe.sha256, the two assets the in-app updater looks for.
# -Publish (needs the GitHub CLI `gh`, logged in) creates the GitHub release v<Version> with both.
# Commit and push first: publishing refuses otherwise, and the tag is put on the pushed HEAD commit.
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [switch]$Publish
)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot)

# The release must be built from exactly what is on GitHub. Checked before the slow part.
if ($Publish) {
    $dirty = git status --porcelain
    if ($LASTEXITCODE) { throw 'git status failed' }
    if ($dirty) { throw 'uncommitted changes: commit and push first' }
    $head = git rev-parse HEAD
    $upstream = git rev-parse '@{u}'
    if ($LASTEXITCODE -or $head -ne $upstream) { throw 'HEAD differs from its upstream: push (or pull) first' }
}

dotnet test -c Release
if ($LASTEXITCODE) { throw 'tests failed' }

# A running copy locks its exe.
$out = 'dist'
if (Test-Path dist\QuickEncode.exe) {
    try { [IO.File]::Open((Resolve-Path dist\QuickEncode.exe), 'Open', 'ReadWrite', 'None').Close() }
    catch {
        $out = 'dist-new'
        Write-Warning 'dist\QuickEncode.exe is in use: publishing to dist-new\ instead.'
    }
}

# DebugType=none: no pdb, and no build-machine paths inside the exe.
dotnet publish src\QuickEncode -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -p:Version=$Version -o $out
if ($LASTEXITCODE) { throw 'publish failed' }

$exe = "$out\QuickEncode.exe"
$built = (Get-Item $exe).VersionInfo.FileVersion
if ($built -ne "$Version.0") { throw "built version is $built, not $Version" }
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLower()
Set-Content "$exe.sha256" "$hash  QuickEncode.exe" -Encoding ascii
"Built $exe $Version, sha256 $hash"

if ($Publish) {
    gh release create "v$Version" $exe "$exe.sha256" --repo Krab1/quickencode --target $head --title "QuickEncode $Version" --generate-notes
    if ($LASTEXITCODE) { throw 'gh release failed' }
} else {
    'Not published. Rerun with -Publish to create the GitHub release.'
}
