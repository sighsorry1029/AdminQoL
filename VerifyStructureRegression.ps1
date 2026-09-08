#requires -Version 7.0
param(
    [Parameter(Mandatory = $true)]
    [string]$PluginDll,
    [Parameter(Mandatory = $true)]
    [string]$GamePath,
    [string]$BaselineDll
)

$ErrorActionPreference = 'Stop'
$PluginDll = (Resolve-Path -LiteralPath $PluginDll).Path
$GamePath = (Resolve-Path -LiteralPath $GamePath).Path
$managedDirectory = Join-Path $GamePath 'valheim_Data/Managed'
$coreDirectory = Join-Path $GamePath 'BepInEx/core'
$cecilPath = Join-Path $coreDirectory 'Mono.Cecil.dll'

Add-Type -Path @(
    (Join-Path $PSScriptRoot 'tests/KnowledgeRegression.cs'),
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

    $obsoleteLayout = $assembly.MainModule.Types.Methods | Where-Object Name -eq 'ConfigureVirtualCommandContent'
    if ($obsoleteLayout) { throw 'Virtual command content must not create and then destroy automatic layout components.' }
    if ($assembly.MainModule.Types | Where-Object Name -in @('StructureRegression', 'KnowledgeRegression')) {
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
            $allowedAddition = 'AdminQoL.ItemSetPrefabStationLevelPatch|HarmonyLib.HarmonyPatch|CraftingStation;GetLevel;[System.Boolean]'
            $unexpected = @($changes | Where-Object {
                $_.SideIndicator -ne '=>' -or $_.InputObject -ne $allowedAddition
            })
            if ($unexpected.Count -gt 0) { throw "Unexpected Harmony target/order changes:`n$($unexpected | Out-String)" }
            if ($changes.Count -ne 1) { throw 'Expected only the bounded CraftingStation.GetLevel(bool) patch to be added.' }
        }
        finally { $baseline.Dispose() }
    }

    [pscustomobject]@{
        Assembly = $assembly.Name.FullName
        ManagedRegressionAssertions = $assertions
        ILContractChecks = 'Passed'
        BaselineHarmonyTargetsAndPriorities = $(if ($BaselineDll) { 'Preserved; one scoped station-level patch added' } else { 'Not compared' })
        UnityRuntimeVerification = 'Not performed'
    } | Format-List
}
finally { $assembly.Dispose() }
