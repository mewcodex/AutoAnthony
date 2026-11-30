# Real-engine save/load smoke test

This test-only plugin must run in a disposable game copy with Steam disabled and a custom user-data directory
containing `AutoAnthonyV113Smoke-20261112`. Its initializer refuses other directories. Never install it in the
normal game or use an existing player profile. It creates and overwrites test saves inside that isolated profile.

Build with `dotnet build tests/RunLoadRegression -c Release -p:Sts2GameDir=<game>` after building AutoAnthony.
Install `EngineSmoke.dll` with a test-only manifest (`id=EngineSmoke`, `has_dll=true`, `has_pck=false`).
Disable other automatic test plugins, copy the three production AutoAnthony files into the isolated mod folder,
and launch the isolated game with `--force-steam=off`.

First stage, with `AA_SMOKE_LOAD_ONLY` unset:

- Start each of the six supported characters, generating all seven pools. Regent and Fool also test Ultimate Chaos.
- Upgrade one starter, save through the native SaveManager, return to menu, and execute the native Continue
  action including its loading/fade lifecycle.
- Compare SHA-256 fingerprints of all pool definitions, names, portraits and effects; compare the deck,
  upgrade levels, costs, keywords and formatted descriptions.
- Leave the final Fool save and its expected fingerprints in the isolated profile, then exit after
  `AA_SMOKE_PASS`.

Second stage: start a fresh isolated process with environment variable `AA_SMOKE_LOAD_ONLY=1`. It invokes
native Continue on the saved Fool Ultimate Chaos run, repeats fingerprint checks, returns to menu and exits
after `AA_SMOKE_FRESH_LOAD_PASS`. The second stage can use the normal renderer to exercise actual scene loading.

`AA_SMOKE_FOOL_ONLY=1` restricts the first stage to normal/Ultimate Fool. Saved `ExtraAim` is also fingerprinted.
`AA_SMOKE_EXTERNAL_REGISTRATION=1` runs the shared external package registration regression in the game
initializer, before ModelDb creates the library preview. Check for `AA_SMOKE_EXTERNAL_REGISTRATION_PASS`
in addition to the selected save/load cases.
`AA_SMOKE_CARD_PRESENTATION=1` opens the native card library, checks unseen-card visibility and pooled cost
restoration, and asserts that Surprise Pro never invokes the original hover-tip getter when masking cards.
`AA_SMOKE_NATIVE_PRELOAD=1` removes the AutoAnthony Harmony patches after startup and enters and leaves two
native Fool runs. Its per-run marker distinguishes those control runs from background preload during startup.
`AA_SMOKE_VERIFY_DETACHED_PREPARATION=1` cancels a candidate from its real generation worker while another
candidate is queued. It verifies that neither preparation nor multiplayer snapshot validation changes the active
pool. It then installs the second candidate, exercises starter restoration and confirms that the installed pool
can be reused with random portraits enabled even when replacement art is unavailable.

`AA_SMOKE_HISTORY_ONLY=1` runs the real history scene through compact, legacy, corrupt and absent snapshots. It
checks shared-slot identity, upgrades, enchantments, per-entry Fuel previews, and isolation from live pool and
localization state. `AA_SMOKE_HISTORY_PASS` marks completion. It does not write a history file.

`AA_SMOKE_HISTORY_OPTIMIZATION=1` creates disposable local history fixtures in two isolated profiles. It
exercises profile switching during the scan, yielding across skipped files, sparse compaction, preserving unknown
data and keeping corrupted originals. It checks native loading of the compacted legacy envelope and verifies
that saving a new history does not rewrite mod settings. `AA_SMOKE_HISTORY_OPTIMIZATION_PASS` marks completion.

`AA_SMOKE_BALANCE_CHECKPOINT=1` wins an actual combat, confirms one preview, then clears the next overlay and
returns to the menu. It resumes and confirms the whole batch through the real UI, verifies capture before reward
RNG consumption, and reloads the committed finished room to compare deck, pool and reward options. It also
exercises a partially acknowledged legacy save and native deck insertion/rejection for added and removed cards.
The fixture also compares rework ranking with random portraits on and off, checks retained name mechanics,
and injects a failure after one preview is staged to exercise cleanup. In an active fight it checks that freeform
previews and failed deck/combat creation leave the native registries unchanged, and that successful materialization
registers cards in the requested scope. A legacy balance addition also exercises detached reward filtering.
Injected reward-copy failures cover optional and retired replacements, cleanup of rejected cards, and preservation
of upgrades, enchantments, and the original RNG draw count. A missing profile or unsupported upgrade leaves the
original optional reward available.
`AA_SMOKE_BALANCE_CHECKPOINT_PASS` marks completion.

`AA_SMOKE_SELECTIVE_RESTORE=1` edits a live test save to contain a damaged starter, a duplicate slot, and a bad
pool envelope. It checks exact persisted definitions for all readable cards, verifies that only the affected pool
generates candidates, keeps the original pool seed after gameplay RNG changes, and resumes from the menu without
decoding again. `AA_SMOKE_SELECTIVE_RESTORE_PASS` marks completion. Repeat with both `AA_SMOKE_SELECTIVE_RESTORE=1`
and `AA_SMOKE_SELECTIVE_RESTORE_COLD=1` in a fresh game process to verify the repaired save is reused without any
pool generation. `AA_SMOKE_SELECTIVE_RESTORE_COLD_PASS` marks the second stage.

`AA_SMOKE_MULTIPLAYER_LOAD_SCOPE=1` exercises the native rejoin packet, the saved-run lobby lifecycle, and
host save canonicalization against a different current pool. It checks rollback after an injected native
materialization failure, preserves the original payload cache and the candidate's Surprise knowledge, and
materializes the accepted save with prepared definitions without reopening its compressed payload.
`AA_SMOKE_MULTIPLAYER_LOAD_SCOPE_PASS` marks completion.

The plugin never ships in AutoAnthony. It does not simulate combat completion, arbitrary older saves or a real
multiplayer session. Remove/disable its manifest when testing finishes.
