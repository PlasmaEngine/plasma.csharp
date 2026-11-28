using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Plasma.ScriptCompiler;

/// A project the bundled compiler cannot build. The message names the construct, so the editor can tell the user
/// exactly which part of the project needs the .NET SDK.
internal sealed class ProjectNotSupportedException(string message) : NotSupportedException(message);

/// \brief Evaluates a script project without MSBuild, producing what `dotnet msbuild -getProperty -getItem` returns.
///
/// Script projects are SDK-style projects with a small, known vocabulary: properties, Compile globs, file references,
/// analyzers, additional files and global usings, plus an optional Directory.Build.props. This evaluator implements
/// that vocabulary with MSBuild's semantics and the .NET SDK's defaults for net10.0, and rejects everything else with
/// a ProjectNotSupportedException rather than silently building something different from what the SDK would build.
///
/// The output JSON has the same shape as MSBuild's, so CompilerSession consumes both the same way.
internal static class ProjectModel
{
    public const string TargetFramework = "net10.0";

    // The .NET SDK's implicit usings for Microsoft.NET.Sdk (ImplicitUsings=enable).
    private static readonly string[] ImplicitUsings =
        ["System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks"];

    // The SDK's target-framework defines for net10.0, after the configuration define.
    private const string FrameworkDefines = "NET;NET10_0;NETCOREAPP;NET5_0_OR_GREATER;NET6_0_OR_GREATER;NET7_0_OR_GREATER;NET8_0_OR_GREATER;" +
        "NET9_0_OR_GREATER;NET10_0_OR_GREATER;NETCOREAPP1_0_OR_GREATER;NETCOREAPP1_1_OR_GREATER;NETCOREAPP2_0_OR_GREATER;" +
        "NETCOREAPP2_1_OR_GREATER;NETCOREAPP2_2_OR_GREATER;NETCOREAPP3_0_OR_GREATER;NETCOREAPP3_1_OR_GREATER";

    private static readonly HashSet<string> IgnoredItemTypes = new(StringComparer.OrdinalIgnoreCase)
        { "None", "Content", "Folder", "CompilerVisibleProperty", "CompilerVisibleItemMetadata", "Watch" };

