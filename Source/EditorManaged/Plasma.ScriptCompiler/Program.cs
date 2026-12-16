using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.ComponentModel;

namespace Plasma.ScriptCompiler;

/// Evaluator is one of Evaluators: "sdk", "bundled" or "auto". The client resolves "auto" before sending, and fills in
/// SdkVersion and SdkHost (the dotnet launcher) for "sdk". Forced records a PLASMA_CSHARP_COMPILER override. Release is
/// a project export: always the bundled compiler, whatever is installed and whatever the override says.
internal sealed record BuildRequest(string Project, string Manifest, string Configuration, string Output, string Evaluator = Evaluators.Auto,
    string SdkVersion = "", string SdkHost = "", string Forced = "", bool Release = false, bool EditorScripts = false);
/// CompilerPath is the "C# compiler path: ..." line of the build that produced this response.
internal sealed record BuildResponse(bool Success, string Diagnostics, bool CanFallback = false, string CompilerPath = "");

internal static class Program
{
    private const int ProtocolVersion = 4;
    private static readonly Lazy<string> ToolIdentity = new(() =>
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory).Order(StringComparer.Ordinal))
        {
            if (Path.GetExtension(file) is not (".dll" or ".json")) continue;
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file) + "\0"));
            hash.AppendData(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    });

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "--serve")
                return await Serve(args[1]);
            if (args.Length == 3 && args[0] == "--vendor" && args[1] == "--project")
            {
                try { Console.WriteLine(Vendoring.Vendor(args[2])); return 0; }
                catch (Exception exception) when (exception is NotSupportedException or InvalidDataException or IOException)
                {
                    Console.Error.WriteLine(exception.Message);
                    return 1;
                }
            }
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            bool release = false;
            bool editorScripts = false;
            for (int i = 0; i < args.Length; ++i)
            {
                if (args[i] == "--release") { release = true; continue; }
                if (args[i] == "--editor-scripts") { editorScripts = true; continue; }
                if (i + 1 >= args.Length) throw new ArgumentException($"'{args[i]}' needs a value.");
                values.Add(args[i], args[++i]);
            }
            string evaluator = values.GetValueOrDefault("--evaluator", Evaluators.Auto);
            if (evaluator is not (Evaluators.Sdk or Evaluators.Bundled or Evaluators.Auto))
                throw new ArgumentException($"Unknown --evaluator '{evaluator}'. Use sdk, bundled or auto.");
            string manifest = values.TryGetValue("--manifest", out string? rawManifest) && rawManifest.Length > 0
                ? Path.GetFullPath(rawManifest)
                : string.Empty;
            var request = Resolve(new BuildRequest(Path.GetFullPath(values["--project"]),
                manifest, values["--configuration"], Path.GetFullPath(values["--output"]), evaluator, Release: release, EditorScripts: editorScripts));
            string identity = $"{ProtocolVersion}|{ToolIdentity.Value}|{AppContext.BaseDirectory}|{request.Project}|{request.Configuration}";
            string pipeName = "Plasma.CSharp." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
            BuildResponse response = await Request(pipeName, request);
            Console.Write(response.Diagnostics);
            return response.Success ? 0 : response.CanFallback ? 2 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"C# compiler service failed: {exception.Message}");
            return 2;
        }
    }

    /// Settles "auto" and "sdk" in this client's environment: the server may have been started from another one.
    internal static BuildRequest Resolve(BuildRequest request)
    {
        // A release build has one compiler path. Neither an installed SDK nor the override can change it.
        if (request.Release)
            return request with { Evaluator = Evaluators.Bundled, SdkVersion = string.Empty, SdkHost = string.Empty, Forced = string.Empty };

        // PLASMA_CSHARP_COMPILER=sdk|bundled forces one path for "auto" requests: CI parity runs, reproducing an
        // artist's bundled build on a machine that has the SDK, or stepping around a broken SDK install.
        if (request.Evaluator == Evaluators.Auto && Environment.GetEnvironmentVariable("PLASMA_CSHARP_COMPILER") is { Length: > 0 } forced)
        {
            if (forced is not (Evaluators.Sdk or Evaluators.Bundled))
                throw new ArgumentException($"PLASMA_CSHARP_COMPILER is '{forced}'; use sdk or bundled.");
            request = request with { Evaluator = forced, Forced = forced };
        }
        if (request.Evaluator == Evaluators.Bundled)
            return request;
        SdkInfo? sdk = SdkLocator.Resolve(Path.GetDirectoryName(request.Project)!);
        if (sdk is not null)
            return request with { Evaluator = Evaluators.Sdk, SdkVersion = sdk.Version, SdkHost = sdk.Host };
        if (request.Evaluator == Evaluators.Sdk)
            throw new ProjectNotSupportedException($"The SDK compiler path was requested, but no usable .NET SDK ({SdkLocator.Floor} or a newer 10.0) was found.");
        return request with { Evaluator = Evaluators.Bundled };
    }

    private static async Task<BuildResponse> Request(string name, BuildRequest request)
    {
        for (int attempt = 0; attempt < 2; ++attempt)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(attempt == 0 ? 100 : 15000);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                await writer.WriteLineAsync(JsonSerializer.Serialize(request));
                string result = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(5))
                    ?? throw new IOException("Compiler service disconnected before returning a result.");
                return JsonSerializer.Deserialize<BuildResponse>(result)
                    ?? throw new InvalidDataException("Compiler service returned an invalid response.");
            }
            catch (TimeoutException) when (attempt == 0)
            {
                string server = StageServer();
                if (OperatingSystem.IsWindows())
                {
                    StartDetachedWindows(server, name);
                    continue;
                }
                var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add(server);
                start.ArgumentList.Add("--serve");
                start.ArgumentList.Add(name);
                using var process = Process.Start(start) ?? throw new IOException("Could not start compiler service.");
            }
        }
        throw new IOException("Could not connect to compiler service.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public ushort ShowWindow, ReservedBytes;
        public nint ReservedPointer, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public nint Process, Thread; public uint ProcessId, ThreadId; }
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string? application, StringBuilder command, nint processAttributes,
        nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags,
        nint environment, string? directory, ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
    private static void StartDetachedWindows(string assembly, string pipe)
    {
        // Process.Start on Windows can inherit other inheritable handles in addition to the
        // redirected standard handles. In particular that keeps the native importer's capture
        // pipe alive. This child must inherit no handles at all.
        //
        // The staged server is the tool's own apphost, so no dotnet launcher (and no SDK) is needed. Its copy lives in
        // %TEMP%, away from the runtime beside the package, so hand it this client's runtime through DOTNET_ROOT,
        // which the apphost searches after its relative path. The environment block is inherited.
        string apphost = Path.ChangeExtension(assembly, ".exe");
        if (!File.Exists(apphost))
            throw new FileNotFoundException("The staged C# compiler has no apphost.", apphost);
        Environment.SetEnvironmentVariable("DOTNET_ROOT", RuntimeRoot());
        var command = new StringBuilder($"\"{apphost}\" --serve \"{pipe}\"");
        var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcess(null, command, 0, 0, false, 0x08000000, 0, null, ref startup, out var process))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start the detached C# compiler.");
        CloseHandle(process.Thread); CloseHandle(process.Process);
    }

    /// The root of the .NET install running this process: shared/Microsoft.NETCore.App/&lt;version&gt;/ is three levels below it.
    private static string RuntimeRoot() =>
        Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    private static string StageServer()
    {
        // A service outlives an import. Run an immutable copy so rebuilding/reinstalling the
        // package can replace its tools without waiting for the service's idle timeout.
        string identity = ToolIdentity.Value + "." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppContext.BaseDirectory)))[..12];
        string root = Path.Combine(Path.GetTempPath(), "Plasma", "CSharp", "Compiler", identity);
        using var staging = new Mutex(false, "Plasma.CSharp.Stage." + identity);
        bool acquired;
        try { acquired = staging.WaitOne(TimeSpan.FromSeconds(30)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new TimeoutException("Compiler deployment is busy.");
        try
        {
            Directory.CreateDirectory(root);
            foreach (string source in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(root, Path.GetRelativePath(AppContext.BaseDirectory, source));
                if (File.Exists(target)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { File.Copy(source, temporary); File.Move(temporary, target); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            return Path.Combine(root, Path.GetFileName(typeof(Program).Assembly.Location));
        }
        finally { staging.ReleaseMutex(); }
    }

    private static async Task<int> Serve(string name)
    {
        // Only one server owns a project's compiler state. Concurrent clients queue on the pipe.
        using var owner = new Semaphore(1, 1, name + ".Owner");
        if (!owner.WaitOne(0))
            return 0;
        var session = new CompilerSession();
        try
        {
            while (true)
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                using var idle = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                try { await pipe.WaitForConnectionAsync(idle.Token); }
                catch (OperationCanceledException) { return 0; }
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                try
                {
                    string input = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))
                        ?? throw new InvalidDataException("Empty build request.");
                    var request = JsonSerializer.Deserialize<BuildRequest>(input)
                        ?? throw new InvalidDataException("Invalid build request.");
                    BuildResponse response = session.Build(request);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(response));
                }
                catch (NotSupportedException unsupported)
                {
                    // Not a fault: the project uses something this compiler path cannot build. The message names it,
                    // and the session stays valid for the next request.
                    try { await writer.WriteLineAsync(JsonSerializer.Serialize(new BuildResponse(false, unsupported.Message + "\n", CanFallback: true))); }
                    catch (IOException) { }
                    session.Dispose();
                    session = new CompilerSession();
                }
                catch (Exception exception)
                {
                    try { await writer.WriteLineAsync(JsonSerializer.Serialize(new BuildResponse(false, exception + "\n", CanFallback: true))); }
                    catch (IOException) { }
                    session.Dispose();
                    session = new CompilerSession();
                }
            }
        }
        finally { session.Dispose(); owner.Release(); }
    }
}
