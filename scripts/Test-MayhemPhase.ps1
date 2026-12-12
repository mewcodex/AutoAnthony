$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot '../ChaosMode/ChaosCompositePower.cs') -Raw
function Read-ScheduleSection([string]$First, [string]$Next) {
    $start = $source.IndexOf($First, [StringComparison]::Ordinal)
    if ($start -lt 0) { throw "Schedule entry missing: $First" }
    $end = $source.IndexOf($Next, $start, [StringComparison]::Ordinal)
    if ($end -lt 0) { throw "Schedule boundary missing: $Next" }
    return $source.Substring($start, $end - $start)
}
$types = Read-ScheduleSection '    private enum TurnStartPhase' '    [SavedProperty]'
$planner = Read-ScheduleSection '    private TurnStartSchedule GetTurnStartSchedule()' '#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS'
$choice = Read-ScheduleSection '    internal static bool TurnStartOperationNeedsChoiceContext(' '    private static string? TriggerKind('
$header = @'
#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
namespace MayhemPhaseTests {
public enum OperationScope { AbilityTrigger, ConditionalTrigger, NonTargeted }
public record GeneratorOperation(string Template, OperationScope Scope, Dictionary<string,int> Parameters);
public static class ChaosOperationExecutor {
 public static bool RequiresCompositePower(GeneratorOperation op) => op.Template=="delayed_listener";
}
public static class CardEffectRules {
 public static bool OperationNeedsChoiceContext(GeneratorOperation op) => false;
}
public class Test {
 private TurnStartSchedule? _turnStartSchedule;
 private GeneratorOperation[] operations = [];
 private IReadOnlyList<GeneratorOperation> EffectivePowerOperations() => operations;
 private bool OwnsOperation(int i) => true;
 private static string TriggerKind(GeneratorOperation op) => op.Template;
 private bool HasTrigger(string kind) => operations.Any(op=>TriggerKind(op)==kind);
 private List<int> FindTriggers(string kind) => Enumerable.Range(0,operations.Length)
    .Where(i=>operations[i].Template==kind).ToList();
 private int LinkedEffectAmount(IReadOnlyList<GeneratorOperation> ops,string id,
     Func<GeneratorOperation,bool> trigger,Func<int,bool> includeEffect) => 0;
'@
$tests = @'
 public static void Run() {
  GeneratorOperation Trigger(string kind="turn_start") => new(kind, OperationScope.AbilityTrigger, new());
  GeneratorOperation Child(string id, int parent, OperationScope scope=OperationScope.NonTargeted)
      => new(id, scope, new(){{"triggerIndex",parent}});
  var test = new Test { operations = [
      Trigger(), Child("gain_focus",0),
      Trigger(), Child("CL:PlayTopDrawCard",2), Child("gain_block",2),
      Trigger(), Child("condition",5,OperationScope.ConditionalTrigger), Child("CL:PlayTopDrawCard",6),
      Trigger(), Child("N:Exhaust",8),
      Trigger(), Child("delayed_listener",10,OperationScope.ConditionalTrigger), Child("CL:PlayTopDrawCard",11),
      Trigger("next_turn_start"), Child("N:Discard",13),
      Trigger("next_turns_start"), Child("gain_block",15)
  ] };
  var plan = test.GetTurnStartSchedule();
  if(!plan.SideStart.SequenceEqual(new[]{0,10}) || !plan.PlayerSetup.SequenceEqual(new[]{8})
     || !plan.AutoPrePlay.SequenceEqual(new[]{2,5})) throw new Exception("Wrong turn-start phase or duplicate trigger");
  if(!plan.NextTurnNeedsChoice || plan.RepeatedNextTurnNeedsChoice) throw new Exception("Wrong delayed choice context");
  if(!ReferenceEquals(plan,test.GetTurnStartSchedule())) throw new Exception("Schedule was not reused");
 }
}}
'@
Add-Type -TypeDefinition ($header + $types + $planner + $choice + $tests)
[MayhemPhaseTests.Test]::Run()
Write-Output 'Mayhem phase schedule passed: independent effects, nested choices, autoplay, delayed listeners and caching.'
