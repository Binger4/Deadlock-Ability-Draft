$ErrorActionPreference = 'Stop'
$integration = Split-Path $PSScriptRoot
$temporary = Join-Path $integration ('local/client-install-check-' + [guid]::NewGuid().ToString('N'))
$addons = Join-Path $temporary 'game/citadel/addons'
New-Item -ItemType Directory -Path $addons -Force | Out-Null
$infoPath = Join-Path $temporary 'game/citadel/gameinfo.gi'
function Check-Install([bool]$Expected, [string]$Name) {
    $passed = $true
    try { & (Join-Path $integration 'Test-LocalClient.ps1') -GameRoot $temporary | Out-Null }
    catch { $passed = $false }
    if ($passed -ne $Expected) { throw "FAIL: $Name" }
    Write-Output "PASS: $Name"
}
try {
    [IO.File]::WriteAllText($infoPath, "SearchPaths`n{`n Game citadel/addons`n Game citadel`n}")
    Check-Install $false 'An empty addon installation cannot claim readiness'
    $package = Join-Path $addons 'pak02_dir.vpk'
    [IO.File]::WriteAllText($package, 'old menu-only VPK')
    Check-Install $false 'A stale menu-only package is rejected'
    Copy-Item -LiteralPath (Join-Path $integration 'dist/ability_draft_base.vpk') -Destination $package -Force
    Check-Install $true 'The complete package works with the normal mod-manager SearchPaths'
    $versionPath = Join-Path $temporary 'game/citadel/steam.inf'
    [IO.File]::WriteAllText($versionPath, "ClientVersion=999999`n")
    Check-Install $false 'A game update invalidates the previous full ability catalogue before servers start'
    # Exercise the same guard used by the installer before it replaces any files.
    . (Join-Path $integration 'AbilityDraftPackage.ps1')
    $packageDirectory = Join-Path $temporary 'package'
    $serverPath = Join-Path $temporary 'game/citadel/bin/win64/server.dll'
    New-Item -ItemType Directory -Path $packageDirectory,(Split-Path $serverPath) -Force | Out-Null
    [IO.File]::WriteAllText($serverPath, 'current game binary')
    $build = @{ GameBuild = 999999; ServerSha256 = (Get-FileHash -LiteralPath $serverPath).Hash }
    $build | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $packageDirectory 'game-build.json')
    Assert-AbilityDraftGameBuild $temporary $packageDirectory
    Write-Output 'PASS: Installer accepts a VPK built for the exact current game binary'
    [IO.File]::WriteAllText($serverPath, 'updated game binary')
    $rejected = $false
    try { Assert-AbilityDraftGameBuild $temporary $packageDirectory }
    catch { $rejected = $_.Exception.Message -like 'Deadlock was updated*' }
    if (!$rejected) { throw 'FAIL: Installer accepted changed server bytes under the same build number' }
    Write-Output 'PASS: Installer rejects changed server bytes before replacing files'
    Remove-Item -LiteralPath $versionPath
    $stale = Join-Path $addons 'pak52_dir.vpk'
    $bytes = [IO.File]::ReadAllBytes($package)
    $bytes[$bytes.Length - 1] = $bytes[$bytes.Length - 1] -bxor 1
    [IO.File]::WriteAllBytes($stale, $bytes)
    Check-Install $false 'An older Ability Draft copy cannot override the current package silently'
    Copy-Item -LiteralPath $package -Destination $stale -Force
    Check-Install $true 'Multiple matching current packages remain compatible'
    [IO.File]::WriteAllText($infoPath, "SearchPaths`n{`n // Game citadel/addons`n Game citadel`n}")
    Check-Install $false 'A package on a disabled search path is not accepted'
}
finally {
    $resolved = [IO.Path]::GetFullPath($temporary)
    $localRoot = [IO.Path]::GetFullPath((Join-Path $integration 'local')) + [IO.Path]::DirectorySeparatorChar
    if (!$resolved.StartsWith($localRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid test cleanup path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
