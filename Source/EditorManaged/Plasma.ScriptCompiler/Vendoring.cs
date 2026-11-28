using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace Plasma.ScriptCompiler;

/// One vendored file, relative to the project directory, with its content hash.
internal sealed record VendoredFile(string Path, string Sha256);

/// A NuGet package copied into Libraries/: the assemblies to compile against and the ones to ship.
internal sealed record VendoredPackage(string Id, string Version, string License, VendoredFile[] Compile, VendoredFile[] Runtime);

/// A built project reference copied into Libraries/, with a hash of the referenced project's inputs at vendoring time.
internal sealed record VendoredProject(string Include, string InputsSha256, VendoredFile[] Compile, VendoredFile[] Runtime);

internal sealed record VendorLock(int Version, VendoredPackage[] Packages, VendoredProject[] Projects);

/// \brief Libraries/vendor.lock.json: NuGet packages and project references the bundled compiler can use.
///
/// The SDK restores packages and builds project references; the bundled compiler cannot. "Vendor C# dependencies"
/// (run once, on a machine with the SDK) copies the restored and built assemblies into Libraries/ and records them
/// here. The project keeps its PackageReference and ProjectReference items, so the SDK path is unchanged; the bundled
/// path - artists' machines and every release build - resolves those items through this lock, and refuses any item
/// that is not in it, at another version, or whose files or (for a project reference) inputs have changed since.
internal static class Vendoring
{
    public const string LibrariesFolder = "Libraries";
    public const string LockFileName = "vendor.lock.json";
    private const string RunVendor = "Run \"Vendor C# dependencies\" on a machine with the .NET SDK and commit the Libraries folder.";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string LockPath(string projectDirectory) => Path.Combine(projectDirectory, LibrariesFolder, LockFileName);

    public static VendorLock? ReadLock(string projectDirectory)
    {
        string path = LockPath(projectDirectory);
        return File.Exists(path) ? JsonSerializer.Deserialize<VendorLock>(File.ReadAllText(path), JsonOptions) : null;
    }

    /// The files a PackageReference resolves to on the bundled path, or an exception that says how to fix it.
    public static VendoredPackage ResolvePackage(string projectDirectory, VendorLock? lockFile, string id, string version, string where)
    {
        if (lockFile is null)
            throw new ProjectNotSupportedException($"<PackageReference> \"{id}\"{where}: NuGet packages are restored by the .NET SDK. {RunVendor}");
        VendoredPackage? package = lockFile.Packages.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (package is null)
            throw new ProjectNotSupportedException($"<PackageReference> \"{id}\"{where} is not vendored. {RunVendor}");
        if (version.Length != 0 && !package.Version.Equals(version, StringComparison.OrdinalIgnoreCase))
            throw new ProjectNotSupportedException($"<PackageReference> \"{id}\" {version}{where} is vendored at {package.Version}. {RunVendor}");
        Verify(projectDirectory, package.Compile.Concat(package.Runtime), $"package \"{id}\"");
        return package;
    }

