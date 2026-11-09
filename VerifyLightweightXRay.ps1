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

$creatorLookupTypeName = 'AdminQoL.LightweightXRay.ZoneSaviorCreatorLookup'
$lookupType = $types | Where-Object FullName -eq $creatorLookupTypeName
$protocolVersion = $lookupType.Fields | Where-Object Name -eq 'ProtocolVersion'
if ($protocolVersion.Constant -ne 2) {
    throw 'Creator-name lookup must require protocol 2 with directly observed character names.'
}
$legacyCreatorReads = @($references | Where-Object { $_.Member -like '* ZDOVars::s_creatorName' })
if ($legacyCreatorReads.Count -ne 0) {
    throw 'Unverified legacy creatorName values must not be used as character names.'
}
if (@($stringLiterals | Where-Object { $_ -in @('Require Server Admin', 'Require Admin') }).Count) {
    throw 'The obsolete admin bypass config switches must not be bound.'
}
if (@($references | Where-Object { $_.Member -like '* ZNet::LocalPlayerIsAdminOrHost(*' }).Count) {
    throw 'Admin access must not use the stale client admin-list shortcut.'
}
$inspector = $types | Where-Object FullName -eq 'AdminQoL.LightweightXRay.TargetInspector'
$creatorResolver = $inspector.Methods | Where-Object Name -eq 'ResolveCreator'
if ($creatorResolver.Parameters.Count -ne 1 -or $creatorResolver.Parameters[0].ParameterType.FullName -ne 'System.Int64' -or
    @($creatorResolver.Body.Instructions | Where-Object {
        $_.Operand -is [Mono.Cecil.MethodReference] -and
        ($_.Operand.FullName -like '*Int64::ToString*' -or $_.Operand.FullName -like '*PlatformUserID*')
    }).Count) {
    throw 'Creator display must not format a numeric ID or look up a platform account name.'
}
$allowedCreatorLookupRpcMembers = @(
    'System.Void ZRoutedRpc::Register<ZPackage>(System.String,System.Action`2<System.Int64,!!0>)',
    'System.Void ZRoutedRpc::InvokeRoutedRPC(System.String,System.Object[])'
)
$allowedCreatorLookupRoutedRpcMembers = @(
    'ZRoutedRpc ZRoutedRpc::get_instance()',
    $allowedCreatorLookupRpcMembers[0],
    $allowedCreatorLookupRpcMembers[1]
)
$routedRpcCalls = @($references | Where-Object {
    $_.Member -like '* ZRoutedRpc::Register*' -or
    $_.Member -like '* ZRoutedRpc::InvokeRoutedRPC*'
})
$unexpectedRoutedRpcCalls = @($routedRpcCalls | Where-Object {
    $_.Type.FullName -ne $creatorLookupTypeName -or
    $allowedCreatorLookupRpcMembers -notcontains $_.Member
})
if ($unexpectedRoutedRpcCalls.Count -gt 0) {
    $members = $unexpectedRoutedRpcCalls | ForEach-Object { "$($_.Type.FullName): $($_.Member)" } | Sort-Object -Unique | Out-String
    throw "Only the bounded ZoneSavior creator-name lookup may register or invoke routed RPCs:`n$members"
}

$creatorLookupRpcCalls = @($routedRpcCalls | Where-Object { $_.Type.FullName -eq $creatorLookupTypeName })
$creatorLookupRegisterCalls = @($creatorLookupRpcCalls | Where-Object { $_.Member -eq $allowedCreatorLookupRpcMembers[0] })
$creatorLookupInvokeCalls = @($creatorLookupRpcCalls | Where-Object { $_.Member -eq $allowedCreatorLookupRpcMembers[1] })
if ($creatorLookupRegisterCalls.Count -ne 1 -or $creatorLookupInvokeCalls.Count -ne 1) {
    throw "Expected exactly one response registration and one request invocation for creator-name lookup; found $($creatorLookupRegisterCalls.Count) registration(s) and $($creatorLookupInvokeCalls.Count) invocation(s)."
}

$xrayRoutedRpcReferences = @($references | Where-Object {
    $_.Type.Namespace -eq 'AdminQoL.LightweightXRay' -and $_.Member -like '* ZRoutedRpc::*'
})
$unexpectedXrayRoutedRpcReferences = @($xrayRoutedRpcReferences | Where-Object {
    $_.Type.FullName -ne $creatorLookupTypeName -or
    $allowedCreatorLookupRoutedRpcMembers -notcontains $_.Member
})
if ($unexpectedXrayRoutedRpcReferences.Count -gt 0) {
    $members = $unexpectedXrayRoutedRpcReferences | ForEach-Object { "$($_.Type.FullName): $($_.Member)" } | Sort-Object -Unique | Out-String
    throw "Lightweight XRay may only use the exact bounded creator-name lookup ZRoutedRpc members:`n$members"
}

