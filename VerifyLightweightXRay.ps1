param(
    [Parameter(Mandatory = $true)]
    [string]$PluginDll,

    [Parameter(Mandatory = $true)]
    [string]$MonoCecilDll
)

$ErrorActionPreference = 'Stop'

$PluginDll = (Resolve-Path -LiteralPath $PluginDll).Path
$MonoCecilDll = (Resolve-Path -LiteralPath $MonoCecilDll).Path

[Reflection.Assembly]::Load([IO.File]::ReadAllBytes($MonoCecilDll)) | Out-Null
$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($PluginDll)

function Get-AllTypes([Mono.Cecil.TypeDefinition]$Type) {
    $Type
    foreach ($nested in $Type.NestedTypes) {
        Get-AllTypes $nested
    }
}

$types = foreach ($topLevel in $assembly.MainModule.Types) {
    Get-AllTypes $topLevel
}

$references = @()
$stringLiterals = @()
foreach ($type in $types) {
    foreach ($method in $type.Methods) {
        if (-not $method.HasBody) {
            continue
        }

        foreach ($instruction in $method.Body.Instructions) {
            if ($instruction.Operand -is [Mono.Cecil.MemberReference]) {
                $references += [pscustomobject]@{
                    Type = $type
                    Method = $method
                    Member = $instruction.Operand.FullName
                }
            }

            if ($instruction.OpCode.Code -eq [Mono.Cecil.Cil.Code]::Ldstr) {
                $stringLiterals += [string]$instruction.Operand
            }
        }
    }
}

$forbiddenWorldPatterns = @(
    ' ZDO::Set',
    ' ZNetView::ClaimOwnership(',
    ' ZDOMan::CreateNewZDO(',
    ' ZDOMan::DestroyZDO(',
    ' ZDOExtraData::',
    ' ZRoutedRpc::Register(',
    ' ZRoutedRpc::InvokeRoutedRPC(',
    ' ZRpc::Register('
)

$violations = @()
foreach ($pattern in $forbiddenWorldPatterns) {
    $violations += @($references | Where-Object { $_.Member -like "*$pattern*" })
}

if ($violations.Count -gt 0) {
    $members = $violations.Member | Sort-Object -Unique | Out-String
    throw "Forbidden world/network operation(s) found:`n$members"
}

$forbiddenKeys = @('xray_created', 'creatorName', 'steamID', 'steamName')
$keyViolations = @($stringLiterals | Where-Object { $forbiddenKeys -contains $_ } | Sort-Object -Unique)
if ($keyViolations.Count -gt 0) {
    throw "Forbidden legacy XRay key(s) found: $($keyViolations -join ', ')"
}

$assemblyReferences = @($assembly.MainModule.AssemblyReferences.Name)
if ($assemblyReferences -contains 'ServerSync') {
    throw 'Unexpected assembly reference found: ServerSync'
}

$xrayReferences = @($references | Where-Object {
    $_.Type.Namespace -eq 'AdminQoL.LightweightXRay'
})
$forbiddenXRayPatterns = @(
    ' ZNet::Unban(',
    ' ZNetView::GetPrefabName(',
    ' ZRpc::',
    ' ZRoutedRpc::',
    ' ZDOMan::',
    ' HarmonyLib.',
    ' UnityEngine.GameObject::AddComponent',
    ' UnityEngine.AssetBundle::GetAllLoadedAssetBundles(',
    ' UnityEngine.Resources::FindObjectsOfTypeAll(',
    ' UnityEngine.Object::FindObjectsOfType('
)

$xrayViolations = @()
foreach ($pattern in $forbiddenXRayPatterns) {
    $xrayViolations += @($xrayReferences | Where-Object { $_.Member -like "*$pattern*" })
}

if ($xrayViolations.Count -gt 0) {
    $members = $xrayViolations.Member | Sort-Object -Unique | Out-String
    throw "Lightweight XRay must not call RPC, Harmony, mutation, component-add, or world-scan APIs:`n$members"
}

$adminProbeCalls = @($references | Where-Object { $_.Member -like '* ZNet::Unban(*' })
if ($adminProbeCalls.Count -gt 1) {
    throw "Expected no more than the existing AdminQoL admin probe call to ZNet.Unban; found $($adminProbeCalls.Count)."
}

[pscustomobject]@{
    Assembly = $assembly.Name.FullName
    ForbiddenWorldOperationsFound = 0
    ForbiddenLegacyKeyLiteralsFound = 0
    LegacyCreatorNameReadReferences = @($references | Where-Object { $_.Member -like '* ZDOVars::s_creatorName' }).Count
    LightweightXRayRestrictedCallsFound = 0
    AdminProbeUnbanCalls = $adminProbeCalls.Count
    HarmonyReferenceAllowed = ($assemblyReferences -contains '0Harmony')
    ServerSyncReference = $false
    Sha256 = (Get-FileHash -LiteralPath $PluginDll -Algorithm SHA256).Hash
} | Format-List
