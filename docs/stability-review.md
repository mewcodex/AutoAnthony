# Stability and maintainability review

The review covers the AutoAnthony generator, game runtime, native-card integration, persistence, multiplayer,
presentation, public integration APIs, and the build and verification tools. Existing Card Tinkering work is
maintained separately. Fix proven faults before structural cleanup and use fixed-seed output to detect accidental
gameplay changes.

## 2026-11-30

- The legacy English registry was shared by worker-thread generation and UI rendering. Protect registration and
  lookup with one lock and index numeric fallback phrases by template and schema. Preserve the first registered
  schema source and exact-match precedence. The component regression exercises concurrent writes and reads.
- Parse settings once, keeping case-insensitive legacy aliases, first-in-file precedence and the existing defaults.
  Publish loaded settings only after initialization. Settings and history compaction now share same-directory
  atomic text replacement.
- Use one built-in pool layout in the game, command-line pool probes and the baseline tool. This corrects the
  probes for Silent's twelve starters, Fool's twenty-four Rare slots and the fifty-three Colorless slots.
- Baseline schema 2 reads structured recipes and the production generation path. The schema 1 tool asserted
  equality with an obsolete text-based field key, so intentional distinctions such as 99-turn statuses interrupted
  the capture. The explicit legacy-equivalence command remains available for migration diagnostics.
- Live restore reads all seven saved modes from one decoded snapshot. Defaults for older live saves remain
  independent of menu settings.
- The cold-resume probe exposed a generated hand-selector operation that acquired localization metadata only on
  deserialization. Generation and restore now use the same bilingual templates, so the serialized card contract
  agrees even when its visible text was already identical. The probe records the first differing slot on failure.

Verification includes the Release package, component and headless multiplayer preparation regressions, an exact
comparison of 336 cards from seven pools and two modes against the pre-change build, and a repeatable schema 2
baseline capture. Fixed-seed checks exercise the sampler and rendering, while the real-engine run-load fixture
exercises settings migration, pool installation, saved upgrades and cold resume. In the final v0.114.0 Ultimate
Chaos Fool run, same-process and fresh-process resumes matched both the pool and deck fingerprints. All 606
definitions were restored without regeneration. Headless multiplayer coverage does
not exercise Steam transport.

## Run state and multiplayer preparation

- The worker receives the seed and run options explicitly. Host generation and client validation retain
  detached pool definitions through the lobby handshake. Only run creation publishes them to the game, using
  the roster after native random-character selection. Cancellation releases the worker, overlay and retry timer
  without deactivating the currently installed run. Preparing a new run does not rewrite canonical cards.
- A single installed entry now stores each pool's cards, seed, and options. Its explicit random-art flag works
  with partial or empty replacement catalogs, and new snapshots persist the flag. Old snapshots still infer it
  from saved portraits. Rollback restores localized titles alongside canonical model caches.
- Complete saves read the options and cards from one decoded document. Live selective recovery still uses the
  saved options and prepares replacement definitions before publishing them. The multiplayer client validates a
  complete strict snapshot and installs the already validated definitions instead of parsing and encoding again.
- Verification includes the Release build, the headless transport protocol, starter and relic binding regressions,
  and an engine fixture that cancels real generation while another request is queued, validates the resulting
  payload, binds starters, and reuses a pool with random art enabled. The full engine sweep passed normal
  start/save/resume for all six characters before it found the separate Ultimate Chaos Regent validation issue.
  Regent and Fool both passed the Ultimate Chaos replay after the fix. A real Steam host/client session remains
  outside these tests.

## Build and final card validation

- Build and pack into a separate staging directory, then publish the three artifacts together. Keep the previous
  package through failed audits or packing. Restore it if the final move fails, and retain the backup if Windows
  also prevents the restore. The packer failure fixture compared all three hashes before and after the fault.
- Deployment checks the package manifest against game release metadata, stages the three managed artifacts
  outside each scanned directory, then moves each complete target into place. If the second move fails,
  it restores the previous directories in reverse order. A blocked rollback retains its recovery directory.
  Local extra files and the uploader's workshop metadata are preserved. This is a filesystem deployment
  transaction across the two destinations. It cannot guarantee simultaneous publication across volumes if the
  deployment process is forcibly stopped.
