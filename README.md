# Auto-Anthonyology

[English](README.md) | [简体中文](README.zh-CN.md)

![Auto-Anthonyology header](ChaosMode/assets/mod_image.png)

Auto-Anthonyology is a Slay the Spire 2 card-pool randomizer inspired by The Binding of Isaac's DELETE THIS challenge.
At the start of a run, it decomposes native card designs into reusable unit operations and assembles a new card pool
with deterministic names, art, upgrades, targeting, effects, and runtime behavior.

The mod is in open beta and supports Ironclad, Silent, Defect, Necrobinder, Regent, Fool, and the two Colorless pools on
Slay the Spire 2 `0.115.x`.

**0.3.190** was tested on STS2 **v0.115.0**. For the current build, use the
[Steam Workshop public-beta branch](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028)
or [build from source](#build). Check the target game version before using an
[older GitHub release](https://github.com/mewcodex/AutoAnthony/releases).

Mod authors can start with the [v115 migration guide](https://github.com/mewcodex/AutoAnthony/wiki/v115-Migration)
and [API changelog](https://github.com/mewcodex/AutoAnthony/wiki/API-Changelog).

## Highlights

- Preserves the 606 ordinary slots and adds 43 multiplayer-only slots across the six characters and Colorless.
  Single-player rewards exclude multiplayer-only cards.
- Stores complete structured card definitions in run snapshots for stable save/load and multiplayer behavior.
- Offers Ultimate Chaos, balanced/aggressive values, numeric randomization, independent generated/original card-pool
  inclusion, starting-card replacement, random card art, and three Surprise display modes.
- With the Card Tinkering add-on installed, the Edit Anytime setting opens its workbench from the deck screen outside
  combat, including post-combat reward screens.
- Keeps generated operations independent from localized prose through versioned `OperationRuntimeSpec` records.
- Provides Component API v3 for external character mods to register catalogs, occurrence/value/keyword policies,
  semantic flags, stable localization IDs, runtime handlers, hover tips, and generated-card slots.
- Provides 660 read-only v115 native-card decomposition records. Companion editors can materialize
  567 recipes, including the cards reworked in v115.
- Settings are stored per game account using ModStorage. The previous settings file is imported if no ModStorage
  settings exist and stays available for older versions.

## Installation

Subscribe on [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028), or copy a built
`AutoAnthony` folder into the game's `mods` directory. Every multiplayer participant should use compatible versions
of AutoAnthony and any character mods. The host supplies the generation settings and complete generated pools;
clients install those definitions rather than generating a second pool independently.

## Build

Requirements:

- Slay the Spire 2 `0.115.x`
- .NET 10 SDK
- Python 3
- PowerShell 7 or Windows PowerShell 5.1

Set `STS2_GAME_DIR` or pass the game directory explicitly:

```powershell
$env:STS2_GAME_DIR = "C:\path\to\Slay the Spire 2"
.\build.ps1
```

The installable package is written to `ChaosMode/build/AutoAnthony`. The build verifies the structured catalog,
runtime-spec registry, execution-route coverage, localization boundary, and an independently compiled API consumer.

Run `.\deploy.ps1` to build and install the package into the game's `mods/AutoAnthony` directory. Pass
`-UploaderRoot <directory>` to also stage it in `AutoAnthony/content` under that directory.
`-PackagePath <directory>` deploys an existing build. Deployment prepares both destinations before replacing
either package. The Workshop uploader is a separate step.

Run the generator test directly with:

```powershell
dotnet run --project .\ChaosCardGenerator\ChaosCardGenerator.csproj -c Release -- --self-test
```

## Component API

Start with the [Component API Wiki](https://github.com/mewcodex/AutoAnthony/wiki/Component-API-Overview). A compact
in-repository contract is also available in [COMPONENT_API.md](COMPONENT_API.md), and
[`examples/WatcherComponentAdapter.cs.txt`](examples/WatcherComponentAdapter.cs.txt) demonstrates a framework-neutral
external-character adapter.

Card-editor companion mods should also read the
[Card Tinkering and Settings API](https://github.com/mewcodex/AutoAnthony/wiki/Card-Tinkering-and-Settings-API).

The [compiled integration examples](ApiContractSmoke/IntegrationExamples.cs) show how to look up a card's
pool and slot, read every occurrence of a native upgrade variable, and keep execution-only selectors.
See the [native reference catalog](NATIVE_REFERENCE_CATALOG.md) for coverage and field definitions.

The optional **Decompose Original Cards** setting displays supported original cards through the reviewed component
renderer even before they are recombined; their native behavior remains unchanged.

The API uses stable ASCII identifiers and structured runtime metadata. It does not require BaseLib, RitsuLib, or a
particular custom-character framework.

## Repository layout

- `ChaosMode/`: the game mod, runtime interpreter, snapshots, settings, and Harmony integration.
- `ChaosCardGenerator/`: standalone generation, balance, component catalogs, upgrades, and audits.
- `CardTinkering/`: optional card-editor companion source and its Auto-Anthonyology integration.
- `ApiContractSmoke/`: an external-consumer compile test for the public API surface.
- `tests/`: focused generator and runtime regressions, including multiplayer preparation and Star-cost caching.
- `scripts/`: catalog, execution, localization-boundary, and valuation audit entry points.
- `*_unit_operations.md`: reviewed bilingual authoring inputs embedded into the generator.
- `audits/structured_operation_refactor/`: reviewed compatibility fixtures required by the build.
- `tools/pack_godot_pck.py`: minimal Godot 4 PCK packer used by the build.

## Contributing

Please keep gameplay semantics out of localized text. New operations need a structured runtime specification, value
model, execution route, English and Chinese projections, and coverage in the relevant audit. Run the full build and
generator self-test before opening a pull request.

## Credits

Created by Alriph. Repository commits and releases are maintained through the `mewcodex` GitHub account.

## License

[MIT](LICENSE)
