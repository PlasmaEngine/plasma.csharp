#pragma once

#include <EditorPluginCSharp/EditorPluginCSharpDLL.h>
#include <Foundation/Strings/StringBuilder.h>

struct plProcessOptions;

/// \brief Where this plugin's C# payload lives.
///
/// The payload - managed assemblies, tools, and the optional private .NET runtime - ships beside
/// the plugin, and where that is depends on how the plugin got here. In an engine build it is the
/// application directory; installed from a package it is <store>/<id>/<version>/Bin/<config>.
/// Asking the module where it lives covers both without either layout having to know about the
/// other.
struct PL_EDITORPLUGINCSHARP_DLL plCSharpEditorPaths
{
  /// \brief The directory holding the "CSharp" payload folder.
  ///
  /// Beside this plugin first, then the application directory. The fallback is not merely
  /// defensive: a bundle with %LoadCopy{true} is loaded from a copy elsewhere, and that copy has
  /// no payload next to it.
  static plStringBuilder FindPayloadRoot();

  /// \brief Points a CSharp/Tools apphost (compiler, inspector) at the bundled .NET runtime when it is installed.
  ///
  /// An apphost looks beside itself, then in DOTNET_ROOT, then at a registered install. The bundled runtime is in
  /// neither the first nor the last place, so on a machine with no .NET installed the tools only start through this.
  /// Without the bundled runtime, the registered install is used as before.
  static void UseBundledRuntime(plProcessOptions& ref_options);
};
