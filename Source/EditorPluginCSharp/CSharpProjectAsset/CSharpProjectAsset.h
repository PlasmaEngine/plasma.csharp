#pragma once

#include <Core/Scripting/ScriptDiagnostic.h>
#include <EditorFramework/Assets/SimpleAssetDocument.h>
#include <EditorPluginCSharp/CSharpProjectAsset/CSharpProjectDescriptors.h>

class plObjectCommandAccessor;
class plExposedParameters;

/// plTransformFlags::ReleaseBuild and plAssetDocumentFlags::RebuildForRelease, read and written by value so the package also
/// builds against engines that predate them. Such an engine never sets the release bit and ignores the asset flag.
constexpr plUInt8 g_uiCSharpReleaseBuildTransformBit = PL_BIT(3);
constexpr plUInt8 g_uiCSharpRebuildForReleaseAssetBit = PL_BIT(7);

class PL_EDITORPLUGINCSHARP_DLL plCSharpProjectAssetMetaData : public plReflectedClass
{
  PL_ADD_DYNAMIC_REFLECTION(plCSharpProjectAssetMetaData, plReflectedClass);

public:
  plString m_sDescriptorJson;
  plString m_sProjectFile;
  plString m_sSourceRoot;
  plDynamicArray<plString> m_LastGoodSources;
  plDynamicArray<plUInt64> m_LastGoodSourceHashes;
};

class PL_EDITORPLUGINCSHARP_DLL plCSharpProjectAssetProperties : public plReflectedClass
{
  PL_ADD_DYNAMIC_REFLECTION(plCSharpProjectAssetProperties, plReflectedClass);

public:
  plString m_sProjectFile;
  plString m_sSourceRoot = "Scripts";
  plString m_sBuildConfiguration = "Development";
  plString m_sBindingManifest = "Intermediate/PlasmaBindings.json";
  bool m_bUsePersistentCompiler = true;

  plString m_sLastGoodDescriptorJson;
  plDynamicArray<plString> m_LastGoodSources;
  plDynamicArray<plUInt64> m_LastGoodSourceHashes;
  plDynamicArray<plString> m_LastGoodFiles;
  plString m_sLastGoodEntryAssembly;
  plUInt64 m_uiLastGoodBindingSchemaHash = 0;
  /// Fingerprint of the .csproj that produced m_sLastGoodEntryAssembly. While it matches, the target
  /// assembly name is reused instead of asking MSBuild for it in a second process.
  plUInt64 m_uiLastGoodProjectFileHash = 0;
  /// Fingerprint of the assembly m_sLastGoodDescriptorJson was extracted from. While it matches, the
  /// descriptor inspector does not have to run.
  plUInt64 m_uiLastGoodEntryAssemblyHash = 0;
  plString m_sBuildDiagnostics;
  plUInt64 m_uiBuildRequest = 0;
};

class PL_EDITORPLUGINCSHARP_DLL plCSharpProjectAssetDocument : public plSimpleAssetDocument<plCSharpProjectAssetProperties>
{
  PL_ADD_DYNAMIC_REFLECTION(plCSharpProjectAssetDocument, plSimpleAssetDocument<plCSharpProjectAssetProperties>);

public:
  plCSharpProjectAssetDocument(plStringView sDocumentPath);

  plTransformStatus BuildProject();
  plStatus QueueBuildProject();
  /// \brief Copies the project's restored NuGet packages and built project references into Libraries/ and records them
  /// in Libraries/vendor.lock.json, so the bundled compiler can build the project and a release can ship it.
  /// Needs the .NET SDK (it restores and builds with it); the machines that only compile afterwards do not.
  plStatus VendorDependencies();
  void OpenProject();
  void OpenScript();
  void OpenScript(plStringView sScriptFile);
  plStatus OpenScriptInIDE(plStringView sScriptFile, plUInt32 uiLine = 0, plUInt32 uiColumn = 0);

  /// \brief Whether the file is below <project>/EditorScripts. Those sources belong to no C# project asset.
  static bool IsEditorScript(plStringView sScriptFile);

  /// \brief Opens an editor script in the configured IDE together with EditorScripts.csproj, the project that compiles it.
  static plStatus OpenEditorScriptInIDE(plStringView sScriptFile, plUInt32 uiLine = 0, plUInt32 uiColumn = 0);

  /// \brief Shows the compiler output of a build that failed in an asset processor on the Problems page, as a build in
  /// the editor would.
  void ShowBackgroundBuildDiagnostics(plStringView sDiagnostics) { UpdateDiagnostics(sDiagnostics); }

  /// \brief The compiler's errors and warnings of a build log as script diagnostics, one per distinct place and code.
  static void ParseBuildDiagnostics(plStringView sDiagnostics, plDynamicArray<plScriptDiagnostic>& out_diagnostics);

