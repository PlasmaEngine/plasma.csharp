param(
  [Parameter(Mandatory = $true)][string]$ProjectRoot,
  [Parameter(Mandatory = $true)][string]$OutputDirectory,
  [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
# The tools share ScriptCore's intermediate files. Restore and build them sequentially.
foreach ($tool in @('Plasma.ScriptInspector', 'Plasma.ScriptCompiler')) {
  $project = Join-Path $ProjectRoot "Source/EditorManaged/$tool/$tool.csproj"
  & dotnet build $project --nologo --configuration $Configuration --output $OutputDirectory
  if ($LASTEXITCODE -ne 0) { throw "Building $tool failed ($LASTEXITCODE)." }
}
# Build the C# editor scripting SDK and host into CSharp/Editor (editor component only; excluded from game exports).
$editorOutput = Join-Path (Split-Path $OutputDirectory -Parent) 'Editor'
$editorHostProject = Join-Path $ProjectRoot 'Source/CSharpPlugin/Managed/Plasma.EditorHost/Plasma.EditorHost.csproj'
& dotnet build $editorHostProject --nologo --configuration $Configuration --output $editorOutput
if ($LASTEXITCODE -ne 0) { throw "Building Plasma.EditorHost failed ($LASTEXITCODE)." }
