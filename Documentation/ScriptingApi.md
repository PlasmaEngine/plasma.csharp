# C# scripting API

C# scripting › Scripting API

The scripting API is what a `ComponentScript` uses to work with the scene: walk and change the object hierarchy, find and toggle components, create and destroy objects, query the world and physics, send engine messages, load assets, read the camera, draw random numbers, control the clock and mark profiler sections. Engine types that the reflection system exposes (components, their properties and functions, messages) are generated from the engine's binding manifest; everything on this page is written by hand on top of them.

All of it runs on the thread that calls the script and needs a script call in progress (a lifecycle method, a message handler, a console command or a `[ScriptFunction]`). Outside one, the calls throw `PlasmaException` with status `Unsupported`.

Each script instance can hold up to 4096 handles to objects and components it did not create. A query that returns more than that is cut short and logs an error: narrow it, for example by name or tag.

## Hierarchy

| Member | Description |
| --- | --- |
| `GameObject.Children` | The direct children. `foreach` over it allocates nothing for up to 16 children. |
| `GameObject.ChildCount` | Number of direct children. |
| `GameObject.GetChildren()` / `GetChildren(List<GameObject>)` | The children as a new array, or added to a list you keep. |
| `GameObject.Root` | The top-most ancestor; the object itself when it has no parent. |
| `GameObject.IsDescendantOf(GameObject)` | Whether the object is below the given one. |

```csharp
foreach (GameObject child in Owner.Children)
    child.Destroy();
```

## Components

| Member | Description |
| --- | --- |
| `GetComponent<T>()` / `TryGetComponent<T>(out T)` | The first component of type `T` or derived from it, on this object. |
| `GetComponentInChildren<T>(includeInactive = true)` | The first match on this object or below it, depth first. |
| `GetComponentInParent<T>(includeInactive = true)` | The first match on this object or above it. |
| `GetComponents<T>()`, `GetComponentsInChildren<T>()`, `GetComponentsInParent<T>()` | Every match, as an array or added to a `List<T>`. |
| `Component.Enabled` | The component's own active flag. |
| `Component.Destroy()` | Deletes the component. |
| `World.GetAllComponents<T>(includeInactive = false)` | Every component of type `T` in the world. |

`T` is a generated component wrapper such as `PointLightComponent`, or `Component` for any component. The list and span overloads exist so a script calling them every frame allocates nothing.

## Creating and destroying objects

```csharp
GameObject pickup = World.CreateObject(new ObjectDesc
{
    Name = "Pickup",
    Tags = ["Collectable"],
    Parent = Owner,
    LocalPosition = new Vec3(0, 0, 1),
});

pickup.Destroy(Time.FromSeconds(5));
```

| `ObjectDesc` property | Default | Description |
| --- | --- | --- |
| `Name` | none | The object's name. |
| `GlobalKey` | none | A key unique in the world, for `World.TryGetObjectWithGlobalKey`. |
| `Tags` | none | Tags to set; unknown tags are registered. |
| `Parent` | none | The parent object. |
| `LocalPosition`, `LocalRotation`, `LocalScale` | origin, identity, one | The transform relative to the parent. |
| `Dynamic` | `true` | Whether the object moves. Static objects are cheaper but must not move. |
| `Active` | `true` | Whether the object starts active. |

`GameObject.Destroy(delay, deleteEmptyParents)` deletes the object and its children at the end of the frame, or after `delay`. With `deleteEmptyParents`, a parent left with no children and no components is deleted too.

## Finding objects

| Member | Description |
| --- | --- |
| `World.FindObjectByName(name)` | The first object with that name, or an invalid object. |
| `World.FindObjectsByName(name)` | Every object with that name. |
| `World.FindObjectsWithTag(tag)` | Every object with that tag. |
| `World.Query.ObjectsInSphere(center, radius, categories)` | Objects whose bounds touch the sphere. |
| `World.Query.ObjectsInBox(box, categories)` | Objects whose bounds touch the box. |

Name and tag searches visit every object in the world: cache the result rather than searching every frame. Spatial queries use the spatial system and are cheap. `SpatialCategory.Find("RenderStatic")` names a category; `SpatialCategory.All` matches everything.

## Physics

`World.Physics` needs a physics engine package (for example Jolt) in the project; without one the casts throw.

| Member | Description |
| --- | --- |
| `Raycast(ray, maxDistance, out hit, filter)` | The closest hit along the ray. |
| `Linecast(from, to, out hit, filter)` | The closest hit between two points. |
| `RaycastAll(ray, maxDistance, filter)` | Every hit, nearest first. |
| `SphereCast`, `BoxCast`, `CapsuleCast` | The closest hit of a shape swept along a ray. |
| `OverlapSphere`, `OverlapBox`, `OverlapCapsule` | The objects a shape overlaps. |
| `Gravity` | The world's gravity. |
| `GetCollisionLayer(name)` | The index of a collision layer named in the project's physics settings. |

Box sizes are half extents. A capsule's `height` is the length of its cylinder part, without the caps.

| `QueryFilter` property | Default | Description |
| --- | --- | --- |
| `CollisionLayer` | 0 | The layer the query collides as, 0 to 31. Anything higher throws `ArgumentOutOfRangeException`. |
| `ShapeTypes` | `All` | Static, dynamic, query, trigger, character, ragdoll, rope, cloth or debris shapes. |
| `Ignore` | none | Up to four objects to skip, with their children's shapes. `QueryFilter.Ignoring(Owner)` is the usual one. |
| `IgnoreInitialOverlap` | `false` | Sweeps skip shapes they start inside. |

