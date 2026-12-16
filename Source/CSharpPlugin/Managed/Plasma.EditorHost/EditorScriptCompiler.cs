using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Plasma.EditorApi;

namespace Plasma.EditorHost;

public sealed record CompileResult(
    bool Success,
    string AssemblyPath,
    uint ElapsedMs,
    bool UsedBundledCompiler,
    string RawDiagnostics);

/// Generates EditorScripts.csproj (for projects and packages) and invokes the persistent
/// Plasma.ScriptCompiler sidecar (SDK-first with zero-SDK bundled Roslyn fallback).
public static partial class EditorScriptCompiler
{
    [GeneratedRegex(@"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\):\s*(?<sev>error|warning)\s+(?<code>[A-Za-z0-9]+):\s*(?<msg>.+)$", RegexOptions.Compiled)]
    private static partial Regex DiagnosticLineRegex();

    public static string FindPayloadRoot()
    {
        // Plasma.EditorHost.dll lives in <payloadRoot>/CSharp/Editor/ (or bin output in tests).
        string baseDir = Path.GetDirectoryName(typeof(EditorScriptCompiler).Assembly.Location)
            ?? AppContext.BaseDirectory;

        DirectoryInfo? dir = new(baseDir);
        for (int i = 0; i < 5 && dir != null; ++i, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CSharp", "Tools", "Plasma.ScriptCompiler.exe")) ||
                File.Exists(Path.Combine(dir.FullName, "CSharp", "Tools", "Plasma.ScriptCompiler.dll")))
                return dir.FullName;
        }
        return baseDir;
    }

    public static string FindEditorApiDll()
    {
        string loc = typeof(EditorContext).Assembly.Location;
        if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
            return Path.GetFullPath(loc);

        string candidate = Path.Combine(FindPayloadRoot(), "CSharp", "Editor", "Plasma.EditorApi.dll");
        return Path.GetFullPath(candidate);
    }

    public static string EnsureProjectCsproj(
        string editorScriptsDir,
        string assemblyName,
        IReadOnlyList<string> dependencyDllPaths,
        bool useExplicitSourceGlobs = false,
        string? explicitSourceRoot = null)
    {
        Directory.CreateDirectory(editorScriptsDir);
        string csprojPath = Path.Combine(editorScriptsDir, assemblyName + ".csproj");

        string editorApiDll = FindEditorApiDll();
        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <TargetFramework>net10.0</TargetFramework>");
        sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine($"    <AssemblyName>{SecurityElement.Escape(assemblyName)}</AssemblyName>");
        sb.AppendLine("    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>");
        if (useExplicitSourceGlobs)
            sb.AppendLine("    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        sb.AppendLine($"    <Reference Include=\"Plasma.EditorApi\">");
        sb.AppendLine($"      <HintPath>{SecurityElement.Escape(editorApiDll)}</HintPath>");
        sb.AppendLine("      <Private>false</Private>");
        sb.AppendLine("    </Reference>");

        foreach (string dep in dependencyDllPaths)
        {
            if (string.IsNullOrEmpty(dep) || !File.Exists(dep))
                continue;
            string refName = Path.GetFileNameWithoutExtension(dep);
            sb.AppendLine($"    <Reference Include=\"{SecurityElement.Escape(refName)}\">");
            sb.AppendLine($"      <HintPath>{SecurityElement.Escape(Path.GetFullPath(dep))}</HintPath>");
            sb.AppendLine("      <Private>false</Private>");
            sb.AppendLine("    </Reference>");
        }
        sb.AppendLine("  </ItemGroup>");

        if (useExplicitSourceGlobs && !string.IsNullOrEmpty(explicitSourceRoot))
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (string cs in Directory.EnumerateFiles(explicitSourceRoot, "*.cs", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine($"    <Compile Include=\"{SecurityElement.Escape(Path.GetFullPath(cs))}\" />");
            }
            sb.AppendLine("  </ItemGroup>");
        }

        sb.AppendLine("</Project>");
        string desired = sb.ToString();

        // Only write when contents actually change so file watchers never loop on timestamp writes.
        if (!File.Exists(csprojPath) || !string.Equals(File.ReadAllText(csprojPath), desired, StringComparison.Ordinal))
            File.WriteAllText(csprojPath, desired, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return csprojPath;
    }

    public static CompileResult CompileProject(
        string csprojPath,
        string outputDirectory,
        string assemblyName,
        string? explicitCompilerExe = null)
    {
        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(outputDirectory);

        string payloadRoot = FindPayloadRoot();
        string compilerExe = explicitCompilerExe
            ?? Path.Combine(payloadRoot, "CSharp", "Tools", "Plasma.ScriptCompiler.exe");
        string compilerDll = Path.ChangeExtension(compilerExe, ".dll");

        string? bundledDotNet = Path.Combine(payloadRoot, "DotNet");
        if (!Directory.Exists(Path.Combine(bundledDotNet, "host", "fxr")))
            bundledDotNet = null;

        ProcessStartInfo psi;
        if (File.Exists(compilerExe))
        {
            psi = new ProcessStartInfo(compilerExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (bundledDotNet != null)
                psi.Environment["DOTNET_ROOT"] = bundledDotNet;
            psi.ArgumentList.Add("--project");
            psi.ArgumentList.Add(Path.GetFullPath(csprojPath));
            psi.ArgumentList.Add("--configuration");
            psi.ArgumentList.Add("Development");
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(Path.GetFullPath(outputDirectory));
            psi.ArgumentList.Add("--evaluator");
            psi.ArgumentList.Add("auto");
            psi.ArgumentList.Add("--editor-scripts");
        }
        else if (File.Exists(compilerDll))
        {
            psi = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(compilerDll);
            psi.ArgumentList.Add("--project");
            psi.ArgumentList.Add(Path.GetFullPath(csprojPath));
            psi.ArgumentList.Add("--configuration");
            psi.ArgumentList.Add("Development");
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(Path.GetFullPath(outputDirectory));
            psi.ArgumentList.Add("--evaluator");
            psi.ArgumentList.Add("auto");
            psi.ArgumentList.Add("--editor-scripts");
        }
        else
        {
            // Fallback to `dotnet build` when running in isolated unit tests without staged Tools/.
            psi = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("build");
            psi.ArgumentList.Add(Path.GetFullPath(csprojPath));
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Debug");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(Path.GetFullPath(outputDirectory));
            psi.ArgumentList.Add("--nologo");
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("q");
        }

        using var proc = Process.Start(psi)
            ?? throw new IOException($"Failed to launch C# compiler '{psi.FileName}'.");

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(120_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return new CompileResult(false, string.Empty, (uint)sw.ElapsedMilliseconds, false, "C# editor script compilation timed out.");
        }

        string combined = stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult();
        bool usedBundled = combined.Contains("C# compiler path: bundled", StringComparison.OrdinalIgnoreCase);

        ForwardDiagnostics(combined);

        string expectedDll = Path.Combine(outputDirectory, assemblyName + ".dll");
        bool ok = proc.ExitCode == 0 && File.Exists(expectedDll);
        return new CompileResult(ok, ok ? expectedDll : string.Empty, (uint)sw.ElapsedMilliseconds, usedBundled, combined);
    }

    private static void ForwardDiagnostics(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            Match m = DiagnosticLineRegex().Match(line);
            if (!m.Success)
                continue;

            UiSeverity sev = m.Groups["sev"].Value.Equals("warning", StringComparison.OrdinalIgnoreCase)
                ? UiSeverity.Warning
                : UiSeverity.Error;
            uint lineNum = uint.TryParse(m.Groups["line"].Value, out uint l) ? l : 0;
            uint colNum = uint.TryParse(m.Groups["col"].Value, out uint c) ? c : 0;
            string code = m.Groups["code"].Value;
            string msg = $"{code}: {m.Groups["msg"].Value}";
            EditorLog.ReportDiagnostic(sev, msg, m.Groups["file"].Value, lineNum, colNum);
        }
    }
}
