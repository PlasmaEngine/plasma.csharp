using System.Runtime.InteropServices;

namespace Plasma;

/// <summary>Small numeric helpers that games reach for every frame.</summary>
public static class MathUtil
{
    public static float Clamp(float value, float min, float max) => value < min ? min : value > max ? max : value;
    public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;

    /// <summary>Clamps to [0, 1].</summary>
    public static float Saturate(float value) => Clamp(value, 0f, 1f);

    public static float Lerp(float from, float to, float t) => from + (to - from) * t;

    /// <summary>Where <paramref name="value"/> lies between <paramref name="from"/> and <paramref name="to"/>, as 0..1 (unclamped).</summary>
    public static float InverseLerp(float from, float to, float value) =>
        MathF.Abs(to - from) > float.Epsilon ? (value - from) / (to - from) : 0f;

    /// <summary>Maps <paramref name="value"/> from one range onto another (unclamped).</summary>
    public static float Remap(float value, float fromMin, float fromMax, float toMin, float toMax) =>
        Lerp(toMin, toMax, InverseLerp(fromMin, fromMax, value));

    /// <summary>Hermite interpolation: 0 below <paramref name="edge0"/>, 1 above <paramref name="edge1"/>, smooth between.</summary>
    public static float SmoothStep(float edge0, float edge1, float value)
    {
        float t = Saturate(InverseLerp(edge0, edge1, value));
        return t * t * (3f - 2f * t);
    }

    /// <summary>Moves <paramref name="current"/> towards <paramref name="target"/> by at most <paramref name="maxDelta"/>.</summary>
    public static float MoveTowards(float current, float target, float maxDelta) =>
        MathF.Abs(target - current) <= maxDelta ? target : current + MathF.Sign(target - current) * maxDelta;

    /// <summary>Moves a point towards <paramref name="target"/> by at most <paramref name="maxDistance"/>.</summary>
    public static Vec3 MoveTowards(Vec3 current, Vec3 target, float maxDistance)
    {
        Vec3 delta = target - current;
        float distance = delta.Length;
        return distance <= maxDistance || distance <= float.Epsilon ? target : current + delta / distance * maxDistance;
    }

    /// <summary>
    /// Follows <paramref name="target"/> like a critically damped spring: fast at first, settling without
    /// overshoot in about <paramref name="smoothTime"/> seconds. Keep <paramref name="velocity"/> between calls.
    /// </summary>
    public static float SmoothDamp(float current, float target, ref float velocity, float smoothTime, float deltaTime, float maxSpeed = float.PositiveInfinity)
    {
        smoothTime = MathF.Max(0.0001f, smoothTime);
        float omega = 2f / smoothTime;
        float x = omega * deltaTime;
        float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);

        float change = current - target;
        float maxChange = maxSpeed * smoothTime;
        change = Clamp(change, -maxChange, maxChange);
        float adjustedTarget = current - change;

        float temp = (velocity + omega * change) * deltaTime;
        velocity = (velocity - omega * temp) * decay;
        float result = adjustedTarget + (change + temp) * decay;

        // Do not overshoot the original target.
        if ((target - current > 0f) == (result > target))
        {
            result = target;
            velocity = deltaTime > 0f ? (result - target) / deltaTime : 0f;
        }

        return result;
    }

    /// <summary><see cref="SmoothDamp(float, float, ref float, float, float, float)"/> for points.</summary>
    public static Vec3 SmoothDamp(Vec3 current, Vec3 target, ref Vec3 velocity, float smoothTime, float deltaTime, float maxSpeed = float.PositiveInfinity)
    {
        float vx = velocity.X, vy = velocity.Y, vz = velocity.Z;
        var result = new Vec3(
            SmoothDamp(current.X, target.X, ref vx, smoothTime, deltaTime, maxSpeed),
            SmoothDamp(current.Y, target.Y, ref vy, smoothTime, deltaTime, maxSpeed),
            SmoothDamp(current.Z, target.Z, ref vz, smoothTime, deltaTime, maxSpeed));
        velocity = new Vec3(vx, vy, vz);
        return result;
    }

    /// <summary>Whether two numbers are equal within <paramref name="epsilon"/>.</summary>
    public static bool Approximately(float a, float b, float epsilon = 1e-5f) => MathF.Abs(a - b) <= epsilon;

    /// <summary>Whether two points are equal within <paramref name="epsilon"/> on every axis.</summary>
    public static bool Approximately(Vec3 a, Vec3 b, float epsilon = 1e-5f) =>
        Approximately(a.X, b.X, epsilon) && Approximately(a.Y, b.Y, epsilon) && Approximately(a.Z, b.Z, epsilon);

    /// <summary>Wraps an angle into (-180, 180] degrees.</summary>
    public static float WrapDegrees(float degrees)
    {
        degrees %= 360f;
        if (degrees > 180f)
            degrees -= 360f;
        else if (degrees <= -180f)
            degrees += 360f;
        return degrees;
    }
}

