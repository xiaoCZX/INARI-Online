# Entity and balance manual checks

These Unity-only checks complement EntityBalancePolicyTests.

1. Enter a guest session in scene A, receive an entity snapshot for scene B, and verify local enemies keep AI, colliders, rigidbody simulation, position, health, visibility, and death state.
2. Return to the title, leave the room, or move to another scene. Verify every temporarily controlled enemy and boss is visible again with its recorded component state and that GuestPuppetCount returns to zero.
3. Send a snapshot where a BOSS is beyond the snapshot byte budget. Verify no despawn event is emitted for that BOSS. When it appears in a later complete snapshot, verify it binds by scene, archetype, prototype name hash, and position.
4. Start with two active players, then add a third and fourth, remove one, and return one guest to the title. Verify the host and guest use the same 2/3/4-player count. Keep a guest in the temporary save while its proxy is absent during a scene load and verify the balance multiplier does not fall back to one player.
5. During an additive scene transition, keep enemies active under both SceneRoot objects. Verify only the active SceneRoot scene is collected, balanced, damaged, and sent in the snapshot. After the transition, verify the old scene entities despawn once and the new scene entities bind.
6. Kill an enemy before a balance refresh. Change the player count and verify its IsDead flag and zero health remain unchanged.
7. End the session with balance enabled. Verify original max health, defense, current health proportion, and death state are restored.

