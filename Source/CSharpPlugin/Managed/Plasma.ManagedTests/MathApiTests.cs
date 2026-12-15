namespace Plasma.ManagedTests;

/// <summary>The gameplay maths added in 1.7.0: Euler angles, look rotations, Mat3/Mat4, smoothing and bounds.</summary>
public sealed class MathApiTests
{
    private static void Near(Vec3 expected, Vec3 actual, float tolerance = 1e-4f) =>
        Assert.True(Vec3.Distance(expected, actual) < tolerance, $"Expected {expected}, got {actual}.");

    [Theory]
    [InlineData(0f, 0f, 90f)]
    [InlineData(30f, -20f, 135f)]
    [InlineData(-45f, 10f, -60f)]
    public void EulerAnglesRoundTrip(float x, float y, float z)
    {
        Near(new Vec3(x, y, z), Quat.FromEulerDegrees(x, y, z).GetEulerDegrees(), 1e-3f);
    }

    [Fact]
    public void EulerYawTurnsForwardTowardsRight()
    {
        // Engine axes: X forward, Y right, Z up. A 90 degree yaw about Z turns X into Y.
        Near(Vec3.AxisY, Quat.FromEulerDegrees(0, 0, 90) * Vec3.AxisX);

        // Yaw is applied first, then pitch: matches composing the axis rotations.
        Quat composed = Quat.FromAxisAngle(Vec3.AxisZ, Angle.FromDegrees(40)) * Quat.FromAxisAngle(Vec3.AxisY, Angle.FromDegrees(25));
        Near(composed * Vec3.AxisX, Quat.FromEulerDegrees(0, 25, 40) * Vec3.AxisX);
    }

    [Fact]
    public void LookRotationPointsForwardAndKeepsUp()
    {
        Vec3 target = new Vec3(1, 1, 0).GetNormalized();
        Quat look = Quat.LookRotation(target);

        Near(target, look * Vec3.AxisX);
        Near(Vec3.AxisZ, look * Vec3.AxisZ);
        Assert.Equal(Quat.Identity, Quat.LookRotation(Vec3.Zero));
    }

    [Fact]
    public void Mat3MatchesTheQuaternionItCameFrom()
    {
        Quat rotation = Quat.FromEulerDegrees(10, 20, 30);
        Mat3 matrix = Mat3.FromRotation(rotation);
        Vec3 point = new(1, -2, 3);

        Near(rotation * point, matrix * point);
        Near(point, matrix.GetInverse() * (matrix * point));
        Assert.Equal(1f, matrix.GetDeterminant(), 4);
        Near(rotation * Vec3.AxisX, matrix.ToQuat() * Vec3.AxisX);
        Assert.Equal(matrix.GetTranspose()[0, 1], matrix[1, 0]);
    }

    [Fact]
    public void Mat4TransformsLikeTheTransform()
    {
        var transform = new Transform(new Vec3(5, 0, -1), Quat.FromEulerDegrees(0, 0, 90), new Vec3(2, 2, 2));
        Mat4 matrix = Mat4.FromTransform(transform);

        Near(new Vec3(5, 2, -1), matrix.TransformPosition(Vec3.AxisX));
        Near(new Vec3(0, 2, 0), matrix.TransformDirection(Vec3.AxisX));
        Near(Vec3.AxisX, matrix.GetInverse().TransformPosition(matrix.TransformPosition(Vec3.AxisX)));
        Near(new Vec3(5, 0, -1), matrix.Translation);
    }

    [Fact]
    public void SmoothDampSettlesWithoutOvershoot()
    {
        float value = 0f;
        float velocity = 0f;
        for (int frame = 0; frame < 600; ++frame)
        {
            value = MathUtil.SmoothDamp(value, 10f, ref velocity, 0.3f, 1f / 60f);
            Assert.True(value <= 10f + 1e-4f);
        }

        Assert.Equal(10f, value, 3);
        Assert.Equal(4f, MathUtil.MoveTowards(3f, 10f, 1f));
        Assert.Equal(0.25f, MathUtil.InverseLerp(0f, 8f, 2f));
        Assert.Equal(-170f, MathUtil.WrapDegrees(190f));
    }

    [Fact]
    public void BoundsPlanesAndRays()
    {
        BoundingBox box = BoundingBox.FromPoints([new Vec3(-1, -2, 0), new Vec3(3, 2, 4)]);
        Assert.Equal(new Vec3(1, 0, 2), box.Center);
        Assert.True(box.Contains(new Vec3(0, 0, 1)));
        Assert.False(box.Contains(new Vec3(4, 0, 1)));

        var sphere = new BoundingSphere(new Vec3(5, 0, 2), 2.5f);
        Assert.True(sphere.Overlaps(box));
        Assert.False(new BoundingSphere(new Vec3(10, 0, 2), 1f).Overlaps(box));

        Plane ground = Plane.FromNormalAndPoint(Vec3.AxisZ, new Vec3(0, 0, 1));
        Assert.Equal(2f, ground.GetDistanceTo(new Vec3(7, 7, 3)), 5);
        Assert.True(ground.Raycast(new Ray(new Vec3(0, 0, 5), new Vec3(0, 0, -2)), out float distance));
        Assert.Equal(4f, distance, 5);
    }
}
