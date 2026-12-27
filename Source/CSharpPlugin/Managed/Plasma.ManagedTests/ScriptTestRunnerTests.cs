using System.Runtime.Loader;
using System.Text.Json;
using Plasma.ScriptInspector;
using PlasmaTest = Plasma.Testing.PlasmaTestAttribute;

namespace Plasma.ManagedTests;

public sealed class ScriptTestRunnerTests
{
    [Fact]
    public async Task ReportsDelayedFailuresAndInvalidDeclarationsWithoutSkippingTheNextTest()
    {
        var (exitCode, tests) = await RunAsync(typeof(ScriptTestRunnerTests));
        Assert.Equal(3, exitCode);
        Assert.True(tests["InspectorCases.CompletedTask"].GetProperty("passed").GetBoolean());
        Assert.True(tests["InspectorCases.CompletedValueTask"].GetProperty("passed").GetBoolean());
        Assert.True(tests["InspectorCases.SyncAfterFailures"].GetProperty("passed").GetBoolean());

        void Failed(string method, string message)
        {
            JsonElement row = tests["InspectorCases." + method];
            Assert.False(row.GetProperty("passed").GetBoolean());
            Assert.Contains(message, row.GetProperty("message").GetString()!);
        }

        Failed("DelayedTask", "task assertion");
        Failed("DelayedValueTask", "value task assertion");
        Failed("AlreadyFaulted", "faulted task");
        Failed("Cancelled", "TaskCanceledException");
        Failed("SyncAssertion", "synchronous assertion");
        Failed("AsyncVoid", "async void");
        Failed("Generic", "non-generic");
        Failed("HasParameter", "no parameters");
        Failed("NullTask", "null Task");
        Failed("ReturnsValue", "void, Task or ValueTask");
    }

    [Fact]
    public async Task SuccessfulGameTestsStillReturnZero()
    {
        var (exitCode, tests) = await RunAsync(typeof(Plasma.ScriptTestGame.BeaconTests));
        Assert.Equal(0, exitCode);
        Assert.True(tests["BeaconTests.SpeedMessageDefaults"].GetProperty("passed").GetBoolean());
    }

    private static async Task<(int ExitCode, Dictionary<string, JsonElement> Tests)> RunAsync(Type fixture)
    {
        string output = Path.GetTempFileName();
        try
        {
            int exitCode = await TestRunner.RunAsync(fixture.Assembly.Location, output,
                static path => new AssemblyLoadContext(path, isCollectible: true));
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(output));
            var tests = document.RootElement.GetProperty("tests").EnumerateArray()
                .ToDictionary(row => row.GetProperty("name").GetString()!, row => row.Clone());
            return (exitCode, tests);
        }
        finally
        {
            File.Delete(output);
        }
    }
}

internal static class InspectorCases
{
    [PlasmaTest] private static async Task CompletedTask() => await Task.Yield();
    [PlasmaTest] private static async ValueTask CompletedValueTask() => await Task.Yield();
    [PlasmaTest] private static Task AlreadyFaulted() => Task.FromException(new InvalidOperationException("faulted task"));
    [PlasmaTest] private static Task Cancelled() => Task.FromCanceled(new CancellationToken(canceled: true));
    [PlasmaTest] private static async void AsyncVoid() => await Task.Yield();
    [PlasmaTest] private static void Generic<T>() { }
    [PlasmaTest] private static void HasParameter(int value) { }
    [PlasmaTest] private static Task NullTask() => null!;
    [PlasmaTest] private static bool ReturnsValue() => false;
    [PlasmaTest] private static void SyncAssertion() => Plasma.Testing.Assert.Fail("synchronous assertion");
    [PlasmaTest] private static void SyncAfterFailures() { }

    [PlasmaTest]
    private static async Task DelayedTask()
    {
        await Task.Yield();
        Plasma.Testing.Assert.Fail("task assertion");
    }

    [PlasmaTest]
    private static async ValueTask DelayedValueTask()
    {
        await Task.Yield();
        Plasma.Testing.Assert.Fail("value task assertion");
    }
}
