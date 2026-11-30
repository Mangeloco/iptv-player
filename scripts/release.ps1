# Cut a release: bump <Version> in the csproj, commit, tag vX.Y.Z, push both.
# GitHub Actions (.github/workflows/release.yml) then builds the installer + portable zip and publishes the Release.
#   powershell -File scripts\release.ps1 -Version 2.2.0 [-Message "what changed"]
param(
  [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
  [string]$Message = ""
)
$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")

if (git status --porcelain) { throw "Working tree not clean - commit or stash first." }
if (git tag -l "v$Version") { throw "Tag v$Version already exists." }

$csproj = "IptvPlayer.csproj"
$xml = Get-Content $csproj -Raw
$xml = [regex]::Replace($xml, '<Version>[^<]+</Version>', "<Version>$Version</Version>")
[IO.File]::WriteAllText((Resolve-Path $csproj), $xml)   # no BOM
git add $csproj
git -c core.safecrlf=false commit -q -m "Release v$Version$(if ($Message) { ": $Message" })"
git tag -a "v$Version" -m "Loco's IPTV Player $Version$(if ($Message) { " - $Message" })"

$env:GIT_SSH_COMMAND = "ssh -i C:/Users/Administrator/.ssh/id_ed25519_github -o IdentitiesOnly=yes -o BatchMode=yes -o StrictHostKeyChecking=accept-new"
Remove-Item Env:HTTPS_PROXY, Env:HTTP_PROXY -ErrorAction SilentlyContinue
$ErrorActionPreference = "Continue"   # git push writes progress to stderr; with Stop, PS 5.1 aborts after the first push
git push origin main 2>&1 | ForEach-Object { "$_" } | Select-String 'main|error|fatal'
git push origin "v$Version" 2>&1 | ForEach-Object { "$_" } | Select-String 'new tag|error|fatal'
"Tagged v$Version. Watch: https://github.com/Mangeloco/iptv-player/actions   Release: https://github.com/Mangeloco/iptv-player/releases/tag/v$Version"
