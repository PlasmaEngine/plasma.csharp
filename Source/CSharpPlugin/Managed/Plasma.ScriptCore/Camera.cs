namespace Plasma;

/// <summary>
/// The camera the world is rendered from, as it was for the last rendered frame. Screen positions are
/// in pixels of that camera's viewport.
/// </summary>
/// <param name="Position">Where the camera is.</param>
/// <param name="Forward">The direction it looks in.</param>
/// <param name="Up">Its up direction.</param>
/// <param name="Right">Its right direction.</param>
/// <param name="FieldOfView">Vertical field of view; zero for an orthographic camera.</param>
/// <param name="NearPlane">Distance of the near clipping plane.</param>
/// <param name="FarPlane">Distance of the far clipping plane.</param>
/// <param name="Viewport">x, y, width and height of the viewport in pixels.</param>
/// <param name="IsOrthographic">Whether the camera has no perspective.</param>
public readonly record struct Camera(
    Vec3 Position,
    Vec3 Forward,
    Vec3 Up,
    Vec3 Right,
    Angle FieldOfView,
    float NearPlane,
    float FarPlane,
    Vec4 Viewport,
    bool IsOrthographic)
{
    /// <summary>The main camera of the world the script runs in.</summary>
    /// <exception cref="PlasmaException">The world is not rendered (a server, a headless run, no camera yet).</exception>
    public static Camera Main => TryGetMain(out Camera camera)
        ? camera
        : throw new PlasmaException("The world has no main camera: it is not rendered, or no camera is active yet.", (int)NativeCallStatus.Unsupported);

    /// <summary>The main camera, when the world is rendered.</summary>
    public static unsafe bool TryGetMain(out Camera camera)
    {
        SceneCameraInfo info;
        NativeCallStatus status = SceneApi.Require().GetMainCamera(&info);
        if (status == NativeCallStatus.Unsupported)
        {
            camera = default;
            return false;
        }

        SceneApi.ThrowIfFailed(status, "Reading the main camera");
        camera = new Camera(info.Position, info.Forward, info.Up, info.Right, Angle.FromRadians(info.FovY),
            info.NearPlane, info.FarPlane, info.Viewport, info.Orthographic != 0);
        return true;
    }

    /// <summary>The ray from the camera through a screen position in pixels, e.g. the mouse.</summary>
    public static unsafe bool TryScreenToRay(Vec2 screenPosition, out Ray ray)
    {
        Vec3 start, direction;
        NativeCallStatus status = SceneApi.Require().ScreenToRay(screenPosition.X, screenPosition.Y, (float*)&start, (float*)&direction);
        if (status == NativeCallStatus.Unsupported)
        {
            ray = default;
            return false;
        }

        SceneApi.ThrowIfFailed(status, "Computing a picking ray");
        ray = new Ray(start, direction);
        return true;
    }

    /// <summary>Where a world position appears on screen: x and y in pixels, z the depth. False when it is behind the camera.</summary>
    public static unsafe bool TryWorldToScreen(Vec3 worldPosition, out Vec3 screenPosition)
    {
        Vec3 screen;
        NativeCallStatus status = SceneApi.Require().WorldToScreen((float*)&worldPosition, (float*)&screen);

        // Unsupported: nothing is rendered. InvalidValue: the point is behind the camera.
        if (status is NativeCallStatus.Unsupported or NativeCallStatus.InvalidValue)
        {
            screenPosition = default;
            return false;
        }

        SceneApi.ThrowIfFailed(status, "Projecting to the screen");
        screenPosition = screen;
        return true;
    }

    /// <summary>The ray through a screen position; throws when the world is not rendered.</summary>
    public static Ray ScreenToRay(Vec2 screenPosition) => TryScreenToRay(screenPosition, out Ray ray)
        ? ray
        : throw new PlasmaException("The world has no main camera to cast a ray from.", (int)NativeCallStatus.Unsupported);

    /// <summary>Width divided by height of the viewport.</summary>
    public float AspectRatio => Viewport.W > 0f ? Viewport.Z / Viewport.W : 1f;
}
