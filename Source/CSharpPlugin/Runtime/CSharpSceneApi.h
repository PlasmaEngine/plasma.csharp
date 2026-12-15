#pragma once

#include <CSharpPlugin/CSharpPluginDLL.h>
#include <CSharpPlugin/Hosting/CSharpAbi.h>

/// Supplies the "Plasma.Scene" extension table returned by plCSharpHost's QueryExtension: hierarchy, components,
/// object creation, spatial and physics queries, typed messages, assets, the main camera, random numbers, the world
/// clock and profiling scopes.
///
/// Every entry works on the world of the calling script's execution scope. Objects handed back are registered
/// like the results of reflected calls, so they follow the same lifetime and world checks.
class PL_CSHARPPLUGIN_DLL plCSharpSceneApi
{
public:
  static const plCSharpSceneApiV1* GetApi();

  /// Releases the assets kept loaded by PreloadAsset. Called when the C# host shuts down.
  static void Shutdown();
};
