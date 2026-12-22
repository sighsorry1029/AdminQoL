#requires -Version 7.0
param(
    [Parameter(Mandatory = $true)]
    [string]$PluginDll,
    [Parameter(Mandatory = $true)]
    [string]$GamePath,
    [string]$ManagedDirectory,
    [string]$BaselineDll
)

$ErrorActionPreference = 'Stop'
$PluginDll = (Resolve-Path -LiteralPath $PluginDll).Path
$GamePath = (Resolve-Path -LiteralPath $GamePath).Path
if (-not $ManagedDirectory) { $ManagedDirectory = Join-Path $GamePath 'valheim_Data/Managed' }
$managedDirectory = (Resolve-Path -LiteralPath $ManagedDirectory).Path
$coreDirectory = Join-Path $GamePath 'BepInEx/core'
$cecilPath = Join-Path $coreDirectory 'Mono.Cecil.dll'

Add-Type -Path @(
    (Join-Path $PSScriptRoot 'tests/KnowledgeRegression.cs'),
    (Join-Path $PSScriptRoot 'tests/ItemDuplicationRegression.cs'),
    (Join-Path $PSScriptRoot 'tests/StructureRegression.cs')
) -CompilerOptions '/nullable:enable'
$assertions = [StructureRegression]::Run($PluginDll, $managedDirectory, $coreDirectory)

