# The machine's own paths for the PowerShell scripts (dot-source it): the same keys and order as tools\kks_paths.py.
#   1. environment KKS_TEST_COPY, KKS_STATE_ROOT, KKS_USER_GAME, KKS_NOTES_ROOT, KKS_UNITY, KKS_GAME_ROOTS, KKS_VS (lists: ;)
#   2. <checkout>\local.paths.json   3. testCopy only: <checkout>\local.game.txt   4. %USERPROFILE%\.kksrt\paths.json
# Sets $KksTestCopy, $KksStateRoot, $KksUserGame, $KksUserGames, $KksNotesRoot, $KksUnity, $KksGameRoots, $KksVs and the
# functions Get-KksPath, Get-KksList, Test-KksUserGame, Assert-KksTestCopy, Assert-KksGameRoot, Expand-KksJobLine.
# The keys are explained in local.paths.example.json and in docs\open (the page on the machine's paths).
$script:KksCheckout = Split-Path $PSScriptRoot
function Read-KksPathFile([string]$path) {
    if (Test-Path -LiteralPath $path) { try { return ([IO.File]::ReadAllText($path, [Text.Encoding]::UTF8) | ConvertFrom-Json) } catch { } }
    return $null
}
$script:KksLocal = Read-KksPathFile (Join-Path $script:KksCheckout 'local.paths.json')
$script:KksMachine = Read-KksPathFile (Join-Path $env:USERPROFILE '.kksrt\paths.json')
$script:KksEnvNames = @{ testCopy = 'KKS_TEST_COPY'; stateRoot = 'KKS_STATE_ROOT'; userGame = 'KKS_USER_GAME'; notesRoot = 'KKS_NOTES_ROOT'; unity = 'KKS_UNITY'; gameRoots = 'KKS_GAME_ROOTS'; vs = 'KKS_VS' }
function Get-KksList([string]$key) {
    # every value of one key, each without a trailing separator
    $v = @()
    $envName = $script:KksEnvNames[$key]
    $fromEnv = if ($envName) { [Environment]::GetEnvironmentVariable($envName) } else { $null }
    if ($fromEnv) { $v = @($fromEnv -split ';') }
    if ($v.Count -eq 0 -and $script:KksLocal -and $script:KksLocal.$key) { $v = @($script:KksLocal.$key) }
    if ($v.Count -eq 0 -and $key -eq 'testCopy') {
        $old = Join-Path $script:KksCheckout 'local.game.txt'
        if (Test-Path -LiteralPath $old) { $v = @((Get-Content -LiteralPath $old -TotalCount 1).Trim()) }
    }
    if ($v.Count -eq 0 -and $script:KksMachine -and $script:KksMachine.$key) { $v = @($script:KksMachine.$key) }
    return @($v | Where-Object { $_ } | ForEach-Object { $s = [string]$_; while ($s.Length -gt 2 -and ($s.EndsWith('\') -or $s.EndsWith('/'))) { $s = $s.Substring(0, $s.Length - 1) }; $s })
}
function Get-KksPath([string]$key, [string]$default = '') {
    $v = @(Get-KksList $key)
    if ($v.Count -gt 0) { return $v[0] }
    return $default
}
$KksTestCopy = Get-KksPath 'testCopy'
$KksStateRoot = Get-KksPath 'stateRoot' (Join-Path $script:KksCheckout '.kks_state')
$env:KKS_STATE_ROOT = $KksStateRoot  # the games and scripts started from here see the same shared state
$KksUserGames = @(Get-KksList 'userGame')
$KksUserGame = if ($KksUserGames.Count -gt 0) { $KksUserGames[0] } else { '' }
$KksNotesRoot = Get-KksPath 'notesRoot' (Join-Path (Split-Path $script:KksCheckout) 'kp')
$KksUnity = Get-KksPath 'unity' (Join-Path $env:ProgramFiles 'Unity 2019.4.9f1\Editor\Unity.exe')
$KksGameRoots = @(Get-KksList 'gameRoots')
# Visual Studio: the vs key, else what vswhere reports, else the usual place of 2022 Community
$KksVs = Get-KksPath 'vs'
if (-not $KksVs) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) { try { $KksVs = @(& $vswhere -latest -property installationPath)[0] } catch { } }
    if (-not $KksVs) { $KksVs = Join-Path $env:ProgramFiles 'Microsoft Visual Studio\2022\Community' }
    $KksVs = ([string]$KksVs).TrimEnd('\')
}
function Test-KksUserGame([string]$path) {
    # whether $path is the user's own game folder (any of its names in userGame): never a target of a build or a run
    if (-not $path) { return $false }
    $a = [IO.Path]::GetFullPath($path).TrimEnd('\')
    foreach ($u in $KksUserGames) { if ($a -ieq [IO.Path]::GetFullPath($u).TrimEnd('\')) { return $true } }
    return $false
}
function Assert-KksTestCopy([string]$game) {
    if (-not $game) { throw 'no test copy of the game is configured: pass -Game, set KKS_TEST_COPY, or testCopy in local.paths.json (see local.paths.example.json)' }
}
function Assert-KksGameRoot([string]$game) {
    # gameRoots (optional): the only folders a game copy may live under on this machine; anything else stops here
    if ($KksGameRoots.Count -eq 0) { return }
    $a = [IO.Path]::GetFullPath($game)
    foreach ($r in $KksGameRoots) { if ($a -like "$r*") { return } }
    throw "$game is outside gameRoots ($($KksGameRoots -join ', ')): game copies live only there on this machine"
}
function Expand-KksJobLine([string]$line) {
    # the job files' placeholders: %CARDS% = the test copy's UserData\chara\female, %GAME% = the test copy,
    # %USERCARDS% / %USERGAME% = the same of the user's own game (read only)
    if ($line.IndexOf('%') -lt 0) { return $line }
    $line = $line.Replace('%CARDS%', "$KksTestCopy\UserData\chara\female").Replace('%GAME%', $KksTestCopy)
    return $line.Replace('%USERCARDS%', "$KksUserGame\UserData\chara\female").Replace('%USERGAME%', $KksUserGame)
}
