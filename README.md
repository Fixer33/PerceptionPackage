# Perception (`com.fixer33.perception`)

AI perception for stealth and horror games. **0.1.0 is a hearing prototype:** sound spreads through a baked 3D grid of the level, through open doors, up stairs and through vents, and is muffled by walls and floors according to their material. Vision, light and awareness follow (see the design in the CustomPackages project, `Assets/DOCUMENTATION/Perception/Design.md`).

Requires Unity 6000.3+, `com.unity.burst`, `com.unity.collections`, `com.unity.mathematics`.

## Quick start (prototype)
1. Add `PerceptionMaterial` to wall, floor and door colliders and give each a `PerceptionMaterialData` asset (sound suppression 0 = air, 1 = soundproof).
2. Add one or more `PlayableVolume` boxes around the playable space.
3. Add `HearingWorld` to the scene, create a `HearingGridData` asset in its inspector and press **Bake**.
4. Add `NoiseEmitter` (with a `NoiseProfile`) to anything that makes noise and call `Emit()`; add `NoiseListener` to anything that hears and read `Heard`.

Menu **Tools/Perception/Create Hearing Test Scene** builds a two-storey test house.
