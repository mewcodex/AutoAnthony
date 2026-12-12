# Fool real-engine combat regression

Test-only plugin for a disposable v0.115.0 game copy. The safety check still requires the historical marker
`AutoAnthonyV113Smoke-20261112` in the isolated user-data directory. Never install it in the normal game or a player profile.

Build after AutoAnthony:

```powershell
dotnet build tests/FoolCombatRegression -c Release -p:Sts2GameDir=<game>
```

Install its DLL with an isolated manifest (`id=FoolCombatRegression`, `has_dll=true`, `has_pck=false`), disable
other automatic test plugins and launch with Steam disabled. It starts a native encounter and exercises actual
commands with normal card animations, then exits. `AA_FOOL_COMBAT_COMPLETE` marks success; each operation has a
timeout and assertions. `AA_FOOL_TEST_ULT_REGENT=1` repeats the checks as Regent in Ultimate Chaos, including its
initial Arrow slot. Coverage includes arrows, Aim, conditional/direct/Exhaust returns, transformation, tokens,
melody events, repeats, Stretch refunds, nested conditions, permanent growth and X=0/3.
The v113.1 checks include Stretch consumed by Adroit on a generated card without intrinsic Block,
and preservation of Stretch by an unenchanted non-Block card without a phantom Block preview.
Arrow-condition checks distinguish an available Arrow from Away/Destroyed slots, exercise Dislodge with two
payoffs under one condition, and preserve Ki Hop's pre-hit Impaled check when the hit retrieves the last Arrow.

The death-gate assertion invokes the real hook with a controlled eligible enemy, rather than ending the encounter.
Interactive selection and real second-device networking are outside this fixture. Remove the test manifest after use.

`AA_FATAL_ONLY=1` runs a focused two-enemy combat check: 12 selected damage, Fatal -> 23 area damage,
then +33 to that area damage. It checks that neither payoff runs without a kill and that both run after
the selected enemy dies, with another enemy still alive. The full fixture uses the same two-enemy encounter.

`AA_SHOOT_GENERATION_ONLY=1` checks every tagged Shoot candidate and its combat clone, then samples
the generated RandomShootFree operation and native BlotOutTheSky 12 times each. It checks the requested
counts, actual Shoot operations/tags and the rendered shot description of every card added to Hand.

`AA_ORB_RESERVATION_ONLY=1` fills a three-slot queue, starts two generated `when Orb evoked` Powers and invokes
native Channel. It verifies nested effects resolve, the native Orb still enters its queue, distinct queues have
independent reservations, and a zero-count generated Channel leaves the queue unchanged.

`AA_RELEASE_COMBAT_ONLY=1` adds a real two-hit history test before the Orb checks. The third card has an
independent hit and a payoff per previous hit. Its independent hit must not affect the captured count.

`AA_NESTED_AUTOPLAY_ONLY=1` waits for the opening draw, then runs a generated Havoc-like card into a generated
Armaments-like card under the native noninteractive context. It also checks a registered per-player selector and
an existing Exhaust-on-next-play flag on an ordinary draw-pile autoplay. `AA_NESTED_AUTOPLAY_COMPLETE` marks success.

`AA_CHEAPEST_AUTOPLAY_ONLY=1` checks Simpleton-style autoplay with Ascender's Bane, a discounted Skill, a newly
generated 0-cost card and an X-cost card. `AA_CHEAPEST_AUTOPLAY_COMPLETE` marks success.

`AA_V115_MELODIES_ONLY=1` checks clearing and rebuilding melodies in the same turn, and the duration of old
generated turn effects under v115.

`AA_V115_SETTINGS_PROBE=migrate` imports a seeded legacy settings file and changes the internal-ID toggle.
Relaunch the same test profile with `AA_V115_SETTINGS_PROBE=relaunch` to check ModStorage precedence.

`AA_NESTED_ATTACK_ORDINALS=1` applies two generated Powers, then uses a native after-play hook to finish a
second Attack while another listener is still processing the first. It checks that the actual first and
second plays each trigger their own Block payoff once. `AA_NESTED_ATTACK_ORDINALS_COMPLETE` marks success.

`AA_TURN_START_PHASES=1` advances the native turn with a generated Power containing a nested hand-upgrade
choice, independent start-of-turn Block, and a Mayhem clause. The choice must finish in player setup, the
independent Block must still be pending at that choice, and Mayhem must play the top remaining card before
Play. It also checks that no temporary sources remain registered after selection. `AA_TURN_START_PHASES_COMPLETE`
marks success.

`AA_TEMPORARY_EFFECT_CARDS=1` checks cleanup after three native Power damage events and the legacy Eidolon
autoplay route, with an injected failure in proxy initialization. Damage history retains the correct owner,
failed initialization leaves the autoplay target unchanged, and only temporary registrations may disappear.

`AA_DERIVATIVE_LIFETIME_ONLY=1` interrupts initialization of the second Fuel in a native status-card
transformation. It checks rollback of both staged replacements and retries the operation to verify two
replacements enter the hand. `AA_DERIVATIVE_LIFETIME_COMPLETE` marks success.

`AA_CHAOS_STRESS_SEED=<seed>` starts a Regent run in Ultimate Chaos and records hashes for all seven generated
pools. It plays 24 selected cards from the actual pools plus a scripted cross-character workload with linked
Power payoffs, nested autoplay and selection, full Orb queues, batch transformations, and four native turn
transitions. `AA_CHAOS_TRACE` records ordered piles, resources, Powers, Orbs, damage and play history after each
action or transition. Run the same fixture against each package without changing the seed or engine.
`AA_CHAOS_STRESS_AGGRESSIVE=1` selects aggressive values and a wider component sample.
`AA_CHAOS_STRESS_EXPORT=<absolute file>` saves full card definitions for field-by-field comparison.
`AA_CHAOS_STRESS_POOL_ONLY=1` exits after that export. `AA_CHAOS_STRESS_COMPLETE` marks success.

`AA_DRAWN_SKILL_SMOKE=1` checks the separate draw and Skill condition and the legacy combined effect in actual
combat. It covers mixed draws in both orders, zero cards, short draws, and the live multi-draw description.
`AA_DRAWN_SKILL_COMPLETE` marks success.

`AA_SELECTION_TEARDOWN_ONLY=1` opens the native discard-pile grid and hand upgrade selector in separate
encounters. It changes rooms while each choice is pending and checks that the task settles without upgrading
or moving the selected cards or applying the old card's next effect. `AA_SELECTION_TEARDOWN_COMPLETE` marks success.
