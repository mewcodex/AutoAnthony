# Native card reconstruction catalog

[English](#coverage) | [简体中文](#中文说明)

AutoAnthony 0.3.190 embeds the **v0.115.0** reference catalog in both the standalone generator and the game
assembly. A lookup reads metadata only. It never registers a card or changes a run.

## Files

- [native_reference_cards.json](ChaosCardGenerator/Data/native_reference_cards.json) contains native IDs, bilingual
  text, named variables, ordered component occurrences and upgrade actions.
- [native_reference_components.json](ChaosCardGenerator/Data/native_reference_components.json) defines the 514
  parameterized contracts and seven native keywords used by these records.
- [build_native_reference_catalog.py](tools/build_native_reference_catalog.py) regenerates both files from
  matching game sources, localization and the reviewed catalogs. The source dumps are external authoring inputs.
  A normal build uses the committed JSON and needs no game source dump.

Both resources use schema **2**. Their records remain `ReferenceOnly=true` and `GenerationEligible=false`.
The random generator samples a separate catalog of reviewed recipes.

## Coverage

652 non-multiplayer native classes produce 660 records. `MAD_SCIENCE` accounts for eight extra records because
it has nine legal type/rider combinations. Multiplayer-only classes and test mocks are excluded. The 43
multiplayer-only generated slots are part of the runtime registry and do not add native reference records.

| Native pool | Executable recipes | Reference only | Total |
| --- | ---: | ---: | ---: |
| Ironclad | 85 | 0 | 85 |
| Silent | 86 | 0 | 86 |
| Defect | 86 | 0 | 86 |
| Necrobinder | 86 | 0 | 86 |
| Regent | 86 | 0 | 86 |
| Fool | 85 | 0 | 85 |
| Colorless | 53 | 1 | 54 |
| Event | 0 | 40 | 40 |
| Curse | 0 | 18 | 18 |
| Status | 0 | 13 | 13 |
| Quest | 0 | 4 | 4 |
| Token / derivatives | 0 | 16 | 16 |
| Deprecated | 0 | 1 | 1 |
| **Total** | **567** | **93** | **660** |

Use `ExecutionSupport` to decide whether to offer editing. `NativeCardDecompositionApi.TryCreateDefinition`
reconstructs a base definition with exact upgrade actions for each executable recipe. The 93 structured
references include Fasten, DeprecatedCard, Joy and The Shot. Inspect those entries without replacing the
original card. Use the [compiled examples](ApiContractSmoke/IntegrationExamples.cs) for lookup and binding.

`FindByNativeId("MAD_SCIENCE")` returns all nine variants. `Resolve("MAD_SCIENCE")` without bindings returns
`null`. Pass the exact `TemplateBindings` pair, for example `CardType=Attack` and `Rider=Choking`, or use
`AutoAnthonyNativeCardApi.TryResolve` on a live card.

## Reconstruction model

The record supplies the native shell, named variables, bilingual display templates, ordered effects and upgrade
actions. Preserve the original component indices. A `TriggerOwner` of -1 means no parent. Any other value points
to an earlier component. Arguments can come from a literal, a native variable or a reviewed runtime slot.

Harmonic Shield binds both `block` slots at indices 0 and 2 to `Block` with a base of 5 and an upgrade delta of 2.
Only index 2 belongs to the per-melody trigger at index 1. Keep both occurrences and both bindings. Apply one
upgrade to each occurrence, even though they share a native variable.

Eight reviewed cards, including Sculpting Strike, also append a hand selector to the executable operation list.
Bind native arguments using `recipe.Components`. Preserve the entire `definition.Operations` list and its
`CardTargetSlot` associations for execution and serialization. Rendering the extra selector as a separate
effect or asking for a second choice would change the behavior.

`Upgradable` belongs to the random generator contract: it says that AutoAnthony may offer a numeric upgrade for
that slot. It does **not** describe how the native card upgrades. Native upgrades are represented by
`NativeBindings[].UpgradeDelta`; schema version 2 audits that every `ChangeVariable` action on a
generator-backed native card is bound to at least one component argument. `ValueTransform` records cases such as
an “additional hits” argument whose displayed value is the native repeat count minus one.

## 中文说明

东尼算法 0.3.190 的独立生成器和游戏 DLL 都内嵌了 v0.115.0 的非多人原卡目录。652 个原生类对应 660 条记录，
其中《疯狂科学》按 9 组类型与附加效果分别记录。另有 514 个组件契约和 7 个原生关键词。多人专用的 43 个
随机槽位独立登记，不计入这份原卡目录。

全部记录的 `ReferenceOnly` 都为 `true`，`GenerationEligible` 都为 `false`。编辑器应读取 `ExecutionSupport`
判断能否重建。567 条可执行配方能重建基础效果和原版升级，另外 93 条仅供查询，包括勒紧、弃用卡牌、
事件牌、状态牌、诅咒、任务和 16 张衍生物。只查询目录不会替换玩家的原牌。

- 同一原生变量可以绑定多个组件。和声之盾的第 0、2 号组件都绑定 `Block`，升级时各从 5 变为 7。
  只有第 2 号组件归第 1 号旋律触发器所有。`TriggerOwner = -1` 表示没有上级触发器。
- `Upgradable` 说明随机生成器能否提供数值升级。原卡升级要读 `NativeBindings[].UpgradeDelta`、
  `ValueTransform` 和 `Upgrade.Actions`，包括增量为 0 的绑定。
- 包括雕琢打击在内的 8 张牌会在执行列表末尾附加选牌操作。按 `recipe.Components` 的原索引建立绑定，
  执行与存档时保留全部 `definition.Operations` 和 `CardTargetSlot`。不要额外渲染或再选一次牌。

可直接查看[可编译示例](ApiContractSmoke/IntegrationExamples.cs)、[115版适配](https://github.com/mewcodex/AutoAnthony/wiki/115版适配)
和[逐卡审计](docs/game-v0.115-native-audit.zh-CN.md)。