- `scripts/Test-PackageDeployment.ps1` verifies file hashes, missing artifacts, incompatible versions, a
  contended destination, failure during the second publication, and preservation of recovery files if the
  operating system refuses rollback. It passed on Windows PowerShell 5.1 and PowerShell 7. The default
  build-and-deploy command also produced matching hashes in an isolated v0.114.0 game on F: and an
  uploader staging fixture on G:. The game loaded that installed package and completed a combat smoke test.
- The broader engine fixture found an Ultimate Chaos Regent card whose curse discount removed its last Energy while
  leaving a Retain upgrade. Validate each post-assembly curse variant after costs change. Keep the curse and its
  numeric compensation when a legal partial or no-discount shell exists. Legal elimination of the last Star uses
  the standard absent-cost marker. The old Strength/Block threshold audit uses a structured fixture now that its
  native source has been reworked. The final structured fixed-seed baseline still matches byte for byte.

## Historical presentation and nested combat state

- The history screen keeps a snapshot per deck view and binds the historical definition to each card before
  native deserialization applies saved fields, enchantments and upgrades. Navigation no longer installs old
  pools or edits the shared localization table. The view retains its snapshot when hidden for card inspection
  and releases it when the submenu closes. Cards already materialized remain valid after navigation.
- Old history schemas hydrate their original operation specifications at the read boundary. Missing slots and
  unreadable snapshots still use the native placeholder. Fuel descriptions, derivative previews and numeric
  generation-mode tips use the originating history's flags. The same typed generated-card ID index also replaces
  linear scans for card discovery, save compaction and runtime ownership checks.
- Nested Orb commands reserve queue capacity for their own queue and native Orb instance. The async lifetime
  closes on completion or failure. Generated effects preserve reservations after their nested commands, and a
  zero-count channel does not consume an Orb. The fixture exercises two active on-evoke Powers on a full queue
  and checks queue ownership through the same reservation methods used by the native patches.

## Release diagnostics and combat refresh

- The standard Release package omits the startup audit, nested-action watchdog, combat timing patches and the
  three log-only Darv/Orobas and Ancient UI hooks. Pure post-command checks for transforms, generated cards and
  in-combat upgrades compile only in development. Multiplayer keeps the checks that reject bad payloads or retry
  transfers. It no longer compares host/local settings or hashes a legacy payload solely for logging.
- Abandon retains the cleanup after the native history save without installing a log-only prefix. Discovery reset
  uses the shared built-in pool list, covering Fool and preserving native discovery IDs.
- Start a Debug build, or compile with `-p:AutoAnthonyDevelopmentDiagnostics=true`, to enable developer probes.
  Existing `AUTOANTHONY_STARTUP_AUDIT`, `AUTOANTHONY_VERBOSE_RUNTIME` and `AUTOANTHONY_PERF_TRACE` switches still
  select their respective probes on those builds. The normal `ChaosMode/build.ps1` Release package ignores them.
- Only cards with the prior-hit component snapshot damage history at play start. Linked count effects read the
  immediately preceding component by index. Native transforms and pile commands no longer produce an extra result
  list or scan on the default release path solely for reporting.
- Combat-hand refresh skips the card-library ancestor search. Portrait lookups reuse their existing source IDs,
  and edited portrait projections remain cached until the definition or art assignment changes. The matching
  headless probes measured 48 to 0 bytes for a warm source lookup and 112 to 0 for an edited projection, per call.
  The fixed-seed generation digest matched the baseline. These probes measure allocation, not in-game frame rate.
- The same packaged Release passed a real two-hit history test, the full-queue Orb regression, history navigation,
  normal and Ultimate Fool save/resume, and fresh-process resume on the isolated v0.114.0 install. The headless
  multiplayer preparation regression also passed. Diagnostic environment flags emitted no audit or timing logs
  from the standard package during these runs.

## Balance-adjustment checkpoint

- The batch is presented before reward generation. Closing the overlay interrupts the batch, so an unfinished
  confirmation can reopen from the original combat-end checkpoint with its original seed, deck and pool.
- On confirmation, apply the deck and pool mutations, record the 8-Gold reward count, and save the finished room
  before vanilla rolls rewards. The reward hook inserts the fixed gold amounts after native generation, preserving
  the RNG sequence on resume. The native save policy writes singleplayer and host checkpoints.
- Older saves with a recorded partial player acknowledgement keep their existing cards and discard the pending
  batch. The previous format did not store the exact unapplied plans or gold count. Pool additions are decoded
  once per payload, and a malformed or duplicate entry does not erase valid neighbors.