foreach ($expectedMember in $allowedCreatorLookupRoutedRpcMembers) {
    $expectedCount = @($xrayRoutedRpcReferences | Where-Object { $_.Member -eq $expectedMember }).Count
    if ($expectedCount -ne 1) {
        throw "Expected creator-name lookup routed RPC member exactly once: $expectedMember; found $expectedCount."
    }
}

if ($xrayRoutedRpcReferences.Count -ne $allowedCreatorLookupRoutedRpcMembers.Count) {
    throw "Expected exactly $($allowedCreatorLookupRoutedRpcMembers.Count) Lightweight XRay ZRoutedRpc references; found $($xrayRoutedRpcReferences.Count)."
}

$privateServerPeerHelperCalls = @($references | Where-Object { $_.Member -like '* ZRoutedRpc::GetServerPeerID(*' })
if ($privateServerPeerHelperCalls.Count -gt 0) {
    throw 'Creator-name lookup must use public server-routing APIs, not private ZRoutedRpc.GetServerPeerID.'
}

$xrayZdoManCalls = @($references | Where-Object {
    $_.Type.Namespace -eq 'AdminQoL.LightweightXRay' -and $_.Member -like '* ZDOMan::*'
})
$unexpectedXrayZdoManCalls = @($xrayZdoManCalls | Where-Object {
    $_.Type.FullName -ne $creatorLookupTypeName -or
    $_.Member -ne 'System.Int64 ZDOMan::GetSessionID()'
})
if ($unexpectedXrayZdoManCalls.Count -gt 0 -or $xrayZdoManCalls.Count -ne 1) {
    $members = $xrayZdoManCalls | ForEach-Object { "$($_.Type.FullName): $($_.Member)" } | Sort-Object -Unique | Out-String
    throw "Lightweight XRay may only read the local host's ZDO session id for creator lookup routing:`n$members"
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

$zoneSaviorReferences = @($assemblyReferences | Where-Object { $_ -like '*ZoneSavior*' })
if ($zoneSaviorReferences.Count -gt 0) {
    throw "Creator-name lookup must remain a soft integration; unexpected ZoneSavior assembly reference(s): $($zoneSaviorReferences -join ', ')"
}

$bepInDependencyAttributes = @($types | ForEach-Object { $_.CustomAttributes } | Where-Object {
    $_.AttributeType.FullName -eq 'BepInEx.BepInDependency'
})
if ($bepInDependencyAttributes.Count -gt 0) {
    throw 'Creator-name lookup must remain optional; unexpected BepInDependency attribute found.'
}

$xrayReferences = @($references | Where-Object {
    $_.Type.Namespace -eq 'AdminQoL.LightweightXRay'
})
$forbiddenXRayPatterns = @(
    ' ZNet::Unban(',
    ' ZNetView::GetPrefabName(',
    ' ZRpc::',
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
    throw "Lightweight XRay must not call direct ZRpc, Harmony, mutation, component-add, or world-scan APIs:`n$members"
}

$adminProbeCalls = @($references | Where-Object { $_.Member -like '* ZNet::Unban(*' })
if ($adminProbeCalls.Count -gt 1) {
    throw "Expected no more than the existing AdminQoL admin probe call to ZNet.Unban; found $($adminProbeCalls.Count)."
}

[pscustomobject]@{
    Assembly = $assembly.Name.FullName
    ForbiddenWorldOperationsFound = 0
    ForbiddenLegacyKeyLiteralsFound = 0
    LegacyCreatorNameReadReferences = $legacyCreatorReads.Count
    CreatorLookupProtocolVersion = $protocolVersion.Constant
    AllowedCreatorLookupRpcCalls = $creatorLookupRpcCalls.Count
    AllowedCreatorLookupSessionIdCalls = $xrayZdoManCalls.Count
    LightweightXRayRestrictedCallsFound = 0
    AdminProbeUnbanCalls = $adminProbeCalls.Count
    HarmonyReferenceAllowed = ($assemblyReferences -contains '0Harmony')
    ServerSyncReference = $false
    ZoneSaviorAssemblyReference = $false
    BepInDependencyAttributes = 0
    Sha256 = (Get-FileHash -LiteralPath $PluginDll -Algorithm SHA256).Hash
} | Format-List
