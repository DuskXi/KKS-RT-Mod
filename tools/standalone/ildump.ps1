# Read-only look into a managed assembly's IL (the game's Assembly-CSharp, a plugin) with Mono.Cecil - the standalone renderer's
# survey tool (docs/standalone). Nothing is decompiled to source and nothing is written beside the assembly: Mono.Cecil.dll is
# copied from the test copy's BepInEx\core to the temp folder and loaded from there, and the assembly is read into memory (no handle
# kept on the game's file).
#
#   ildump.ps1 -Mode types   -Filter '^Manager\.'                       types whose full name matches (base type, counts)
#   ildump.ps1 -Mode methods -Type ChaControl -Filter '^Load'           a type's methods (signature, IL size)
#   ildump.ps1 -Mode fields  -Type BaseMap                              a type's fields
#   ildump.ps1 -Mode calls   -Type BaseMap -Method ChangeAsync          what the matching methods call, in order (their coroutine /
#                                                                       async state machines' MoveNext too), strings they load;
#                                                                       -Filter keeps only callees matching it
#   ildump.ps1 -Mode strings -Filter '^map/'                            every string literal matching, with the method holding it
#   ildump.ps1 -Mode callers -Filter 'UnloadUnusedAssets'               every method that calls a method matching (Type::Name)
#   ildump.ps1 -Mode refs    -Filter '^UnityEngine\.(Camera|Rendering)' member references of the assembly matching (what API it uses)
#   ildump.ps1 -Mode il      -Type FreeHScene -Method '^<Start>b__116_28$'  every instruction of the matching methods
#   -Assembly <path>   default: the main game's Assembly-CSharp.dll in <test copy>
param(
    [string]$Assembly = '',
    [ValidateSet('types', 'methods', 'fields', 'calls', 'strings', 'callers', 'refs', 'il')][string]$Mode = 'types',
    [string]$Type = '',
    [string]$Method = '.',
    [string]$Filter = '',
    [string]$Cecil = ''
)
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $Assembly) { Assert-KksTestCopy $KksTestCopy; $Assembly = "$KksTestCopy\KoikatsuSunshine_Data\Managed\Assembly-CSharp.dll" }
if (-not $Cecil) { Assert-KksTestCopy $KksTestCopy; $Cecil = "$KksTestCopy\BepInEx\core\Mono.Cecil.dll" }
$local = Join-Path $env:TEMP 'kksr_ildump'
if (-not (Test-Path $local)) { New-Item -ItemType Directory -Force $local | Out-Null }
$cecilLocal = Join-Path $local 'Mono.Cecil.dll'
if (-not (Test-Path $cecilLocal)) { Copy-Item $Cecil $cecilLocal }
Add-Type -Path $cecilLocal
$bytes = [System.IO.File]::ReadAllBytes($Assembly)
$ms = New-Object System.IO.MemoryStream(, $bytes)
$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($ms)
function AllTypes($types) { foreach ($t in $types) { $t; if ($t.HasNestedTypes) { AllTypes $t.NestedTypes } } }
$all = AllTypes $asm.MainModule.Types
function Callee($i) {
    $r = $i.Operand
    if ($r -is [Mono.Cecil.MemberReference] -and $r.DeclaringType) { return $r.DeclaringType.FullName + '::' + $r.Name }
    return $null
}
switch ($Mode) {
    'types' {
        $all | Where-Object { $_.FullName -match $Filter } | ForEach-Object { '{0}  : {1}  methods={2} fields={3}' -f $_.FullName, $_.BaseType, $_.Methods.Count, $_.Fields.Count }
    }
    'methods' {
        $all | Where-Object { $_.FullName -eq $Type } | ForEach-Object { $_.Methods } | Where-Object { $_.Name -match $Filter } | ForEach-Object {
            $il = 0; if ($_.HasBody) { $il = $_.Body.Instructions.Count }
            '{0} {1}({2})  il={3}' -f $_.ReturnType.Name, $_.Name, (($_.Parameters | ForEach-Object { $_.ParameterType.Name + ' ' + $_.Name }) -join ', '), $il
        }
    }
    'fields' {
        $all | Where-Object { $_.FullName -eq $Type } | ForEach-Object { $_.Fields } | Where-Object { $_.Name -match $Filter } | ForEach-Object { '{0} {1}' -f $_.FieldType.Name, $_.Name }
    }
    'calls' {
        $targets = $all | Where-Object { $_.FullName -eq $Type -or $_.FullName -like ($Type + '/*') }
        foreach ($t in $targets) {
            foreach ($m in $t.Methods) {
                if (-not $m.HasBody) { continue }
                if ($t.FullName -eq $Type) { if ($m.Name -notmatch $Method) { continue } }
                elseif ($t.Name -notmatch $Method -and $m.Name -notmatch $Method) { continue }
                '== {0}::{1} (il={2})' -f $t.FullName, $m.Name, $m.Body.Instructions.Count
                $seen = @{}
                foreach ($i in $m.Body.Instructions) {
                    $op = $i.OpCode.Name
                    if ($op -eq 'call' -or $op -eq 'callvirt' -or $op -eq 'newobj' -or $op -eq 'ldftn') {
                        $name = Callee $i
                        if (-not $name) { continue }
                        if ($Filter -and $name -notmatch $Filter) { continue }
                        if (-not $seen.ContainsKey($name)) { $seen[$name] = 1; '   ' + $name }
                    }
                    elseif ($op -eq 'ldstr' -and -not $Filter) {
                        $s = '"' + $i.Operand + '"'
                        if (-not $seen.ContainsKey($s)) { $seen[$s] = 1; '   ' + $s }
                    }
                }
            }
        }
    }
    'strings' {
        foreach ($t in $all) { foreach ($m in $t.Methods) { if ($m.HasBody) { foreach ($i in $m.Body.Instructions) {
                        if ($i.OpCode.Name -eq 'ldstr' -and $i.Operand -match $Filter) { '{0}::{1}  "{2}"' -f $t.FullName, $m.Name, $i.Operand }
                    } } } }
    }
    'callers' {
        foreach ($t in $all) { foreach ($m in $t.Methods) { if ($m.HasBody) {
                    $hit = @{}
                    foreach ($i in $m.Body.Instructions) {
                        $op = $i.OpCode.Name
                        if ($op -eq 'call' -or $op -eq 'callvirt' -or $op -eq 'newobj' -or $op -eq 'ldftn') {
                            $name = Callee $i
                            if ($name -and $name -match $Filter) { $hit[$name] = 1 }
                        }
                    }
                    if ($hit.Count) { '{0}::{1}  -> {2}' -f $t.FullName, $m.Name, (($hit.Keys | Sort-Object) -join ', ') }
                } } }
    }
    'il' {
        $targets = $all | Where-Object { $_.FullName -eq $Type }
        foreach ($t in $targets) {
            foreach ($m in $t.Methods) {
                if (-not $m.HasBody -or $m.Name -notmatch $Method) { continue }
                '== {0}::{1} (il={2})' -f $t.FullName, $m.Name, $m.Body.Instructions.Count
                foreach ($i in $m.Body.Instructions) {
                    $op = $i.Operand
                    $text = if ($op -is [Mono.Cecil.MemberReference]) { $op.DeclaringType.FullName + '::' + $op.Name }
                            elseif ($op -is [Mono.Cecil.Cil.Instruction]) { 'IL_{0:x4}' -f $op.Offset }
                            elseif ($op -is [Mono.Cecil.TypeReference]) { $op.FullName }
                            else { "$op" }
                    '  IL_{0:x4} {1} {2}' -f $i.Offset, $i.OpCode.Name, $text
                }
            }
        }
    }
    'refs' {
        $asm.MainModule.GetMemberReferences() | ForEach-Object { if ($_.DeclaringType) { $_.DeclaringType.FullName + '::' + $_.Name } } |
            Where-Object { $_ -match $Filter } | Sort-Object -Unique
    }
}
