# Entity and balance manual checks

These Unity-only checks complement EntityBalancePolicyTests.

1. Enter a guest session in scene A, receive an entity snapshot for scene B, and verify local enemies keep AI, colliders, rigidbody simulation, position, health, visibility, and death state.
2. Return to the title, leave the room, or move to another scene. Verify every temporarily controlled enemy and boss is visible again with its recorded component state and that GuestPuppetCount returns to zero.
3. Send a snapshot where a BOSS is beyond the snapshot byte budget. Verify no despawn event is emitted for that BOSS. When it appears in a later complete snapshot, verify it binds by scene, archetype, prototype name hash, and position.
4. Start with two active players, then add a third and remove one. Verify the HUD/log shows the same player count on host and guest and that existing enemies refresh each time.
5. Kill an enemy before a balance refresh. Change the player count and verify its IsDead flag and zero health remain unchanged.
6. End the session with balance enabled. Verify original max health, defense, current health proportion, and death state are restored.