public readonly partial record struct Quat
{
    /// <summary>
    /// A rotation from Euler angles in degrees, as the editor shows them: <paramref name="x"/> rolls around X,
    /// <paramref name="y"/> pitches around Y, <paramref name="z"/> yaws around Z, applied yaw first, then pitch, then roll.
    /// </summary>
    public static Quat FromEulerDegrees(float x, float y, float z) =>
        FromEuler(Angle.FromDegrees(x), Angle.FromDegrees(y), Angle.FromDegrees(z));

    /// <summary>A rotation from Euler angles; see <see cref="FromEulerDegrees"/> for the convention.</summary>
    public static Quat FromEuler(Angle x, Angle y, Angle z)
    {
        double cy = Math.Cos(z.Radians * 0.5), sy = Math.Sin(z.Radians * 0.5);
        double cp = Math.Cos(y.Radians * 0.5), sp = Math.Sin(y.Radians * 0.5);
        double cr = Math.Cos(x.Radians * 0.5), sr = Math.Sin(x.Radians * 0.5);
        return new Quat(
            (float)(cy * cp * sr - sy * sp * cr),
            (float)(cy * sp * cr + sy * cp * sr),
            (float)(sy * cp * cr - cy * sp * sr),
            (float)(cy * cp * cr + sy * sp * sr));
    }

    /// <summary>The Euler angles in degrees (roll X, pitch Y, yaw Z), matching <see cref="FromEulerDegrees"/>.</summary>
    public Vec3 GetEulerDegrees()
    {
        const double threshold = 0.4999995;
        double test = W * Y - Z * X;
        double roll, pitch, yaw;
        if (test > threshold)
        {
            yaw = -2.0 * Math.Atan2(X, W);
            pitch = Math.PI / 2;
            roll = 0;
        }
        else if (test < -threshold)
        {
            yaw = 2.0 * Math.Atan2(X, W);
            pitch = -Math.PI / 2;
            roll = 0;
        }
        else
        {
            yaw = Math.Atan2(2.0 * (W * Z + X * Y), 1.0 - 2.0 * (Y * Y + Z * Z));
            pitch = Math.Asin(2.0 * test);
            roll = Math.Atan2(2.0 * (W * X + Y * Z), 1.0 - 2.0 * (X * X + Y * Y));
        }

        const double toDegrees = 180.0 / Math.PI;
        return new Vec3((float)(roll * toDegrees), (float)(pitch * toDegrees), (float)(yaw * toDegrees));
    }

    /// <summary>A rotation that turns the forward axis (+X) towards <paramref name="forward"/>, keeping
    /// <paramref name="up"/> (default +Z) as close to up as possible.</summary>
    public static Quat LookRotation(Vec3 forward, Vec3 up = default)
    {
        Vec3 f = forward.GetNormalized();
        if (f.LengthSquared <= VectorLimits.ZeroLengthSquared)
            return Identity;

        Vec3 u = up.LengthSquared > VectorLimits.ZeroLengthSquared ? up.GetNormalized() : Vec3.AxisZ;
        Vec3 right = Vec3.Cross(u, f);
        if (right.LengthSquared < 1e-8f)
            right = Vec3.Cross(MathF.Abs(f.Z) < 0.9f ? Vec3.AxisZ : Vec3.AxisX, f);
        right = right.GetNormalized();
        Vec3 trueUp = Vec3.Cross(f, right);

        // Columns are the rotated axes: X = forward, Y = right, Z = up.
        return Mat3.FromColumns(f, right, trueUp).ToQuat();
    }
}