  /// \brief Opens a C# problem or stack frame in the configured IDE at its line (the script tools' opener for "C#").
  static bool OpenLocation(const plScriptDiagnostic& location);
  void CreateScript();

  static plStatus UpdateBindingSchemaStamp(bool* out_pWasWritten = nullptr);
  static plStatus UpdateSourceDependencyStamp(bool* out_pWasWritten = nullptr);
  static void InvalidateBindingSchemaCache();
  static plStatus GetSourceDependencyStampPath(plStringBuilder& out_sPath);
  static plExposedParameters* CreateExposedParameters(
    const plCSharpClassDescriptor& classDescriptor, const plUuid& assetGuid);

protected:
  virtual void InitializeAfterLoading(bool bFirstTimeCreation) override;
  virtual plTransformStatus InternalTransformAsset(const char* szTargetFile, plStringView sOutputTag, const plPlatformProfile* pAssetProfile,
    const plAssetFileHeader& AssetHeader, plBitflags<plTransformFlags> transformFlags) override;
  virtual plTransformStatus InternalTransformAsset(plStreamWriter& stream, plStringView sOutputTag, const plPlatformProfile* pAssetProfile,
    const plAssetFileHeader& AssetHeader, plBitflags<plTransformFlags> transformFlags) override;
  virtual void UpdateAssetDocumentInfo(plAssetDocumentInfo* pInfo) const override;

private:
  struct BuildFile
  {
    plString m_sRelativePath;
    plDynamicArray<plUInt8> m_Data;
  };

  plStatus ResolveProjectFile(plStringBuilder& out_sProjectFile) const;
  plStatus ResolveSourceRoot(plStringView sProjectFile, plStringBuilder& out_sSourceRoot) const;
  plStatus ResolveBindingManifest(plStringView sProjectFile, plStringBuilder& out_sBindingManifest) const;
  plStatus ExportBindingManifest(plStringView sBindingManifest, plUInt64& out_uiSchemaHash) const;
  /// \a bRelease builds for a project export: always the bundled, pinned compiler, whatever SDK is installed and
  /// whatever PLASMA_CSHARP_COMPILER says, and never the `dotnet build` fallback.
  plStatus RunProjectBuild(plStringView sProjectFile, plStringView sBindingManifest,
    plStringView sOutputDirectory, plStringBuilder& out_sDiagnostics, bool bUseCli = false, bool bRelease = false) const;
  /// Resolves the built assembly. \a sCachedTargetFileName short-circuits the MSBuild property query
  /// when the project file has not changed since it produced that name.
  plStatus FindEntryAssembly(plStringView sProjectFile, plStringView sOutputDirectory,
    plStringView sCachedTargetFileName, plStringBuilder& out_sEntryAssembly) const;
  plStatus HashFileContents(plStringView sFile, plUInt64& out_uiHash) const;
  plStatus RunInspector(plStringView sEntryAssembly, plStringView sDescriptorFile, plStringBuilder& inout_sDiagnostics) const;
  plStatus GatherBuildFiles(plStringView sOutputDirectory, plDynamicArray<BuildFile>& out_files, plDynamicArray<plString>& out_relativeFiles) const;
  plStatus GatherSourceFiles(plStringView sSourceRoot, plDynamicArray<plString>& out_relativeSources) const;
  plStatus GatherSourceHashes(plStringView sSourceRoot, const plDynamicArray<plString>& sourceFiles,
    plDynamicArray<plUInt64>& out_sourceHashes) const;
  plStatus ReadTextFile(plStringView sFile, plStringBuilder& out_sText) const;
  plStatus WriteTextFile(plStringView sFile, plStringView sText) const;
  plStatus CreateScriptFile(plStringView sSourceRoot, plStringView sClassName, plStringBuilder& out_sScriptFile) const;
  plStatus CreateInitialProject();
  static plStatus GetBindingSchemaStampPath(plStringBuilder& out_sPath);
  plUInt64 ComputeTransformSettingsHash() const;
  plStatus UpdateBuildCache(plObjectCommandAccessor& accessor, plStringView sDescriptorJson, const plDynamicArray<plString>& sourceFiles,
    const plDynamicArray<plUInt64>& sourceHashes, const plDynamicArray<plString>& buildFiles, plStringView sEntryAssembly,
    plUInt64 uiSchemaHash, plUInt64 uiProjectFileHash, plUInt64 uiEntryAssemblyHash, plStringView sDiagnostics);
  void UpdateDiagnostics(plStringView sDiagnostics);
  void LogBuildOutput(plStringView sDiagnostics, bool bBuildFailed) const;
  void ReportBuildDiagnostics(plStringView sDiagnostics) const;

  plString m_sPreparedEntryAssembly;
  plUInt64 m_uiPreparedBindingSchemaHash = 0;
  plDynamicArray<BuildFile> m_PreparedFiles;
  plDynamicArray<plCSharpClassDescriptor> m_PreparedClasses;
};