- The modifier, planning, overlay, and native reward insertion are separate units. Native deck insertion must
  succeed before a pool addition is published. A refused placeholder leaves the source card and pool entry live.
- The isolated engine confirmed a four-item batch, interrupted it after one preview, then resumed it from the
  real finished-combat save. The committed reload reproduced the deck, pool and reward options. The same
  fixture covers duplicate gold insertion, legacy partial acknowledgement, and corrupt addition entries.
- Rework weights use stable native portrait sources. Local portrait variants and external editor identity
  providers are kept out of gameplay selection. Reworks preserve name-derived Melody tags and choose only
  candidates compatible with the retained name's Strike, Hang, Shoot and Form rules.
- A failed planning pass releases any preview cards it already registered. The native reward synchronizer
  buffers early remote selections until the corresponding rewards exist locally, so local preview pacing
  does not require an additional multiplayer wait.
- Reward replacements are staged until the candidate can carry the original upgrade and enchantment.
  A failed optional addition keeps the original reward and releases the rejected candidate. A retired-card
  replacement tries other compatible cards after the normal initial roll, without drawing again from the
  reward RNG. Invalid optional profiles are skipped during reward filtering.

## History maintenance and profile isolation

- A completed optimization keeps its existing settings marker. Ordinary game history saves no longer enumerate
  the history directory, hash its timestamps, or re-save settings to update that marker.
- Manual optimization stays bound to the selected profile's local directory and stops before starting another
  rewrite when the profile changes. It reads files asynchronously and yields after every four scanned entries,
  including skipped files. If the source changes while it is being read, the comparison protects the new copy.
- The optimizer identifies the exact AutoAnthony modifier and rewrites its snapshot property in the original JSON
  envelope. Other histories stay byte-identical. In AutoAnthony histories, other modifier data and the original
  game schema survive, so the native loader can still perform its own migration. Unreadable snapshots and a
  rejected definition that could belong to the final deck keep their original files.
- The isolated save fixture exercises two profiles with colliding filenames, skipped histories and native game
  history migration. It compares non-AutoAnthony files, settings writes, legacy JSON fields and corrupt snapshots.

## Selective recovery of live saves

- One snapshot scan reads the saved pool seed, generation settings, and card slots. The live run generates
  deterministic fallback candidates only for pools with missing definitions. A fallible slot cannot overwrite an
  earlier valid duplicate, and a malformed pool entry cannot discard the other readable pools. Multiplayer
  preparation still requires a complete, current and undamaged host snapshot.
- Recovered slots retain the saved bilingual name and available portrait identity. Intact saved definitions
  remain unchanged, including derivative bindings. Candidate generation still applies the normal pool constraints
  before individual fallback slots are merged.
- Recovery updates the live save marker in memory before native Continue persists its reload count. The rest of
  the saved run and its gameplay RNG stay in the game's existing save flow. Reusing an exact installed snapshot
  checks its cache identity before gzip decoding, including when a gameplay loop has changed the run seed.
- The engine fixture restored 605 of 606 saved definitions with every serialized field intact, repaired one
  slot, and verified the persisted repair in a fresh process. The complete-save sweep passed all six normal
  character cases plus Ultimate Chaos Regent and Fool.

## Nested autoplay and selection

- Native card play wraps the supplied context in a branching context, even when that context cannot open a
  choice. Resolve native wrappers before opening a selector. A real branch retains native action ownership,
  and a missing choice can inherit a transaction only from the same player. A registered per-player selector
  still makes the choice for scripted combat such as Vakuu's takeover. Otherwise mandatory selections use the
  existing deterministic fallback.
- Ordinary draw-pile autoplay leaves existing Exhaust-on-next-play flags intact. The forced-exhaust path still
  sets the flag explicitly and lets native card play consume it.
- Combat selection waits use one cancellation policy. A cancelled choice from a finished or replaced combat
  returns no selection. Other failures still reach the owning action. Hand upgrades revalidate that the selected
  card is still upgradable and in the hand. The mandatory choice fallback removes duplicates using one set.
- Card plays, composite triggers, and draw-pile autoplay retain the combat they started in. A continuation
  from a previous combat stops before it can resolve another component, draw-pile play, or End Turn in the next
  encounter. Native hand teardown defers the pending empty choice until after the node exits the scene tree,
  avoiding synchronous child rearrangement during removal.

## Generator retries and final reservations