    /// The files a ProjectReference resolves to on the bundled path.
    public static VendoredProject ResolveProject(string projectDirectory, VendorLock? lockFile, string include, string where)
    {
        if (lockFile is null)
            throw new ProjectNotSupportedException($"<ProjectReference> \"{include}\"{where}: project references are built by the .NET SDK. {RunVendor}");
        string normalized = Normalize(include);
        VendoredProject? project = lockFile.Projects.FirstOrDefault(p => Normalize(p.Include).Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (project is null)
            throw new ProjectNotSupportedException($"<ProjectReference> \"{include}\"{where} is not vendored. {RunVendor}");
        string referenced = Path.GetFullPath(Path.Combine(projectDirectory, include));
        if (!File.Exists(referenced) || ProjectInputsHash(referenced) != project.InputsSha256)
            throw new ProjectNotSupportedException($"<ProjectReference> \"{include}\"{where} changed since it was vendored. {RunVendor}");
        Verify(projectDirectory, project.Compile.Concat(project.Runtime), $"project \"{include}\"");
        return project;
    }

    private static void Verify(string projectDirectory, IEnumerable<VendoredFile> files, string owner)
    {
        foreach (VendoredFile file in files)
        {
            string path = Path.Combine(projectDirectory, file.Path);
            if (!File.Exists(path) || HashFile(path) != file.Sha256)
                throw new ProjectNotSupportedException($"The vendored {owner} file '{file.Path}' is missing or changed. {RunVendor}");
        }
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('.', '/');

    public static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// Hash of a referenced project's sources and project files, so editing it marks its vendored build stale.
    public static string ProjectInputsHash(string projectFile)
    {
        string root = Path.GetDirectoryName(projectFile)!;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (Path.GetExtension(file) is not (".cs" or ".csproj" or ".props" or ".targets" or ".resx" or ".json"))
                continue;
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            hash.AppendData(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// \brief Restores and builds the project with the SDK, then copies its package and project-reference assemblies
    /// into Libraries/ and writes the lock. Returns the summary printed to the editor log.
    public static string Vendor(string projectFile)
    {
        projectFile = Path.GetFullPath(projectFile);
        string projectDirectory = Path.GetDirectoryName(projectFile)!;
        SdkInfo sdk = SdkLocator.Resolve(projectDirectory)
            ?? throw new ProjectNotSupportedException($"Vendoring restores and builds with the .NET SDK, and no usable SDK ({SdkLocator.Floor} or a newer 10.0) was found.");

        JsonDocument evaluation = ResolveWithMSBuild(sdk, projectFile);
        var items = evaluation.RootElement.GetProperty("Items");
        var references = items.GetProperty("ReferencePath").EnumerateArray().ToArray();
        var copyLocal = items.TryGetProperty("ReferenceCopyLocalPaths", out JsonElement copies) ? copies.EnumerateArray().ToArray() : [];
        var packageReferences = items.GetProperty("PackageReference").EnumerateArray().Select(i => (Id: Text(i, "Identity"), Version: Text(i, "Version"))).ToArray();
        var projectReferences = items.GetProperty("ProjectReference").EnumerateArray().Select(i => Text(i, "Identity")).ToArray();
        string packageRoot = Text(evaluation.RootElement.GetProperty("Properties"), "NuGetPackageRoot");

        string libraries = Path.Combine(projectDirectory, LibrariesFolder);
        // Libraries/ is rebuilt from scratch: a merge would keep a file from a package version no longer referenced.
        if (Directory.Exists(libraries))
            Directory.Delete(libraries, recursive: true);
        Directory.CreateDirectory(libraries);

        var packages = new List<VendoredPackage>();
        foreach (var (id, version) in packageReferences)
        {
            string resolvedVersion = version;
            IEnumerable<JsonElement> mine = references.Where(r => Text(r, "NuGetPackageId").Equals(id, StringComparison.OrdinalIgnoreCase));
            JsonElement[] compile = mine.ToArray();
            if (compile.Length != 0 && Text(compile[0], "NuGetPackageVersion") is { Length: > 0 } restored)
                resolvedVersion = restored;
            JsonElement[] runtime = copyLocal.Where(r => Text(r, "NuGetPackageId").Equals(id, StringComparison.OrdinalIgnoreCase) && IsAssembly(r)).ToArray();
            string target = Path.Combine(LibrariesFolder, id, resolvedVersion);
            packages.Add(new VendoredPackage(id, resolvedVersion, CopyLicense(packageRoot, id, resolvedVersion, projectDirectory, target),
                Copy(compile, projectDirectory, Path.Combine(target, "compile")), Copy(runtime, projectDirectory, Path.Combine(target, "runtime"))));
        }

        // Transitive packages land in the references too; vendor them under their own ids so the runtime set is complete.
        foreach (var group in references.Concat(copyLocal).Where(r => Text(r, "NuGetPackageId").Length != 0)
                     .GroupBy(r => Text(r, "NuGetPackageId"), StringComparer.OrdinalIgnoreCase)
                     .Where(g => packages.All(p => !p.Id.Equals(g.Key, StringComparison.OrdinalIgnoreCase))))
        {
            string version = Text(group.First(), "NuGetPackageVersion");
            string target = Path.Combine(LibrariesFolder, group.Key, version);
            packages.Add(new VendoredPackage(group.Key, version, CopyLicense(packageRoot, group.Key, version, projectDirectory, target),
                Copy(references.Where(r => Text(r, "NuGetPackageId").Equals(group.Key, StringComparison.OrdinalIgnoreCase)).ToArray(), projectDirectory, Path.Combine(target, "compile")),
                Copy(copyLocal.Where(r => Text(r, "NuGetPackageId").Equals(group.Key, StringComparison.OrdinalIgnoreCase) && IsAssembly(r)).ToArray(), projectDirectory, Path.Combine(target, "runtime"))));
        }

        var projects = new List<VendoredProject>();
        foreach (string include in projectReferences)
        {
            string referenced = Path.GetFullPath(Path.Combine(projectDirectory, include));
            bool FromProject(JsonElement r) => Path.GetFullPath(Text(r, "MSBuildSourceProjectFile") is { Length: > 0 } source ? source : Text(r, "ProjectReferenceOriginalItemSpec"))
                .Equals(referenced, StringComparison.OrdinalIgnoreCase) || Text(r, "OriginalProjectReferenceItemSpec").Equals(include, StringComparison.OrdinalIgnoreCase);
            string target = Path.Combine(LibrariesFolder, Path.GetFileNameWithoutExtension(include));
            projects.Add(new VendoredProject(include, ProjectInputsHash(referenced),
                Copy(references.Where(FromProject).ToArray(), projectDirectory, Path.Combine(target, "compile")),
                Copy(copyLocal.Where(r => FromProject(r) && IsAssembly(r)).ToArray(), projectDirectory, Path.Combine(target, "runtime"))));
        }

        var lockFile = new VendorLock(1, packages.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray(), projects.ToArray());
        File.WriteAllText(LockPath(projectDirectory), JsonSerializer.Serialize(lockFile, JsonOptions) + "\n", new UTF8Encoding(false));
        return $"Vendored {packages.Count} package(s) and {projects.Count} project reference(s) into {LibrariesFolder}/ with SDK {sdk.Version}.";
    }

    private static bool IsAssembly(JsonElement item) => Path.GetExtension(Text(item, "FullPath")).Equals(".dll", StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static VendoredFile[] Copy(JsonElement[] items, string projectDirectory, string relativeTarget)
    {
        var files = new List<VendoredFile>();
        foreach (string source in items.Select(i => Text(i, "FullPath")).Where(p => p.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string relative = Path.Combine(relativeTarget, Path.GetFileName(source)).Replace('\\', '/');
            string destination = Path.Combine(projectDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
            files.Add(new VendoredFile(relative, HashFile(destination)));
        }
        return files.ToArray();
    }

    /// Copies the package's licence file next to its assemblies and returns its licence expression or file name.
    private static string CopyLicense(string packageRoot, string id, string version, string projectDirectory, string relativeTarget)
    {
        string root = Path.Combine(packageRoot, id.ToLowerInvariant(), version.ToLowerInvariant());
        string? nuspec = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.nuspec").FirstOrDefault() : null;
        string license = string.Empty;
        if (nuspec is not null)
        {
            XElement? element = XDocument.Load(nuspec).Descendants().FirstOrDefault(e => e.Name.LocalName == "license");
            license = element?.Value.Trim() ?? string.Empty;
            if (element is not null && (string?)element.Attribute("type") == "file" && File.Exists(Path.Combine(root, license)))
            {
                string destination = Path.Combine(projectDirectory, relativeTarget, Path.GetFileName(license));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(root, license), destination, overwrite: true);
            }
        }
        return license;
    }

    /// Restores, builds project references and resolves every reference, as `dotnet build` would before compiling.
    private static JsonDocument ResolveWithMSBuild(SdkInfo sdk, string projectFile)
    {
        var start = new ProcessStartInfo(sdk.Host) { WorkingDirectory = Path.GetDirectoryName(projectFile)!,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Remove("DOTNET_ROOT");
        // CopyLocalLockFileAssemblies: a library does not list its packages' runtime assemblies otherwise, and the scripts
        // need them beside the script assembly to load.
        foreach (string arg in new[] { "msbuild", projectFile, "-nologo", "-restore", "-target:ResolveReferences", "-property:Configuration=Development",
            "-property:CopyLocalLockFileAssemblies=true",
            "-getProperty:NuGetPackageRoot", "-getItem:ReferencePath,ReferenceCopyLocalPaths,PackageReference,ProjectReference" })
            start.ArgumentList.Add(arg);
        using Process process = Process.Start(start) ?? throw new IOException("Could not start MSBuild.");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(600000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("Restoring the C# project timed out."); }
        string json = output.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidDataException("Restoring the C# project failed:\n" + json + errors.GetAwaiter().GetResult());
        int beginning = json.IndexOf('{');
        if (beginning < 0) throw new InvalidDataException("MSBuild did not return the resolved references.");
        return JsonDocument.Parse(json[beginning..]);
    }
}