/// <summary>A 3x3 matrix, column-major like the engine's <c>plMat3</c>. Mostly rotation and scale.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Mat3(
    float C0R0, float C0R1, float C0R2,
    float C1R0, float C1R1, float C1R2,
    float C2R0, float C2R1, float C2R2)
{
    public static Mat3 Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public static Mat3 FromColumns(Vec3 column0, Vec3 column1, Vec3 column2) => new(
        column0.X, column0.Y, column0.Z,
        column1.X, column1.Y, column1.Z,
        column2.X, column2.Y, column2.Z);

    public static Mat3 FromScale(Vec3 scale) => new(scale.X, 0, 0, 0, scale.Y, 0, 0, 0, scale.Z);

    public static Mat3 FromRotation(Quat rotation) =>
        FromColumns(rotation * Vec3.AxisX, rotation * Vec3.AxisY, rotation * Vec3.AxisZ);

    /// <summary>The element in <paramref name="row"/> and <paramref name="column"/>, both 0..2.</summary>
    public float this[int row, int column] => (column * 3 + row) switch
    {
        0 => C0R0, 1 => C0R1, 2 => C0R2,
        3 => C1R0, 4 => C1R1, 5 => C1R2,
        6 => C2R0, 7 => C2R1, 8 => C2R2,
        _ => throw new ArgumentOutOfRangeException(nameof(row)),
    };

    public Vec3 GetColumn(int column) => new(this[0, column], this[1, column], this[2, column]);
    public Vec3 GetRow(int row) => new(this[row, 0], this[row, 1], this[row, 2]);

    public Mat3 GetTranspose() => new(C0R0, C1R0, C2R0, C0R1, C1R1, C2R1, C0R2, C1R2, C2R2);

    public float GetDeterminant() =>
        C0R0 * (C1R1 * C2R2 - C2R1 * C1R2) -
        C1R0 * (C0R1 * C2R2 - C2R1 * C0R2) +
        C2R0 * (C0R1 * C1R2 - C1R1 * C0R2);

    /// <summary>The inverse, or identity when the matrix cannot be inverted.</summary>
    public Mat3 GetInverse()
    {
        float det = GetDeterminant();
        if (MathF.Abs(det) <= 1e-12f)
            return Identity;

        float inv = 1f / det;
        return new Mat3(
            (C1R1 * C2R2 - C2R1 * C1R2) * inv,
            (C2R1 * C0R2 - C0R1 * C2R2) * inv,
            (C0R1 * C1R2 - C1R1 * C0R2) * inv,
            (C2R0 * C1R2 - C1R0 * C2R2) * inv,
            (C0R0 * C2R2 - C2R0 * C0R2) * inv,
            (C1R0 * C0R2 - C0R0 * C1R2) * inv,
            (C1R0 * C2R1 - C2R0 * C1R1) * inv,
            (C2R0 * C0R1 - C0R0 * C2R1) * inv,
            (C0R0 * C1R1 - C1R0 * C0R1) * inv);
    }

    /// <summary>The rotation of a matrix without shear; scale is removed first.</summary>
    public Quat ToQuat()
    {
        Vec3 c0 = GetColumn(0).GetNormalized(), c1 = GetColumn(1).GetNormalized(), c2 = GetColumn(2).GetNormalized();
        float m00 = c0.X, m10 = c0.Y, m20 = c0.Z;
        float m01 = c1.X, m11 = c1.Y, m21 = c1.Z;
        float m02 = c2.X, m12 = c2.Y, m22 = c2.Z;

        float trace = m00 + m11 + m22;
        if (trace > 0f)
        {
            float s = MathF.Sqrt(trace + 1f) * 2f;
            return new Quat((m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, 0.25f * s).GetNormalized();
        }

        if (m00 > m11 && m00 > m22)
        {
            float s = MathF.Sqrt(1f + m00 - m11 - m22) * 2f;
            return new Quat(0.25f * s, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s).GetNormalized();
        }

        if (m11 > m22)
        {
            float s = MathF.Sqrt(1f + m11 - m00 - m22) * 2f;
            return new Quat((m01 + m10) / s, 0.25f * s, (m12 + m21) / s, (m02 - m20) / s).GetNormalized();
        }

        {
            float s = MathF.Sqrt(1f + m22 - m00 - m11) * 2f;
            return new Quat((m02 + m20) / s, (m12 + m21) / s, 0.25f * s, (m10 - m01) / s).GetNormalized();
        }
    }

    public static Vec3 operator *(Mat3 m, Vec3 v) => new(
        m.C0R0 * v.X + m.C1R0 * v.Y + m.C2R0 * v.Z,
        m.C0R1 * v.X + m.C1R1 * v.Y + m.C2R1 * v.Z,
        m.C0R2 * v.X + m.C1R2 * v.Y + m.C2R2 * v.Z);

    public static Mat3 operator *(Mat3 a, Mat3 b) => FromColumns(a * b.GetColumn(0), a * b.GetColumn(1), a * b.GetColumn(2));
}

/// <summary>A 4x4 matrix, column-major like the engine's <c>plMat4</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Mat4(Vec4 Column0, Vec4 Column1, Vec4 Column2, Vec4 Column3)
{
    public static Mat4 Identity => new(new Vec4(1, 0, 0, 0), new Vec4(0, 1, 0, 0), new Vec4(0, 0, 1, 0), new Vec4(0, 0, 0, 1));

    /// <summary>The matrix of a transform: scale, then rotation, then translation.</summary>
    public static Mat4 FromTransform(Transform transform)
    {
        Vec3 x = transform.Rotation * Vec3.AxisX * transform.Scale.X;
        Vec3 y = transform.Rotation * Vec3.AxisY * transform.Scale.Y;
        Vec3 z = transform.Rotation * Vec3.AxisZ * transform.Scale.Z;
        Vec3 t = transform.Position;
        return new Mat4(new Vec4(x.X, x.Y, x.Z, 0), new Vec4(y.X, y.Y, y.Z, 0), new Vec4(z.X, z.Y, z.Z, 0), new Vec4(t.X, t.Y, t.Z, 1));
    }

    public static Mat4 FromTranslation(Vec3 translation) =>
        Identity with { Column3 = new Vec4(translation.X, translation.Y, translation.Z, 1) };

    public Vec3 Translation => new(Column3.X, Column3.Y, Column3.Z);

    /// <summary>The element in <paramref name="row"/> and <paramref name="column"/>, both 0..3.</summary>
    public float this[int row, int column]
    {
        get
        {
            Vec4 c = column switch
            {
                0 => Column0, 1 => Column1, 2 => Column2, 3 => Column3,
                _ => throw new ArgumentOutOfRangeException(nameof(column)),
            };
            return row switch
            {
                0 => c.X, 1 => c.Y, 2 => c.Z, 3 => c.W,
                _ => throw new ArgumentOutOfRangeException(nameof(row)),
            };
        }
    }

    public Vec4 GetRow(int row) => new(this[row, 0], this[row, 1], this[row, 2], this[row, 3]);

    public Mat4 GetTranspose() => new(GetRow(0), GetRow(1), GetRow(2), GetRow(3));

    /// <summary>A point through the full matrix, including translation (w = 1, no perspective divide).</summary>
    public Vec3 TransformPosition(Vec3 p)
    {
        Vec4 r = this * new Vec4(p.X, p.Y, p.Z, 1);
        return new Vec3(r.X, r.Y, r.Z);
    }

    /// <summary>A direction through the matrix, without translation (w = 0).</summary>
    public Vec3 TransformDirection(Vec3 d)
    {
        Vec4 r = this * new Vec4(d.X, d.Y, d.Z, 0);
        return new Vec3(r.X, r.Y, r.Z);
    }

    /// <summary>The inverse, or identity when the matrix cannot be inverted.</summary>
    public Mat4 GetInverse()
    {
        System.Numerics.Matrix4x4 m = ToNumerics(this);
        return System.Numerics.Matrix4x4.Invert(m, out System.Numerics.Matrix4x4 inverse) ? FromNumerics(inverse) : Identity;
    }

    public static Vec4 operator *(Mat4 m, Vec4 v) =>
        m.Column0 * v.X + m.Column1 * v.Y + m.Column2 * v.Z + m.Column3 * v.W;

    public static Mat4 operator *(Mat4 a, Mat4 b) => new(a * b.Column0, a * b.Column1, a * b.Column2, a * b.Column3);

    // System.Numerics is row-vector: its rows are our columns.
    private static System.Numerics.Matrix4x4 ToNumerics(Mat4 m) => new(
        m.Column0.X, m.Column0.Y, m.Column0.Z, m.Column0.W,
        m.Column1.X, m.Column1.Y, m.Column1.Z, m.Column1.W,
        m.Column2.X, m.Column2.Y, m.Column2.Z, m.Column2.W,
        m.Column3.X, m.Column3.Y, m.Column3.Z, m.Column3.W);

    private static Mat4 FromNumerics(System.Numerics.Matrix4x4 m) => new(
        new Vec4(m.M11, m.M12, m.M13, m.M14),
        new Vec4(m.M21, m.M22, m.M23, m.M24),
        new Vec4(m.M31, m.M32, m.M33, m.M34),
        new Vec4(m.M41, m.M42, m.M43, m.M44));
}

/// <summary>An engine <c>plUuid</c>: asset and object GUIDs as the engine stores them.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Uuid(ulong High, ulong Low)
{
    public bool IsValid => High != 0 || Low != 0;
    public override string ToString() => $"{High:X16}{Low:X16}";
}

/// <summary>An axis-aligned box.</summary>
public readonly record struct BoundingBox(Vec3 Min, Vec3 Max)
{
    public static BoundingBox FromCenterAndHalfExtents(Vec3 center, Vec3 halfExtents) => new(center - halfExtents, center + halfExtents);

    /// <summary>The smallest box around all <paramref name="points"/>; an empty span gives a zero box.</summary>
    public static BoundingBox FromPoints(ReadOnlySpan<Vec3> points)
    {
        if (points.IsEmpty)
            return default;

        Vec3 min = points[0], max = points[0];
        foreach (Vec3 p in points[1..])
        {
            min = Vec3.Min(min, p);
            max = Vec3.Max(max, p);
        }

        return new BoundingBox(min, max);
    }

    public Vec3 Center => (Min + Max) * 0.5f;
    public Vec3 HalfExtents => (Max - Min) * 0.5f;
    public Vec3 Size => Max - Min;

    public bool Contains(Vec3 point) =>
        point.X >= Min.X && point.Y >= Min.Y && point.Z >= Min.Z &&
        point.X <= Max.X && point.Y <= Max.Y && point.Z <= Max.Z;

    public bool Overlaps(BoundingBox other) =>
        Min.X <= other.Max.X && Max.X >= other.Min.X &&
        Min.Y <= other.Max.Y && Max.Y >= other.Min.Y &&
        Min.Z <= other.Max.Z && Max.Z >= other.Min.Z;

    public BoundingBox Encapsulate(Vec3 point) => new(Vec3.Min(Min, point), Vec3.Max(Max, point));
    public BoundingBox Encapsulate(BoundingBox other) => new(Vec3.Min(Min, other.Min), Vec3.Max(Max, other.Max));
    public BoundingBox Grow(float amount) => new(Min - Vec3.One * amount, Max + Vec3.One * amount);

    /// <summary>The point inside the box nearest to <paramref name="point"/>.</summary>
    public Vec3 ClosestPoint(Vec3 point) => Vec3.Max(Min, Vec3.Min(Max, point));
}

/// <summary>A sphere.</summary>
public readonly record struct BoundingSphere(Vec3 Center, float Radius)
{
    public bool Contains(Vec3 point) => Vec3.DistanceSquared(Center, point) <= Radius * Radius;

    public bool Overlaps(BoundingSphere other)
    {
        float radii = Radius + other.Radius;
        return Vec3.DistanceSquared(Center, other.Center) <= radii * radii;
    }

    public bool Overlaps(BoundingBox box) => Vec3.DistanceSquared(box.ClosestPoint(Center), Center) <= Radius * Radius;

    public BoundingBox GetBox() => BoundingBox.FromCenterAndHalfExtents(Center, Vec3.One * Radius);
}

/// <summary>A plane: the points p with <c>Dot(Normal, p) == Distance</c>.</summary>
public readonly record struct Plane(Vec3 Normal, float Distance)
{
    public static Plane FromNormalAndPoint(Vec3 normal, Vec3 point)
    {
        Vec3 n = normal.GetNormalized();
        return new Plane(n, Vec3.Dot(n, point));
    }

    /// <summary>The plane through three points, facing the side from which they wind counter-clockwise.</summary>
    public static Plane FromPoints(Vec3 a, Vec3 b, Vec3 c) => FromNormalAndPoint(Vec3.Cross(b - a, c - a), a);

    /// <summary>Positive in front of the plane, negative behind it.</summary>
    public float GetDistanceTo(Vec3 point) => Vec3.Dot(Normal, point) - Distance;

    public Vec3 ProjectPoint(Vec3 point) => point - Normal * GetDistanceTo(point);

    /// <summary>Where <paramref name="ray"/> crosses the plane, if it does in front of its origin.</summary>
    public bool Raycast(Ray ray, out float distance)
    {
        float denominator = Vec3.Dot(Normal, ray.Direction);
        if (MathF.Abs(denominator) <= 1e-8f)
        {
            distance = 0f;
            return false;
        }

        distance = (Distance - Vec3.Dot(Normal, ray.Origin)) / denominator;
        return distance >= 0f;
    }
}

/// <summary>A half-line: an origin and a direction (normalized on construction).</summary>
public readonly record struct Ray
{
    public Ray(Vec3 origin, Vec3 direction)
    {
        Origin = origin;
        Direction = direction.GetNormalized();
    }

    public Vec3 Origin { get; }
    public Vec3 Direction { get; }

    /// <summary>The point <paramref name="distance"/> along the ray.</summary>
    public Vec3 GetPoint(float distance) => Origin + Direction * distance;
}