- Index shell weights, energy-X counts and Shoot weights once per actual catalog instance. Retries sample the
  same ordered intervals with the same random calls. Distinct catalogs supplied under the same profile ID
  have independent indexes.
- Score each name source once and derive the regular and non-Strike suffix pools from the same results.
  Ordinary and curse candidates reuse their effect identity until a curse replacement or name-derived
  Melody tags change it. A rejected final template must leave both name sets and the exact identity untouched.
- All eight catalog snapshots and 1,000 of 1,014 generated card records match the old fixed-seed corpus.
  The other 14 records occur in one normal balanced Fool pool after the reservation fix. An isolated control
  build keeping that old reservation behavior matched the original corpus byte for byte.
- The Release 288-card probe compared six pools in normal and Ultimate Chaos balanced modes. All samples
  had the same card digest. Allocation measured about 1.16 GB before and 1.04 GB afterwards, with no
  claim about gameplay frame rate.
- The assembly survival counters and their callbacks live exclusively in the standalone generator. The game
  assembly omits the audit type and each call, including evaluation of the extra audit-only acceptance predicate.
- The installed Release package passed native Fool creation and resume in normal and Ultimate Chaos modes.
  The detached generation fixture passed cancellation, a queued retry and authoritative snapshot validation.

## External component registration

- Validate valuation bounds, profile IDs, localization ownership and pending keyword upgrades before publishing
  package metadata. Snapshot caller-owned upgrade and localization lists. Legacy literal translations check
  conflicts under their own write lock before any other package metadata is committed.
- Package commits and profile resolution share the same registration gate. Profile resolution seals registration
  after its first success. An unsuccessful optional lookup leaves registration open. Runtime lookups retain
  their local locks, and keyword rules supplied by other mods execute outside those locks.
- `dotnet run --project tests/FoolComponentRegression -c Release -- --external-registration` covers retrying
  a rejected package with the same IDs, non-finite valuations, conflicting translations, caller-owned lists,
  and a competing resolution while a package is still being prepared. The same fixture passed inside the
  v0.114.0 game initialization using the packaged Release. The 1,014-card generation corpus matched exactly.

## External character card slots

- Resolve slot types and native card IDs at registration. Require a distinct native ID per slot so a trigger
  and a run-wide card adjustment always find the same model. Active-run and pool callbacks remain dynamic and
  run outside the registry lock. Active-pool queries reuse the ordered runtime-host list.
- Publish the installed slot list as read-only. Replacing a shared card definition uses its native ID to find
  the slot and clears the canonical cache for that card only.
- `dotnet run --project tests/SelfMutationRegression -c Release -- --external-runtime-hosts` uses the v0.114.0
  card database and combat scope. It covers rejected duplicate and open generic slots, a caller changing its
  callback backing array after registration, combat card creation, and updating the correct slot and cost cache.

## Card library and Surprise Mode

- Create the optional internal-ID hover tip directly for a concealed card. Hidden keyword tips and derivative
  previews now bypass the native tip getter. The card holder and shop retain their native anchor positions and
  remove an existing ID panel when that option is disabled.
- The card library and Surprise Mode share one cache of cost nodes per pooled card. Restore those nodes before
  the native refresh or pool reset. Library unlock refresh uses the grid's own card list and leaves the native
  known/unseen set alone. A library pool predicate now queries the card's pool once per evaluation.
- The native presentation fixture reproduced the redundant full tooltip request in the prior package. The
  current package verifies that the request count is zero with the ID option both off and on, and exercises
  generated-slot and Ancient Fuel visibility, pooled Energy and Star labels, and Pro discovery rules.
- Godot `Invalid Task ID` appeared during startup or run preload in the modded fixture. A `--nomods` control
  completed the title screen's background preload without it. A second control completed two native Fool runs
  after removing AutoAnthony patches, with one occurrence before the first control run. The exact asset and
  cause are still unverified. No global loader patch was added.

## Combat ability dispatch

- Index the triggers, rules and linked Attack multipliers owned by a Power. Unrelated hooks bypass component
  scans and attack-order history. The index is rebuilt after changing the definition or its activation root,
  when restoring a saved Power, and when cloning. Operation order and the existing recursion guard still apply.
- Count first and Nth plays up to the actual completed card play in native history. A nested Attack can now
  finish before another listener receives the original event without changing that event's ordinal. Nth-Attack
  payoffs use the effective upgraded threshold. Abilities that do not use ordinals skip history entirely.