# These are IL contract checks, not Unity/Harmony execution tests.
[Reflection.Assembly]::LoadFrom($cecilPath) | Out-Null
$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($PluginDll)
try {
    function Get-Method([string]$TypeName, [string]$MethodName) {
        $type = $assembly.MainModule.Types | Where-Object FullName -eq $TypeName
        $method = @($type.Methods | Where-Object Name -eq $MethodName)
        if ($method.Count -ne 1) { throw "Expected one $TypeName.$MethodName" }
        $method[0]
    }
    function Assert-Call([string]$TypeName, [string]$MethodName, [string]$MemberPattern) {
        $method = Get-Method $TypeName $MethodName
        $calls = @($method.Body.Instructions | Where-Object {
            $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -like $MemberPattern
        })
        if ($calls.Count -eq 0) { throw "Missing contract call in ${TypeName}.${MethodName}: $MemberPattern" }
    }
    Assert-Call 'AdminQoL.CustomItemSetManager' 'ApplyYamlSetsToItemSets' '*Dictionary*ItemSetItemModifier*::Remove*'
    Assert-Call 'ConsolePanel.ConsolePanelController' 'OnDestroy' '*::ClearSearchFocusState()'
    Assert-Call 'ConsolePanel.ConsolePanelController' 'RefreshIfNeeded' '*::RebuildCommandModel()'
    Assert-Call 'ConsolePanel.ConsolePanelController' 'RebuildCommandModel' '*::CaptureVisibleCommands(*)'
    Assert-Call 'AdminQoL.CustomItemSetManager' 'ShouldUsePrefabStationLevel' '*::ContainsKnownStation(*)'
    Assert-Call 'AdminQoL.CustomItemSetManager' 'ShouldUsePrefabStationLevel' '*UnityEngine.SceneManagement.Scene::IsValid()'
    Assert-Call 'ConsolePanel.ConsolePanelPointer' 'GetMousePosition' '*ZInput::get_pointerPosition()'
    Assert-Call 'AdminQoL.IgnoreCarryWeightEncumbrancePatch' 'Postfix' '*AdminQoLPlugin::ShouldIgnoreCarryWeight(Player)'
    Assert-Call 'AdminQoL.IgnoreCarryWeightAutoPickupPatch' 'GetAutoPickupCarryLimit' '*Player::GetMaxCarryWeight()'
    Assert-Call 'AdminQoL.IgnoreCarryWeightAutoPickupPatch' 'GetAutoPickupCarryLimit' '*AdminQoLPlugin::ShouldIgnoreCarryWeight(Player)'
    Assert-Call 'AdminQoL.AdminQoLPlugin' 'ShouldIgnoreCarryWeight' '*::IsAdminOnlyFeatureEnabled(*)'
    Assert-Call 'AdminQoL.InventoryItemDuplicator' 'HandleShortcut' '*AdminQoLPlugin::RequestAdminAction(*)'
    Assert-Call 'AdminQoL.InventoryItemDuplicator' 'DuplicateItem' '*AdminQoLPlugin::HasAdminAccess()'
    Assert-Call 'AdminQoL.AdminQoLPlugin' 'RequireAdmin' '*AdminQoLPlugin::RequestAdminAction(*)'
    Assert-Call 'AdminQoL.AdminQoLPlugin' 'SendAdminProbe' '*AdminPermissionRpc::Query(*)'
    Assert-Call 'AdminQoL.AdminQoLPlugin' 'HasServerAdminAccess' '*LocalAdminAccess::IsLocalAdminOrHost()'
    $authority = $assembly.MainModule.Types | Where-Object FullName -eq 'ValheimAdminAccess.ServerAdminAccess'
    $authorization = $authority.Methods | Where-Object { $_.Name -eq 'TryAuthorize' -and $_.Parameters.Count -eq 4 }
    if (!($authorization.Body.Instructions | Where-Object {
        $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -like '*ZNet::IsAdmin(*)'
    })) { throw 'Missing live server admin check.' }
    Assert-Call 'AdminQoL.InventoryItemDuplicator' 'PrepareClone' '*ItemDrop/ItemData::Clone()'
    Assert-Call 'AdminQoL.InventoryItemDuplicator' 'PrepareClone' '*::HasSameItemData(*)'
    Assert-Call 'AdminQoL.InventoryItemDuplicator' 'DuplicateItem' '*Inventory::CanAddItem(ItemDrop/ItemData,System.Int32)'
    Assert-Call 'AdminQoL.InventoryItemDuplicator' 'DuplicateItem' '*::ClassifyInsertion(*)'
    Assert-Call 'AdminQoL.InventoryItemDuplicator' 'DuplicateItem' '*MethodBase::Invoke(System.Object,*)'
    $duplicationType = $assembly.MainModule.Types | Where-Object FullName -eq 'AdminQoL.InventoryItemDuplicator'
    $unexpectedDuplicationCalls = @($duplicationType.Methods.Body.Instructions | Where-Object {
        $_.Operand -is [Mono.Cecil.MethodReference] -and (
            $_.Operand.FullName -like '* Inventory::AddItem(*' -or
            $_.Operand.FullName -like '* ItemDrop::DropItem(*' -or
            $_.Operand.FullName -like '* ZNetView::ClaimOwnership(*' -or
            $_.Operand.FullName -like '* ZRoutedRpc::InvokeRoutedRPC*' -or
            $_.Operand.FullName -like '* UnityEngine.Object::Instantiate*')
    })
    if ($unexpectedDuplicationCalls.Count) {
        throw 'Item duplication must use the fixed-slot reflected call; auto-merge/world-spawn/network paths are not allowed.'
    }

    $gameAssembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $managedDirectory 'assembly_valheim.dll'))
    try {
        $playerType = $gameAssembly.MainModule.Types | Where-Object FullName -eq 'Player'
        $autoPickup = @($playerType.Methods | Where-Object Name -eq 'AutoPickup')
        if ($autoPickup.Count -ne 1) { throw 'Expected one original Player.AutoPickup method.' }
        $carryCalls = @($autoPickup[0].Body.Instructions | Where-Object {
            $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -eq 'System.Single Player::GetMaxCarryWeight()'
        })
        if ($carryCalls.Count -ne 1 -or $carryCalls[0].Previous.OpCode.Code -ne [Mono.Cecil.Cil.Code]::Ldarg_0 -or
            $carryCalls[0].Next.OpCode.Code -notin @([Mono.Cecil.Cil.Code]::Bgt, [Mono.Cecil.Cil.Code]::Bgt_S)) {
            throw 'Original auto-pickup weight comparison changed; review the bounded carry-limit replacement.'
        }
        # Space and ownership/delay checks must remain in the game path surrounding the replacement.
        foreach ($requiredCall in @('Inventory::CanAddItem(', 'ItemDrop::CanPickup(', 'ItemDrop::RequestOwn(', 'Humanoid::Pickup(')) {
            if (-not @($autoPickup[0].Body.Instructions | Where-Object {
                $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName.Contains($requiredCall)
            }).Count) { throw "Missing original auto-pickup safety check: $requiredCall" }
        }
    }
    finally { $gameAssembly.Dispose() }
    $attackPatch = $assembly.MainModule.Types | Where-Object FullName -eq 'AdminQoL.PreventAttackDurabilityLossFromUsePatch'
    $attackNames = @($attackPatch.NestedTypes.Methods.Body.Instructions | Where-Object {
        $_.OpCode.Code -eq [Mono.Cecil.Cil.Code]::Ldstr
    } | ForEach-Object { [string]$_.Operand } | Sort-Object -Unique)
    if (Compare-Object @('DoAreaAttack', 'DoMeleeAttack', 'DoNonAttack', 'ProjectileAttackTriggered') $attackNames) {
        throw 'The attack target factory changed; review its original-method bindings.'
    }

    $obsoleteLayout = $assembly.MainModule.Types.Methods | Where-Object Name -eq 'ConfigureVirtualCommandContent'
    if ($obsoleteLayout) { throw 'Virtual command content must not create and then destroy automatic layout components.' }
    if ($assembly.MainModule.Types | Where-Object Name -in @('StructureRegression', 'KnowledgeRegression', 'ItemDuplicationRegression')) {
        throw 'The regression runner must not be compiled into the game plugin.'
    }

    function Get-HarmonyContract($Module) {
        foreach ($type in $Module.Types) {
            foreach ($owner in @($type) + @($type.Methods)) {
                foreach ($attribute in $owner.CustomAttributes) {
                    if ($attribute.AttributeType.Namespace -ne 'HarmonyLib') { continue }
                    $arguments = @($attribute.ConstructorArguments | ForEach-Object { Format-AttributeValue $_ })
                    '{0}|{1}|{2}' -f $owner.FullName, $attribute.AttributeType.FullName, ($arguments -join ';')
                }
            }
        }
    }
    function Format-AttributeValue($Argument) {
        if ($Argument.Value -is [Array]) {
            return '[' + (($Argument.Value | ForEach-Object { Format-AttributeValue $_ }) -join ',') + ']'
        }
        [string]$Argument.Value
    }

    if ($BaselineDll) {
        $baseline = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path -LiteralPath $BaselineDll).Path)
        try {
            $before = @(Get-HarmonyContract $baseline.MainModule | Sort-Object)
            $after = @(Get-HarmonyContract $assembly.MainModule | Sort-Object)
            $changes = @(Compare-Object $before $after)
            $allowedAdditions = @(
                'AdminQoL.IgnoreCarryWeightAutoPickupPatch|HarmonyLib.HarmonyPatch|Player;AutoPickup;[System.Single]',
                'AdminQoL.IgnoreCarryWeightEncumbrancePatch|HarmonyLib.HarmonyPatch|Player;IsEncumbered;[]',
                'AdminQoL.InventoryItemDuplicationInputPatch|HarmonyLib.HarmonyPatch|InventoryGui;Update;[]'
            )
            $unexpected = @($changes | Where-Object {
                $_.SideIndicator -ne '=>' -or $_.InputObject -notin $allowedAdditions
            })
            if ($unexpected.Count -gt 0) { throw "Unexpected Harmony target/order changes:`n$($unexpected | Out-String)" }
            if ($changes.Count -ne 3) { throw 'Expected only the two carry-weight patches and the item-duplication input patch to be added to AdminQoL 1.1.3.' }
        }
        finally { $baseline.Dispose() }
    }

    [pscustomobject]@{
        Assembly = $assembly.Name.FullName
        GameManagedDirectory = $managedDirectory
        ManagedRegressionAssertions = $assertions
        ILContractChecks = 'Passed'
        BaselineHarmonyTargetsAndPriorities = $(if ($BaselineDll) { 'Preserved; two carry-weight patches and one inventory input patch added' } else { 'Not compared' })
        UnityRuntimeVerification = 'Not performed'
    } | Format-List
}
finally { $assembly.Dispose() }