`RaycastHit` holds `Position`, `Normal`, `Distance`, the hit `Object`, the `ShapeObject` that owns the shape and its `ShapeId`.

> **Note:** A sweep whose closest hit is an ignored object reports no hit rather than the next one. Use `RaycastAll` when the order of hits matters.

## Messages

Every engine message type is generated as a C# struct. Send it immediately, or post it for later:

```csharp
Owner.SendMessage(new MsgSetColor { Color = Color.Red });
Owner.PostMessage(new MsgSetColor { Color = Color.Blue }, Time.FromSeconds(2));
Owner.SendMessageRecursive(new MsgSetColor { Color = Color.White });
Owner.SendEventMessage(new MsgSetColor { Color = Color.Green });
```

| Method | Delivers to |
| --- | --- |
| `SendMessage` / `PostMessage` | The object's components, or one component. |
| `SendMessageRecursive` / `PostMessageRecursive` | The object, its children and theirs. |
| `SendEventMessage` / `PostEventMessage` | The closest event handler at or above the object. |

`PostMessage` takes a delay and a `MessageQueue` (default `NextFrame`). Messages are built directly into the engine's message type, with no serialization; `[PlasmaMessage]` classes defined in C# still use the managed path.

## Assets

Typed asset references are exposed fields with an asset picker in the inspector:

```csharp
[Expose] public PrefabAsset Projectile;
[Expose] public MaterialAsset HitMaterial;

void Fire()
{
    foreach (GameObject root in Projectile.Instantiate(Owner.GetGlobalTransform()))
        root.SetMaterial(HitMaterial);
}
```

| Type | Picks |
| --- | --- |
| `PrefabAsset` | Prefabs. `Instantiate` returns the new root objects. |
| `MaterialAsset` | Materials. `SetMaterial(material, slot)` sets a mesh material. |
| `MeshAsset`, `TextureAsset`, `AnimationClipAsset`, `AudioEventAsset` | Meshes, 2D textures, animation clips and audio events. |

`Assets.Preload(asset)` starts loading in the background and `Assets.GetState(asset)` reports progress. `await Assets.PreloadAsync(this, asset)` waits for it a frame at a time and stops with the script.

## Camera

`Camera.Main` (or `Camera.TryGetMain`) describes the camera the game view renders with: `Position`, `Forward`, `Up`, `Right`, `FieldOfView`, `NearPlane`, `FarPlane` and `Viewport`. `Camera.ScreenToRay(screenPosition)` gives the ray under a pixel of the rendered image, for example the mouse; `Camera.TryWorldToScreen` goes the other way and returns false for points behind the camera. There is no main camera in a headless run.

## Random numbers and the clock

`World.Random` draws from the world's random number generator, so a seeded world replays the same numbers: `Double`, `Float`, `Int(min, max)` (both ends included), `Chance(probability)`, `UnitVector`, `PointInSphere` and `Seed`.

`World.Clock` is the world's simulation clock: `Speed` (time scale), `Paused`, `Time` and `DeltaTime`, changed with `SetSpeed` and `SetPaused`.

## Profiling

```csharp
using (Profile.Scope("Pathfinding"))
{
    FindPath();
}
```

The section shows in the Plasma Profiler on the calling thread. Names are kept for the life of the process: use constant names. A scope is a `ref struct`, so it can't be held across an `await`; disposing it more than once, or a copy of it, closes the section only once.

## Maths

Besides the engine value types (`Vec2/3/4`, `Quat`, `Transform`, `Color`, `Angle`, `Time`):

| Type | Description |
| --- | --- |
| `MathUtil` | `Clamp`, `Saturate`, `Lerp`, `InverseLerp`, `Remap`, `SmoothStep`, `MoveTowards`, `SmoothDamp`, `Approximately`, `WrapDegrees`. |
| `Quat.FromEulerDegrees(x, y, z)` / `GetEulerDegrees()` | Euler angles as the editor shows them: X roll, Y pitch, Z yaw. |
| `Quat.LookRotation(forward, up)` | Turns +X (forward) towards a direction. |
| `Mat3`, `Mat4` | Column-major matrices, matching the engine's. |
| `BoundingBox`, `BoundingSphere`, `Plane`, `Ray` | Bounds tests, plane distance and ray intersection. |
| `Uuid` | The engine's 128-bit id. |

Engine axes: +X forward, +Y right, +Z up.

## Script functions

`[ScriptFunction]` makes a method callable by other scripts and visual scripts through the script component:

```csharp
[ScriptFunction]
public float Boost(float extraDegreesPerSecond)
{
    DegreesPerSecond += extraDegreesPerSecond;
    return DegreesPerSecond;
}
```

Parameters and the return value can be `bool`, `int`, `long`, `float`, `double`, `string`, `Time`, `Angle`, `Vec2`, `Vec3`, `Vec4`, `Quat`, `Color`, `Transform`, `GameObject` or `Component`. `Name` gives the function a different name from the method.

| Diagnostic | Cause |
| --- | --- |
| PLCS040 | The method is static, generic, async, takes `ref`/`out`/`in`/`params` parameters, uses an unsupported type, or is a private method of a base class. |
| PLCS041 | Two functions in one script have the same name. |
| PLCS042 | The name is a lifecycle method name (`Initialize`, `Update`, ...). |

## Engine properties

Generated component wrappers also expose:

- Array and set properties as read-only lists, copied when read.
- `Mat3`, `Mat4` and `Uuid` properties.

## See also

- [Workflow and reload](WorkflowAndReload.md)
