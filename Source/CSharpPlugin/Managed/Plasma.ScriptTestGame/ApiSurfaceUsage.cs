using Plasma;

namespace Plasma.ScriptTestGame;

/// <summary>
/// Never run: compiles the 1.7.0 scripting API the way gameplay code uses it, so a breaking change to any of it
/// fails the build here rather than in a project.
/// </summary>
internal static class ApiSurfaceUsage
{
    internal static void Hierarchy(GameObject owner, World world)
    {
        foreach (GameObject child in owner.Children)
            child.Destroy(Time.FromSeconds(1));

        GameObject root = owner.Root;
        bool below = owner.IsDescendantOf(root);
        Component first = owner.GetComponent<Component>();
        Component[] all = owner.GetComponentsInChildren<Component>(includeInactive: false);
        if (owner.TryGetComponent(out Component found) && below && first.Native.IsValid && all.Length > 0)
            found.Enabled = false;

        GameObject spawned = world.CreateObject(new ObjectDesc
        {
            Name = "Pickup",
            Tags = ["Collectable"],
            Parent = owner,
            LocalPosition = new Vec3(0, 0, 1),
            LocalRotation = Quat.FromEulerDegrees(0, 0, 45),
        });
        _ = world.FindObjectsWithTag("Collectable");
        _ = world.FindObjectByName("Pickup");
        _ = spawned.IsDescendantOf(owner);
        _ = world.Query.ObjectsInSphere(Vec3.Zero, 5f);
        _ = world.GetAllComponents<Component>();
    }

    internal static void PhysicsAndCamera(GameObject owner, World world)
    {
        QueryFilter filter = QueryFilter.Ignoring(owner) with { CollisionLayer = world.Physics.GetCollisionLayer("Default") };
        if (world.Physics.Raycast(new Ray(Vec3.Zero, Vec3.AxisX), 100f, out RaycastHit hit, filter))
            _ = hit.Object.IsDescendantOf(owner) ? hit.Distance : 0f;

        _ = world.Physics.SphereCast(new Ray(Vec3.Zero, -Vec3.AxisZ), 0.5f, 10f, out _);
        _ = world.Physics.OverlapBox(Vec3.Zero, Vec3.One, Quat.Identity);
        _ = world.Physics.Gravity;

        if (Camera.TryGetMain(out Camera camera) && Camera.TryScreenToRay(new Vec2(640, 360), out Ray ray))
            _ = ray.GetPoint(camera.NearPlane);
    }

    internal static void MessagesAssetsAndServices(GameObject owner, World world, PrefabAsset prefab, MaterialAsset material)
    {
        owner.SendMessage(new MsgBeacon());
        owner.PostMessage(new MsgBeacon(), Time.FromSeconds(0.5));

        Assets.Preload(prefab);
        if (Assets.GetState(prefab) == AssetState.Loaded)
            _ = prefab.Instantiate(Transform.FromPosition(Vec3.Zero));
        owner.SetMaterial(material);

        using (Profile.Scope("ApiSurfaceUsage"))
        {
            int roll = world.Random.Int(1, 6);
            float wobble = MathUtil.SmoothStep(0f, 1f, world.Random.Float());
            world.Clock.SetSpeed(roll > 3 ? 1.0 : wobble);
        }
    }
}