- Release retains the trigger-timepoint allowance and drops the per-Power diagnostic set and log deduplication.
  Debug retains those diagnostics. Headless coverage exercises the upgraded threshold, interleaved callbacks,
  delayed listeners and replay, plus native-equivalent Lethality and Osty damage routing.
- The native nested-Attack fixture reproduced 10 Block from two executions of the second payoff in the previous
  package. The revised package produced 8 Block, one first-card payoff and one second-Attack payoff.
- The packaged Release also passed native nested Orb resolution with a full queue. The 1,014-card fixed-seed
  generation corpus retained the same digest.
- `tests/SelfMutationRegression --benchmark-unrelated-play` measured 10,000 callbacks against 1,001 recorded
  plays. The preceding package used about 1,217 bytes per call and the revised dispatch used under one byte per
  call. The isolated measurement covers the callback only.

## Start-of-turn phases and card lifecycles

- Cache the phase of each recurring start-of-turn clause. Follow immediate conditions to discover nested choices
  and stop at deferred Power boundaries. Independent payoffs stay at side start, player choices use the player
  setup context, and Mayhem clauses retain their linked effects through AutoPrePlay. Delayed aliases keep the
  existing shared one-shot and repeated countdown fields, so saves keep the same Power state layout.
- Reset per-turn counters before the opening draw. A first-status listener can accept the opening draw after a
  status on the preceding turn, without being rearmed by the later side-start hook.
- Exhaust-pile start/end triggers execute through their source card's hooks only. A Power from the same card
  cannot fire those clauses from Discard or execute them a second time from Exhaust. Power descriptions use the
  executor's persistent-trigger predicate for conditional roots.
- Headless checks exercise distinct phases, first-status timing, and Exhaust/Discard ownership. The native
  v0.114.0 baseline applied an independent 3 Block before prompting for a nested hand upgrade. The revised
  package had 0 Block at selection, upgraded the selected card once, and finished the native turn setup with
  21 Block from the independent and Mayhem clauses and the autoplayed card.

## Temporary combat effect cards

- Keep a Power's reconstructed card registered while commands or selections need it. Complete its execution
  before removing the temporary registry entry in the original scope. Leave cards actually moved into a pile or
  transferred to another owner alone. Preserve the temporary card's owner for damage history and clone references.
- Original-card proxy operations use the same cleanup. A delayed child Power inherits only an actual known
  source card from its parent, and an absent live source can still resolve its saved deck reference.
- Apply the Power's already decoded definition and payload to the proxy. Runtime values stay instance-local,
  and each activation uses a fresh card without a JSON round trip. Exact source resolution uses the existing
  Power lookup and tests deck identity directly before looking for a unique combat copy.
- The headless 1,000-trigger comparison measured registry growth from 1,000 to zero and allocated bytes per
  activation from about 23.3 kB to 9.7 kB for an edited Power. An injected execution failure, normal completion,
  explicit movement into a pile, and restoring a delayed parent all passed the lifetime assertions.
- A native fight reproduced the leak with three damage-triggering Skills on the previous package. The revised
  Release preserved owner attribution on all three history sources and also cleared the legacy Eidolon proxy
  without removing the card it autoplayed. The native hand-upgrade/Mayhem turn setup finished with the same
  registry size as before the turn, and the 1,014-card generation corpus matched exactly.
- Temporary Power and native proxy hosts use the same creation rollback as reward and editor cards. A failing
  `AfterCreated` removes the detached card from its original registry. If initialization or an upgrade changes
  the combat, the old payoff stops before executing. Old native-card proxies invoke the native virtual OnPlay
  through one typed delegate and keep their subtype's implementation.
- The built-in and external headless fixtures reproduce initialization leaks on the preceding package. The fixed
  build passes both failure paths and a combat transition injected during initialization. The existing
  1,000-activation probe still records zero registry growth. The isolated v0.114.0 engine also passed an
  initialization failure and a successful native Eidolon autoplay with the typed delegate.

## Release diagnostics boundary

- Routine startup, settings, portrait, lobby, and reward-overlay messages use development-only tracing.
  The compiler omits the call and its interpolated arguments. Startup patch counts and Surprise discovery
  removal counts are absent from Release, along with the audit-only run initializer.
- Error handling still records failed patches and actual recovery actions. Snapshot validation, pool retries,
  the lobby timeout, and overlay redraw throttling remain active because they change runtime behavior.