    // PackageReference and ProjectReference are not here: they resolve through Libraries/vendor.lock.json (Vendoring).
    private static readonly Dictionary<string, string> UnsupportedItemTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PackageDownload"] = "NuGet package downloads are restored by the .NET SDK",
        ["FrameworkReference"] = "Additional shared frameworks are resolved by the .NET SDK",
        ["EmbeddedResource"] = "Embedded resources are compiled by the .NET SDK",
        ["COMReference"] = "COM references are resolved by the .NET SDK",
    };

    /// Where the bundled reference assemblies live: ref/ beside the compiler, laid out by PlasmaCompilerToolchain.props.
    public static string ReferencePackRoot =>
        Environment.GetEnvironmentVariable("PLASMA_CSHARP_REFPACK") is { Length: > 0 } overridden ? overridden : Path.Combine(AppContext.BaseDirectory, "ref");

    public static JsonDocument Evaluate(string projectPath, string configuration, string bindingManifest)
    {
        var evaluation = new Evaluation(Path.GetFullPath(projectPath), configuration, bindingManifest);
        evaluation.Run();
        return evaluation.ToJson();
    }

    private sealed class Item(string identity, string fullPath)
    {
        public string Identity { get; } = identity;
        public string FullPath { get; } = fullPath;
        public Dictionary<string, string> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class Evaluation
    {
        private readonly string _project;
        private readonly string _projectDirectory;
        private readonly string _configuration;
        private readonly Dictionary<string, string> _properties = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _globalProperties = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<Item>> _items = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _importedFiles = [];
        private readonly HashSet<string> _removedUsings = new(StringComparer.Ordinal);
        private readonly List<(string Type, string Include, string Version, string Where)> _vendoredReferences = [];
        private string _thisFile;

        public Evaluation(string project, string configuration, string bindingManifest)
        {
            _project = project;
            _projectDirectory = Path.GetDirectoryName(project)!;
            _configuration = configuration;
            _thisFile = project;

            SetGlobal("Configuration", configuration);
            SetGlobal("PlasmaBindingManifest", bindingManifest);
            Set("Platform", "AnyCPU");
            Set("MSBuildProjectDirectory", _projectDirectory);
            Set("MSBuildProjectFullPath", project);
            Set("MSBuildProjectFile", Path.GetFileName(project));
            Set("MSBuildProjectName", Path.GetFileNameWithoutExtension(project));
            Set("MSBuildProjectExtension", Path.GetExtension(project));
            // What Microsoft.NET.Sdk's props set before the project body runs, so "$(X);..." appends as it does there.
            Set("DefineConstants", "TRACE");
            Set("NoWarn", "1701;1702");
            Set("WarningsAsErrors", ";NU1605;SYSLIB0011");
            Set("EnableDefaultItems", "true");
            Set("GenerateAssemblyInfo", "true");
        }

        private void SetGlobal(string name, string value) { _properties[name] = value; _globalProperties.Add(name); }

        private void Set(string name, string value)
        {
            // Global properties (the command line) win over anything a project file writes, as in MSBuild.
            if (!_globalProperties.Contains(name))
                _properties[name] = value;
        }

        private string Get(string name) => _properties.TryGetValue(name, out string? value) ? value : string.Empty;

        public void Run()
        {
            XDocument project = Load(_project);
            XElement root = project.Root!;
            string? sdk = (string?)root.Attribute("Sdk");
            if (!string.Equals(sdk, "Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase))
                throw new ProjectNotSupportedException($"The project uses Sdk=\"{sdk}\"; only Microsoft.NET.Sdk script projects build without the .NET SDK.");

            string? props = FindAncestorFile("Directory.Build.props");
            if (props is not null)
                EvaluateFile(props, Load(props).Root!);
            EvaluateFile(_project, root);
            string? targets = FindAncestorFile("Directory.Build.targets");
            if (targets is not null)
                EvaluateFile(targets, Load(targets).Root!);

            ApplyDefaults();
            Validate();
            AddFramework();
            WriteGeneratedSources();
        }

        private XDocument Load(string path)
        {
            _importedFiles.Add(path);
            // Line numbers go into the messages that name a construct only the SDK can build.
            return XDocument.Load(path, LoadOptions.SetLineInfo);
        }

        // MSBuild imports the nearest Directory.Build.props/targets above the project, and only that one.
        private string? FindAncestorFile(string name)
        {
            for (DirectoryInfo? folder = new(_projectDirectory); folder is not null; folder = folder.Parent)
            {
                string candidate = Path.Combine(folder.FullName, name);
                if (File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private void EvaluateFile(string path, XElement root)
        {
            _thisFile = path;
            Set("MSBuildThisFile", Path.GetFileName(path));
            Set("MSBuildThisFileFullPath", path);
            Set("MSBuildThisFileDirectory", Path.GetDirectoryName(path)!.TrimEnd('\\', '/') + Path.DirectorySeparatorChar);

            // MSBuild evaluates all properties of a file before any of its items.
            foreach (XElement element in root.Elements())
            {
                switch (element.Name.LocalName)
                {
                    case "PropertyGroup":
                        if (Condition(element))
                            foreach (XElement property in element.Elements())
                                if (Condition(property))
                                    Set(property.Name.LocalName, Expand(property.Value.Trim()));
                        break;
                    case "ItemGroup":
                    case "ProjectExtensions":
                        break;
                    case "Import":
                    case "ImportGroup":
                        throw Unsupported(element, "Imported MSBuild files are evaluated by the .NET SDK");
                    case "Target":
                    case "UsingTask":
                        throw Unsupported(element, "Custom MSBuild targets and tasks run in the .NET SDK");
                    case "Choose":
                        throw Unsupported(element, "<Choose> blocks are evaluated by the .NET SDK");
                    case "Sdk":
                        throw Unsupported(element, "Additional SDKs are resolved by the .NET SDK");
                    default:
                        throw Unsupported(element, "This project element is evaluated by the .NET SDK");
                }
            }

            foreach (XElement group in root.Elements().Where(e => e.Name.LocalName == "ItemGroup"))
            {
                if (!Condition(group))
                    continue;
                foreach (XElement item in group.Elements())
                    if (Condition(item))
                        EvaluateItem(item);
            }
        }

        private ProjectNotSupportedException Unsupported(XElement element, string reason)
        {
            string include = (string?)element.Attribute("Include") is { Length: > 0 } name ? $" \"{name}\"" : string.Empty;
            return new ProjectNotSupportedException($"<{element.Name.LocalName}>{include}{Where(element)}: {reason}.");
        }

        /// " (File.csproj, line N)" for messages about an element.
        private string Where(XElement element)
        {
            int line = ((System.Xml.IXmlLineInfo)element).HasLineInfo() ? ((System.Xml.IXmlLineInfo)element).LineNumber : 0;
            return line > 0 ? $" ({Path.GetFileName(_thisFile)}, line {line})" : $" ({Path.GetFileName(_thisFile)})";
        }

        private void EvaluateItem(XElement element)
        {
            string type = element.Name.LocalName;
            if (UnsupportedItemTypes.TryGetValue(type, out string? reason))
                throw Unsupported(element, reason);
            if (IgnoredItemTypes.Contains(type))
                return;
            if (type is "PackageReference" or "ProjectReference")
            {
                // Resolved later through the vendor lock, which names the exact files to compile against and ship.
                string name = (string?)element.Attribute("Include") ?? throw Unsupported(element, "An item without Include is not understood");
                string version = (string?)element.Attribute("Version") ?? element.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value ?? string.Empty;
                _vendoredReferences.Add((type, Expand(name), Expand(version), Where(element)));
                return;
            }
            if (type is not ("Compile" or "Reference" or "Analyzer" or "AdditionalFiles" or "Using"))
                throw Unsupported(element, "This item type is processed by the .NET SDK");
            if (element.Attribute("Update") is not null)
                throw Unsupported(element, "Item updates are evaluated by the .NET SDK");

            List<Item> list = Items(type);
            if ((string?)element.Attribute("Remove") is { } remove)
            {
                var removed = new HashSet<string>(ExpandItemSpec(type, remove, null).Select(i => i.FullPath), StringComparer.OrdinalIgnoreCase);
                list.RemoveAll(i => removed.Contains(i.FullPath) || removed.Contains(i.Identity));
                // The SDK adds its implicit usings after the project body, and a Remove written in the project still applies to them.
                if (type == "Using")
                    _removedUsings.UnionWith(removed);
                return;
            }

            string include = (string?)element.Attribute("Include") ?? throw Unsupported(element, "An item without Include is not understood");
            string? exclude = (string?)element.Attribute("Exclude");
            foreach (Item item in ExpandItemSpec(type, include, exclude))
            {
                foreach (XAttribute attribute in element.Attributes())
                    if (attribute.Name.LocalName is not ("Include" or "Exclude" or "Condition"))
                        item.Metadata[attribute.Name.LocalName] = Expand(attribute.Value);
                foreach (XElement metadata in element.Elements())
                    if (Condition(metadata))
                        item.Metadata[metadata.Name.LocalName] = Expand(metadata.Value.Trim());
                list.Add(item);
            }
        }

        private List<Item> Items(string type) => _items.TryGetValue(type, out List<Item>? list) ? list : _items[type] = [];

        private IEnumerable<Item> ExpandItemSpec(string type, string include, string? exclude)
        {
            // Usings and references are names, not files.
            bool isFile = type is "Compile" or "Analyzer" or "AdditionalFiles";
            // Excludes are matched against each included path instead of being expanded, so a broad exclude such as
            // "**/AssetCache/**/*.cs" does not cost another walk of the whole project tree.
            var excluded = isFile && exclude is not null ? Split(Expand(exclude)).Select(Matcher).ToArray() : [];

            foreach (string spec in Split(Expand(include)))
            {
                if (spec.Contains('@') || spec.Contains("%("))
                    throw new ProjectNotSupportedException($"Item transforms and batching (\"{spec}\") are evaluated by the .NET SDK.");
                if (!isFile)
                {
                    yield return new Item(spec, spec);
                    continue;
                }
                foreach (string path in Glob(spec))
                {
                    string normalized = path.Replace('\\', '/');
                    if (!excluded.Any(matcher => matcher.IsMatch(normalized)))
                        yield return new Item(Path.GetRelativePath(_projectDirectory, path), path);
                }
            }
        }

        /// A matcher for one item pattern over absolute, '/'-separated paths.
        private Regex Matcher(string pattern)
        {
            string[] segments = pattern.Replace('\\', '/').Split('/');
            int wild = Array.FindIndex(segments, s => s.IndexOfAny(['*', '?']) >= 0);
            if (wild < 0)
                return new Regex("^" + Regex.Escape(Path.GetFullPath(Path.Combine(_projectDirectory, pattern)).Replace('\\', '/')) + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            string baseDirectory = Path.GetFullPath(Path.Combine(_projectDirectory, string.Join('/', segments.Take(wild)))).Replace('\\', '/').TrimEnd('/');
            return new Regex("^" + Regex.Escape(baseDirectory + "/") + GlobToRegex(segments.Skip(wild)) + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static IEnumerable<string> Split(string value) =>
            value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Relative item paths resolve against the project directory, whichever file declared them.
        private IEnumerable<string> Glob(string pattern)
        {
            string normalized = pattern.Replace('\\', '/');
            if (normalized.IndexOfAny(['*', '?']) < 0)
            {
                yield return Path.GetFullPath(Path.Combine(_projectDirectory, normalized));
                yield break;
            }

            // The fixed directory prefix before the first wildcard segment is the search root.
            string[] segments = normalized.Split('/');
            int wild = Array.FindIndex(segments, s => s.IndexOfAny(['*', '?']) >= 0);
            string baseDirectory = Path.GetFullPath(Path.Combine(_projectDirectory, string.Join('/', segments.Take(wild))));
            if (!Directory.Exists(baseDirectory))
                yield break;

            var regex = new Regex("^" + GlobToRegex(segments.Skip(wild)) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            bool recursive = segments.Skip(wild).Any(s => s == "**") || segments.Length - wild > 1;
            foreach (string file in Directory.EnumerateFiles(baseDirectory, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
            {
                string relative = Path.GetRelativePath(baseDirectory, file).Replace('\\', '/');
                if (regex.IsMatch(relative))
                    yield return Path.GetFullPath(file);
            }
        }

        private static string GlobToRegex(IEnumerable<string> segments)
        {
            var result = new StringBuilder();
            string[] parts = segments.ToArray();
            for (int i = 0; i < parts.Length; ++i)
            {
                bool last = i == parts.Length - 1;
                if (parts[i] == "**")
                {
                    // "**/" matches zero or more directories; a trailing "**" matches everything below.
                    result.Append(last ? ".*" : "(?:[^/]+/)*");
                    continue;
                }
                foreach (char c in parts[i])
                    result.Append(c switch { '*' => "[^/]*", '?' => "[^/]", _ => Regex.Escape(c.ToString()) });
                if (!last)
                    result.Append('/');
            }
            return result.ToString();
        }

        private void ApplyDefaults()
        {
            string assemblyName = Get("AssemblyName") is { Length: > 0 } name ? name : Get("MSBuildProjectName");
            Set("AssemblyName", assemblyName);
            if (Get("OutputType").Length == 0) Set("OutputType", "Library");
            Set("TargetFileName", assemblyName + ".dll");
            if (Get("LangVersion").Length == 0) Set("LangVersion", "14.0");
            if (Get("WarningLevel").Length == 0) Set("WarningLevel", "10");
            if (Get("AllowUnsafeBlocks").Length == 0) Set("AllowUnsafeBlocks", "false");
            if (Get("CheckForOverflowUnderflow").Length == 0) Set("CheckForOverflowUnderflow", "false");

            // The SDK appends the configuration's own define (Development -> DEVELOPMENT) and the framework defines.
            string configurationDefine = Regex.Replace(_configuration.ToUpperInvariant(), "[^A-Z0-9_]", "_");
            Set("DefineConstants", string.Join(';', Split(Get("DefineConstants")).Append(configurationDefine).Concat(Split(FrameworkDefines))));

            if (!Get("EnableDefaultItems").Equals("false", StringComparison.OrdinalIgnoreCase) &&
                !Get("EnableDefaultCompileItems").Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                // Default Compile items: every .cs below the project except bin/, obj/ and hidden folders.
                var defaults = Glob("**/*.cs").Where(path =>
                {
                    string relative = Path.GetRelativePath(_projectDirectory, path).Replace('\\', '/');
                    return !relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) &&
                           !relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) &&
                           !relative.Split('/').SkipLast(1).Any(part => part.StartsWith('.'));
                }).Select(path => new Item(Path.GetRelativePath(_projectDirectory, path), path));
                Items("Compile").InsertRange(0, defaults);
            }
        }

        private void Validate()
        {
            if (!Get("TargetFramework").Equals(TargetFramework, StringComparison.OrdinalIgnoreCase))
                throw new ProjectNotSupportedException(
                    $"TargetFramework '{Get("TargetFramework")}' is not supported without the .NET SDK; script projects target {TargetFramework}.");
            if (Get("TargetFrameworks").Length != 0)
                throw new ProjectNotSupportedException("Multi-targeting (TargetFrameworks) is built by the .NET SDK.");
        }

        private void AddFramework()
        {
            string root = ReferencePackRoot;
            string references = Path.Combine(root, "ref", TargetFramework) is var nested && Directory.Exists(nested) ? nested : Path.Combine(root, TargetFramework);
            if (!Directory.Exists(references))
                throw new ProjectNotSupportedException(
                    $"The bundled .NET reference assemblies are missing at '{references}'. Repair or reinstall plasma.csharp.");

            var resolved = new List<Item>();
            var framework = Directory.EnumerateFiles(references, "*.dll").ToDictionary(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);
            foreach (var pair in framework.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var item = new Item(pair.Key, pair.Value);
                item.Metadata["CopyLocal"] = "false";
                resolved.Add(item);
            }

            foreach (Item reference in Items("Reference"))
            {
                if (reference.Metadata.TryGetValue("HintPath", out string? hint) && hint.Length != 0)
                {
                    string path = Path.GetFullPath(Path.Combine(_projectDirectory, hint));
                    if (!File.Exists(path))
                        throw new ProjectNotSupportedException($"Reference '{reference.Identity}' points at '{path}', which does not exist.");
                    var item = new Item(reference.Identity, path);
                    bool privateCopy = !reference.Metadata.TryGetValue("Private", out string? copy) || !copy.Equals("false", StringComparison.OrdinalIgnoreCase);
                    item.Metadata["CopyLocal"] = privateCopy ? "true" : "false";
                    resolved.Add(item);
                }
                else if (!framework.ContainsKey(reference.Identity.Split(',')[0].Trim()))
                {
                    throw new ProjectNotSupportedException(
                        $"Reference '{reference.Identity}' has no HintPath and is not part of .NET; resolving it needs the .NET SDK.");
                }
            }
            AddVendored(resolved);
            _items["ReferencePath"] = resolved;

            // The SDK hands the framework's own source generators to every compilation.
            string analyzers = Path.Combine(root, "analyzers");
            if (Directory.Exists(analyzers))
                Items("Analyzer").AddRange(Directory.EnumerateFiles(analyzers, "*.dll").Order(StringComparer.Ordinal)
                    .Select(path => new Item(Path.GetFileName(path), path)));
        }

        /// NuGet packages and project references, from the files "Vendor C# dependencies" recorded in Libraries/.
        private void AddVendored(List<Item> references)
        {
            if (_vendoredReferences.Count == 0)
                return;
            VendorLock? lockFile = Vendoring.ReadLock(_projectDirectory);
            var compile = new List<VendoredFile>();
            var runtime = new List<VendoredFile>();
            foreach (var (type, include, version, where) in _vendoredReferences)
            {
                if (type == "PackageReference")
                    Vendoring.ResolvePackage(_projectDirectory, lockFile, include, version, where);
                else
                {
                    VendoredProject project = Vendoring.ResolveProject(_projectDirectory, lockFile, include, where);
                    compile.AddRange(project.Compile);
                    runtime.AddRange(project.Runtime);
                }
            }
            // Every direct package resolved; the lock also holds their transitive packages, which compile and ship too.
            foreach (VendoredPackage package in lockFile!.Packages)
            {
                compile.AddRange(package.Compile);
                runtime.AddRange(package.Runtime);
            }
            foreach (VendoredFile file in compile.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
            {
                var item = new Item(Path.GetFileNameWithoutExtension(file.Path), Path.GetFullPath(Path.Combine(_projectDirectory, file.Path)));
                item.Metadata["CopyLocal"] = "false";
                references.Add(item);
            }
            Items("ReferenceCopyLocalPaths").AddRange(runtime.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .Select(file => new Item(file.Path, Path.GetFullPath(Path.Combine(_projectDirectory, file.Path)))));
        }

        private void WriteGeneratedSources()
        {
            string intermediate = Path.Combine(_projectDirectory, "obj", _configuration, TargetFramework, "Plasma");
            Directory.CreateDirectory(intermediate);
            string assembly = Get("AssemblyName");

            var usings = new List<Item>();
            if (Get("ImplicitUsings").Equals("enable", StringComparison.OrdinalIgnoreCase) || Get("ImplicitUsings").Equals("true", StringComparison.OrdinalIgnoreCase))
                usings.AddRange(ImplicitUsings.Select(name => new Item(name, name)));
            usings.AddRange(Items("Using"));
            usings.RemoveAll(i => _removedUsings.Contains(i.Identity));
            if (usings.Count != 0)
            {
                var lines = new List<string> { "// <auto-generated/>" };
                foreach (Item item in usings.DistinctBy(i => i.Identity + "|" + Meta(i, "Alias") + "|" + Meta(i, "Static")))
                {
                    if (Meta(item, "Static").Equals("true", StringComparison.OrdinalIgnoreCase))
                        lines.Add($"global using static {item.Identity};");
                    else if (Meta(item, "Alias") is { Length: > 0 } alias)
                        lines.Add($"global using {alias} = {item.Identity};");
                    else
                        lines.Add($"global using {item.Identity};");
                }
                AddGenerated(Path.Combine(intermediate, assembly + ".GlobalUsings.g.cs"), string.Join(Environment.NewLine, lines) + Environment.NewLine);
            }

            AddGenerated(Path.Combine(intermediate, ".NETCoreApp,Version=v10.0.AssemblyAttributes.cs"),
                "// <autogenerated />" + Environment.NewLine + "using System;" + Environment.NewLine + "using System.Reflection;" + Environment.NewLine +
                "[assembly: global::System.Runtime.Versioning.TargetFrameworkAttribute(\".NETCoreApp,Version=v10.0\", FrameworkDisplayName = \".NET 10.0\")]" +
                Environment.NewLine);

            if (Get("GenerateAssemblyInfo").Equals("false", StringComparison.OrdinalIgnoreCase))
                return;
            string version = Get("Version") is { Length: > 0 } v ? v : "1.0.0";
            string numeric = Regex.Match(version, @"^\d+(\.\d+){0,3}").Value;
            string assemblyVersion = Get("AssemblyVersion") is { Length: > 0 } av ? av : NormalizeVersion(numeric);
            string fileVersion = Get("FileVersion") is { Length: > 0 } fv ? fv : NormalizeVersion(numeric);
            string informational = Get("InformationalVersion") is { Length: > 0 } iv ? iv : version;
            var info = new StringBuilder();
            info.Append("using System;").Append(Environment.NewLine).Append("using System.Reflection;").Append(Environment.NewLine).Append(Environment.NewLine);
            void Attribute(string name, string value) =>
                info.Append($"[assembly: System.Reflection.{name}(\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\")]").Append(Environment.NewLine);
            Attribute("AssemblyCompanyAttribute", Get("Company") is { Length: > 0 } company ? company : assembly);
            Attribute("AssemblyConfigurationAttribute", _configuration);
            Attribute("AssemblyFileVersionAttribute", fileVersion);
            Attribute("AssemblyInformationalVersionAttribute", informational);
            Attribute("AssemblyProductAttribute", Get("Product") is { Length: > 0 } product ? product : assembly);
            Attribute("AssemblyTitleAttribute", Get("AssemblyTitle") is { Length: > 0 } title ? title : assembly);
            Attribute("AssemblyVersionAttribute", assemblyVersion);
            AddGenerated(Path.Combine(intermediate, assembly + ".AssemblyInfo.cs"), info.ToString());
        }

        private static string NormalizeVersion(string numeric)
        {
            string[] parts = numeric.Split('.');
            return string.Join('.', parts.Concat(Enumerable.Repeat("0", 4 - parts.Length)));
        }

        private static string Meta(Item item, string name) => item.Metadata.TryGetValue(name, out string? value) ? value : string.Empty;

        private void AddGenerated(string path, string contents)
        {
            // Written only when different: the compiler hashes sources, and an unchanged file keeps its timestamp.
            if (!File.Exists(path) || File.ReadAllText(path) != contents)
                File.WriteAllText(path, contents, new UTF8Encoding(false));
            Items("Compile").Add(new Item(path, path));
        }

        public JsonDocument ToJson()
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteStartObject("Properties");
                Set("MSBuildAllProjects", string.Join(';', _importedFiles));
                Set("ProjectDepsFilePath", string.Empty);
                foreach (string name in new[] { "TargetFileName", "AssemblyName", "DefineConstants", "Nullable", "AllowUnsafeBlocks", "LangVersion",
                    "MSBuildAllProjects", "OutputType", "ProjectDepsFilePath", "TreatWarningsAsErrors", "WarningsAsErrors", "WarningsNotAsErrors",
                    "NoWarn", "WarningLevel", "CheckForOverflowUnderflow", "SignAssembly", "DelaySign", "ApplicationIcon", "Win32Resource",
                    "PlasmaSeparateBindings", "GenerateDocumentationFile", "Optimize", "Configuration" })
                    writer.WriteString(name, Get(name));
                writer.WriteEndObject();
                writer.WriteStartObject("Items");
                foreach (string type in new[] { "Compile", "ReferencePath", "ReferenceCopyLocalPaths", "Analyzer", "AdditionalFiles", "ProjectReference" })
                {
                    writer.WriteStartArray(type);
                    foreach (Item item in _items.TryGetValue(type, out List<Item>? list) ? list : [])
                    {
                        writer.WriteStartObject();
                        writer.WriteString("Identity", item.Identity);
                        writer.WriteString("FullPath", item.FullPath);
                        foreach (var pair in item.Metadata)
                            if (pair.Key is not ("Identity" or "FullPath"))
                                writer.WriteString(pair.Key, pair.Value);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            return JsonDocument.Parse(stream.ToArray());
        }

        // ---- conditions ----------------------------------------------------------------------------------------

        private bool Condition(XElement element)
        {
            string? condition = (string?)element.Attribute("Condition");
            if (string.IsNullOrWhiteSpace(condition))
                return true;
            var parser = new ConditionParser(condition, this);
            bool result = parser.ParseOr();
            parser.ExpectEnd();
            return result;
        }

        private sealed class ConditionParser(string text, Evaluation owner)
        {
            private int _position;

            public bool ParseOr()
            {
                bool value = ParseAnd();
                while (Keyword("or")) { bool right = ParseAnd(); value = value || right; }
                return value;
            }

            private bool ParseAnd()
            {
                bool value = ParseUnary();
                while (Keyword("and")) { bool right = ParseUnary(); value = value && right; }
                return value;
            }

            private bool ParseUnary()
            {
                SkipSpace();
                if (Peek('!')) { ++_position; return !ParseUnary(); }
                if (Peek('(')) { ++_position; bool value = ParseOr(); Expect(')'); return value; }
                if (Keyword("Exists"))
                {
                    Expect('(');
                    string path = owner.Expand(ReadOperand());
                    Expect(')');
                    return path.Length != 0 && (File.Exists(Path.Combine(owner._projectDirectory, path)) || Directory.Exists(Path.Combine(owner._projectDirectory, path)));
                }
                if (Keyword("HasTrailingSlash"))
                {
                    Expect('(');
                    string value = owner.Expand(ReadOperand());
                    Expect(')');
                    return value.EndsWith('/') || value.EndsWith('\\');
                }

                string left = owner.Expand(ReadOperand());
                SkipSpace();
                if (text.AsSpan(_position).StartsWith("==") || text.AsSpan(_position).StartsWith("!="))
                {
                    bool equal = text[_position] == '=';
                    _position += 2;
                    string right = owner.Expand(ReadOperand());
                    return string.Equals(left, right, StringComparison.OrdinalIgnoreCase) == equal;
                }
                if (left.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                if (left.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                throw new ProjectNotSupportedException($"The condition \"{text}\" is evaluated by the .NET SDK.");
            }

            private string ReadOperand()
            {
                SkipSpace();
                if (Peek('\''))
                {
                    int end = text.IndexOf('\'', _position + 1);
                    if (end < 0) throw new ProjectNotSupportedException($"The condition \"{text}\" has an unterminated string.");
                    string value = text[(_position + 1)..end];
                    _position = end + 1;
                    return value;
                }
                int start = _position;
                if (text.AsSpan(_position).StartsWith("$("))
                {
                    _position = MatchClose(text, _position + 1) + 1;
                    return text[start.._position];
                }
                while (_position < text.Length && (char.IsLetterOrDigit(text[_position]) || text[_position] is '_' or '.' or '-'))
                    ++_position;
                if (start == _position) throw new ProjectNotSupportedException($"The condition \"{text}\" is evaluated by the .NET SDK.");
                return text[start.._position];
            }

            private bool Keyword(string word)
            {
                SkipSpace();
                if (_position + word.Length <= text.Length && string.Compare(text, _position, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                    (_position + word.Length == text.Length || !char.IsLetterOrDigit(text[_position + word.Length])))
                {
                    _position += word.Length;
                    return true;
                }
                return false;
            }

            private bool Peek(char c) { SkipSpace(); return _position < text.Length && text[_position] == c; }
            private void Expect(char c) { if (!Peek(c)) throw new ProjectNotSupportedException($"The condition \"{text}\" is evaluated by the .NET SDK."); ++_position; }
            public void ExpectEnd() { SkipSpace(); if (_position != text.Length) throw new ProjectNotSupportedException($"The condition \"{text}\" is evaluated by the .NET SDK."); }
            private void SkipSpace() { while (_position < text.Length && char.IsWhiteSpace(text[_position])) ++_position; }
        }

        // ---- property expansion ----------------------------------------------------------------------------------

        /// Index of the parenthesis closing the one at `open`, skipping quoted strings.
        private static int MatchClose(string text, int open)
        {
            int depth = 0;
            for (int i = open; i < text.Length; ++i)
            {
                char c = text[i];
                if (c is '\'' or '"' or '`')
                {
                    int end = text.IndexOf(c, i + 1);
                    if (end < 0) break;
                    i = end;
                    continue;
                }
                if (c == '(') ++depth;
                else if (c == ')' && --depth == 0) return i;
            }
            throw new ProjectNotSupportedException($"Unbalanced parentheses in \"{text}\".");
        }

        public string Expand(string value)
        {
            if (!value.Contains("$("))
                return value;
            var result = new StringBuilder();
            for (int i = 0; i < value.Length; ++i)
            {
                if (value[i] == '$' && i + 1 < value.Length && value[i + 1] == '(')
                {
                    int close = MatchClose(value, i + 1);
                    result.Append(Stringify(EvaluateExpression(value[(i + 2)..close])));
                    i = close;
                    continue;
                }
                result.Append(value[i]);
            }
            return result.ToString();
        }

        private static string Stringify(object? value) => value switch
        {
            null => string.Empty,
            bool b => b ? "True" : "False",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };

        private object? EvaluateExpression(string expression)
        {
            expression = expression.Trim();
            if (!expression.StartsWith('['))
            {
                if (Regex.IsMatch(expression, @"^[A-Za-z_][A-Za-z0-9_\-]*$"))
                    return Get(expression);
                throw new ProjectNotSupportedException($"The property expression \"$({expression})\" is evaluated by the .NET SDK.");
            }

            int typeEnd = expression.IndexOf(']');
            string type = expression[1..typeEnd].Trim();
            int position = typeEnd + 1;
            if (!expression.AsSpan(position).StartsWith("::"))
                throw new ProjectNotSupportedException($"The property function \"$({expression})\" is evaluated by the .NET SDK.");
            position += 2;
            int nameEnd = expression.IndexOf('(', position);
            string method = expression[position..nameEnd].Trim();
            int argsEnd = MatchClose(expression, nameEnd);
            string[] args = SplitArguments(expression[(nameEnd + 1)..argsEnd]).Select(EvaluateArgument).ToArray();
            object? result = CallStatic(type, method, args, expression);
            return ApplyMembers(result, expression[(argsEnd + 1)..], expression);
        }

        private string EvaluateArgument(string argument)
        {
            argument = argument.Trim();
            if (argument.Length >= 2 && argument[0] is '\'' or '"' or '`' && argument[^1] == argument[0])
                return Expand(argument[1..^1]);
            return Expand(argument);
        }

        private static List<string> SplitArguments(string text)
        {
            var parts = new List<string>();
            if (text.Trim().Length == 0)
                return parts;
            int depth = 0, start = 0;
            for (int i = 0; i < text.Length; ++i)
            {
                char c = text[i];
                if (c is '\'' or '"' or '`') { int end = text.IndexOf(c, i + 1); if (end > 0) i = end; continue; }
                if (c == '(') ++depth;
                else if (c == ')') --depth;
                else if (c == ',' && depth == 0) { parts.Add(text[start..i]); start = i + 1; }
            }
            parts.Add(text[start..]);
            return parts;
        }

        private object? CallStatic(string type, string method, string[] args, string expression)
        {
            string Rooted(string path) => Path.GetFullPath(Path.Combine(_projectDirectory, path));
            switch (type, method, args.Length)
            {
                case ("System.IO.File", "ReadAllText", 1): return File.ReadAllText(Rooted(args[0]));
                case ("System.IO.File", "Exists", 1): return File.Exists(Rooted(args[0]));
                case ("System.IO.Directory", "Exists", 1): return Directory.Exists(Rooted(args[0]));
                case ("System.IO.Path", "Combine", > 0): return Path.Combine(args);
                case ("System.IO.Path", "GetFullPath", 1): return Rooted(args[0]);
                case ("System.IO.Path", "GetDirectoryName", 1): return Path.GetDirectoryName(args[0]) ?? string.Empty;
                case ("System.IO.Path", "GetFileName", 1): return Path.GetFileName(args[0]);
                case ("System.IO.Path", "GetFileNameWithoutExtension", 1): return Path.GetFileNameWithoutExtension(args[0]);
                case ("System.String", "IsNullOrEmpty", 1): return string.IsNullOrEmpty(args[0]);
                case ("System.String", "IsNullOrWhiteSpace", 1): return string.IsNullOrWhiteSpace(args[0]);
                case ("System.Text.RegularExpressions.Regex", "Match", 2): return Regex.Match(args[0], args[1]);
                case ("System.Text.RegularExpressions.Regex", "IsMatch", 2): return Regex.IsMatch(args[0], args[1]);
                case ("System.Text.RegularExpressions.Regex", "Replace", 3): return Regex.Replace(args[0], args[1], args[2]);
                case ("MSBuild", "EnsureTrailingSlash", 1): return args[0].Length == 0 || args[0].EndsWith('/') || args[0].EndsWith('\\') ? args[0] : args[0] + Path.DirectorySeparatorChar;
                case ("MSBuild", "NormalizeDirectory", > 0):
                    return Path.GetFullPath(Path.Combine(args)).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                default:
                    throw new ProjectNotSupportedException($"The property function \"$({expression})\" is evaluated by the .NET SDK.");
            }
        }

        private static object? ApplyMembers(object? value, string chain, string expression)
        {
            int position = 0;
            while (position < chain.Length)
            {
                Match member = Regex.Match(chain[position..], @"^\.(\w+)(?:\[(\d+)\])?");
                if (!member.Success)
                    throw new ProjectNotSupportedException($"The property function \"$({expression})\" is evaluated by the .NET SDK.");
                string name = member.Groups[1].Value;
                value = (value, name) switch
                {
                    (Match m, "Groups") when member.Groups[2].Success => m.Groups[int.Parse(member.Groups[2].Value, CultureInfo.InvariantCulture)],
                    (Match m, "Success") => m.Success,
                    (Group g, "Value") => g.Value,
                    (string s, "Trim") => s.Trim(),
                    (string s, "ToUpperInvariant") => s.ToUpperInvariant(),
                    (string s, "ToLowerInvariant") => s.ToLowerInvariant(),
                    _ => throw new ProjectNotSupportedException($"The property function \"$({expression})\" is evaluated by the .NET SDK."),
                };
                position += member.Length;
                // Method calls such as .Trim() carry an empty argument list.
                if (chain.AsSpan(position).StartsWith("()"))
                    position += 2;
            }
            return value;
        }
    }
}