- The packaged Release assembly has no reference to `Log.Info` and omits the diagnostic audit and timing
  patches. A Debug build retains the diagnostics. The 1,014-card generation corpus matched exactly, and the
  headless multiplayer protocol regression still passed.
- The isolated v0.114.0 game passed Fool generation and Continue in normal and Ultimate Chaos modes, as well
  as detached pool cancellation, retry and snapshot validation. Enabling the diagnostic environment variables
  in that process produced no Release traces.

## Multiplayer preparation cancellation and retry

- Own the active client preparation and its retired request IDs in the lobby's message registration. A delayed
  bootstrap cannot replace a newer preparation, reopen a cancelled one, or recreate an overlay after teardown.
  A cancellation received before its bootstrap retires that request without changing the current lobby UI.
- A host readiness recheck reuses its current random seed when the native lobby rolls another default seed.
  The host's local unready action retires preparation immediately and leaves control restoration to the native
  handler. Failed sends during cancellation do not prevent the remaining peers from receiving their notices.
  A verified client snapshot survives a failed acknowledgement send and can be acknowledged on the next retry.
- The headless protocol fixture reproduced a stale bootstrap replacing the current preparation. The revised
  fixture passes reordered messages, cancellation-before-bootstrap, failed sends, random-seed reuse and lobby
  teardown. All runtime patches attach against v0.114.0. Steam transport remains outside that fixture.

## Multiplayer saved-run activation

- Decode rejoin packets and construct load lobbies without replacing live definitions. In v0.114.0 the packet
  and load screen carry serialized IDs, and the native path materializes cards through RunState when the
  loaded run starts. The lobby still extends the native join timeout for generated saves.
- During native host canonicalization, install the saved definitions for its temporary RunState and roll back
  the active definitions, options, titles and compressed payload cache on both success and failure. Keep the
  input save's Surprise knowledge on the rebuilt marker without publishing it to local discovery during validation.
- The canonicalized save keeps prepared pool references while that save object is live. Accepting the same
  snapshot and character roster reuses those definitions. Different payloads continue through normal restore.
- The isolated v0.114.0 fixture reproduced an incoming rejoin packet replacing the current pool before
  acceptance. The fixed package passed packet decoding, lobby construction and teardown, recovery from an
  injected native canonicalization error, and acceptance without another decode. The lobby handshake regression
  passed separately with in-memory transport.

## Freeform card lifetime

- Display-only freeform and native-card previews keep their owner for formatting and custom card hooks while
  staying out of the run and combat card registries. Balance-added reward candidates use the same preview path
  to evaluate filters. Older additions with an empty profile ID resolve to their built-in character host.
- Deck and combat factories share native slot resolution and the clone, registration and `AfterCreated` order.
  If registration, initialization or definition binding fails after the card enters a registry, the factory
  releases that instance while it still belongs to the original scope and has not moved into a pile.
- The native fixture reproduced preview registry growth and checks both public overload forms, correct placement,
  registration rollback at two failure boundaries, and the legacy reward-filter preview. The headless external
  host fixture checks the concrete slot type and recovery after an external `AfterCreated` throws.

## Combat derivative staging

- Use one native card lookup for live derivatives and their previews. Only previews opt into the detached
  dynamic-variable refresh. Live cards release their registration when initialization, enchanting or upgrading fails.
- Stage all concrete replacements before submitting a native transform. If staging fails or combat closes before
  submission, release the prepared cards in their original combat without changing the selected cards. Apply the
  same staging cleanup to generated derivative batches and share concrete transformation between the Fool,
  status and derivative routes. Once native hooks receive a replacement, the engine owns its pile and history.
- In v0.114.0, an injected failure during creation of the second Fuel originally kept two unused cards in the
  combat registry. The focused native test confirms zero leaked registrations and a successful two-card retry.
  The full Fool suite also passed, including both Florescence replacements, the upgraded Shot, and the copy of
  Growth. The fixture now clears real hand holders and starts the v0.114 effect checks in their own encounter.

## Verification limits

The review exercised the packaged Release mod on an isolated v0.114.0 installation and used a separate headless
fixture for the multiplayer handshake. It did not measure live frame times with a player's mod stack, verify a
Steam host/client rejoin or Steam Cloud, or exercise save hooks supplied by third-party character packages.
Deployment tests use isolated game and uploader destinations. No Workshop submission is part of this review.
