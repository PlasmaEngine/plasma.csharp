#pragma once

#include <Foundation/Basics.h>

#include <cstddef>

#if PL_ENABLED(PL_PLATFORM_WINDOWS)
#  define PL_CSHARP_CALL __cdecl
#else
#  define PL_CSHARP_CALL
#endif

constexpr plUInt32 PL_CSHARP_ABI_VERSION = 1;
constexpr plUInt32 PL_CSHARP_VALUE_LAYOUT_VERSION = 2;

enum class plCSharpStatus : plInt32
{
  Success = 0,
  InvalidArgument = 1,
  AbiMismatch = 2,
  NotInitialized = 3,
  RuntimeLoadFailed = 4,
  AssemblyLoadFailed = 5,
  GenerationNotFound = 6,
  GenerationInUse = 7,
  TypeNotFound = 8,
  InstanceNotFound = 9,
  MemberNotFound = 10,
  InvalidValue = 11,
  ManagedException = 12,
  UnloadIncomplete = 13,
  BufferTooSmall = 14,
  Unsupported = 15,
};

enum class plCSharpLogLevel : plUInt32
{
  Debug = 0,
  Info = 1,
  Warning = 2,
  Error = 3,
  Dev = 4,
  Success = 5,
  SeriousWarning = 6,
};

enum class plCSharpValueKind : plUInt32
{
  Null,
  Boolean,
  Int64,
  UInt64,
  Double,
  Utf8String,
  ObjectHandle,
  ByteSpan,
  /// Payload 0 points to an array of plCSharpValue, payload 1 is the element count. Releasing it
  /// releases every element first.
  ValueArray,
};

enum class plCSharpValueFlags : plUInt32
{
  None = 0,
  ManagedOwned = PL_BIT(0),
  /// A ByteSpan whose bytes are stored in the two payload words themselves (at most 16 bytes); its
  /// value-type tag gives the size. Nothing to release.
  InlineBytes = PL_BIT(1),
  ObjectKindWorld = 1u << 8,
  ObjectKindGameObject = 2u << 8,
  ObjectKindComponent = 3u << 8,
  ObjectKindResource = 4u << 8,
  ObjectKindReflectedObject = 5u << 8,
};

/// Bits 16..23 of a ByteSpan value's flags name the value type it holds. An untyped (plVariant)
/// slot has no expected type to size the bytes against, so it decodes them by this tag.
enum class plCSharpByteSpanType : plUInt8
{
  None = 0,
  Time,
  Angle,
  Vec2,
  Vec2U32,
  Vec3,
  Vec4,
  Quat,
  Color,
  Transform,
  // Appended in 1.7.0. New tags only ever go last: the numbers are part of the value ABI.
  Mat3,
  Mat4,
  Uuid,
};

constexpr plUInt32 plCSharpByteSpanTypeShift = 16;

inline plCSharpValueFlags plCSharpEncodeByteSpanType(plCSharpValueFlags flags, plCSharpByteSpanType type)
{
  return static_cast<plCSharpValueFlags>(static_cast<plUInt32>(flags) | (static_cast<plUInt32>(type) << plCSharpByteSpanTypeShift));
}

inline plCSharpByteSpanType plCSharpDecodeByteSpanType(plCSharpValueFlags flags)
{
  return static_cast<plCSharpByteSpanType>((static_cast<plUInt32>(flags) >> plCSharpByteSpanTypeShift) & 0xFFu);
}

/// The size of a tagged value type, as laid out on both sides of the boundary; 0 for None.
inline plUInt32 plCSharpByteSpanTypeSize(plCSharpByteSpanType type)
{
  switch (type)
  {
    case plCSharpByteSpanType::Time:
      return 8;
    case plCSharpByteSpanType::Angle:
      return 4;
    case plCSharpByteSpanType::Vec2:
    case plCSharpByteSpanType::Vec2U32:
      return 8;
    case plCSharpByteSpanType::Vec3:
      return 12;
    case plCSharpByteSpanType::Vec4:
    case plCSharpByteSpanType::Quat:
    case plCSharpByteSpanType::Color:
      return 16;
    case plCSharpByteSpanType::Transform:
      return 40;
    case plCSharpByteSpanType::Mat3:
      return 36;
    case plCSharpByteSpanType::Mat4:
      return 64;
    case plCSharpByteSpanType::Uuid:
      return 16;
    default:
      return 0;
  }
}

struct plCSharpUtf8Span
{
  const char* m_pData = nullptr;
  plUInt32 m_uiLength = 0;
  plUInt32 m_uiReserved = 0;
};

struct plCSharpBuffer
{
  void* m_pData = nullptr;
  plUInt32 m_uiSize = 0;
  plUInt32 m_uiCapacity = 0;
  plUInt64 m_uiOwnerToken = 0;
};

struct plCSharpObjectHandle
{
  plUInt64 m_uiValue = 0;
  plUInt64 m_uiGeneration = 0;
  plUInt32 m_uiKind = 0;
  plUInt32 m_uiReserved = 0;
};

/// Fixed-layout value passed across the native/managed boundary.
/// For strings and byte spans, payload 0 is a pointer and payload 1 is the byte count.
struct plCSharpValue
{
  plCSharpValueKind m_Kind = plCSharpValueKind::Null;
  plCSharpValueFlags m_Flags = plCSharpValueFlags::None;
  plUInt64 m_uiPayload0 = 0;
  plUInt64 m_uiPayload1 = 0;
};

inline bool plCSharpHasInlineBytes(const plCSharpValue& value)
{
  return (static_cast<plUInt32>(value.m_Flags) & static_cast<plUInt32>(plCSharpValueFlags::InlineBytes)) != 0;
}

/// The bytes of a ByteSpan value, whether stored inline or behind its pointer.
inline const void* plCSharpGetBytes(const plCSharpValue& value, plUInt64& out_uiSize)
{
  if (plCSharpHasInlineBytes(value))
  {
    out_uiSize = plCSharpByteSpanTypeSize(plCSharpDecodeByteSpanType(value.m_Flags));
    return &value.m_uiPayload0;
  }

  out_uiSize = value.m_uiPayload1;
  return reinterpret_cast<const void*>(value.m_uiPayload0);
}

struct plCSharpGenerationLoadDesc
{
  plUInt32 m_uiSize = sizeof(plCSharpGenerationLoadDesc);
  plUInt32 m_uiVersion = 1;
  plUInt32 m_uiFlags = 0;
  plUInt32 m_uiReserved = 0;
  plCSharpUtf8Span m_AssemblyPath;
  plCSharpUtf8Span m_ShadowCopyRoot;
};

struct plCSharpInstanceCreateDesc
{
  plUInt32 m_uiSize = sizeof(plCSharpInstanceCreateDesc);
  plUInt32 m_uiVersion = 1;
  plUInt64 m_uiGeneration = 0;
  plUInt64 m_uiTypeId = 0;
  plCSharpObjectHandle m_Owner;
  plCSharpObjectHandle m_World;
  plCSharpObjectHandle m_OwnerComponent;
};

struct plCSharpUnloadReport
{
  plUInt32 m_uiSize = sizeof(plCSharpUnloadReport);
  plUInt32 m_uiVersion = 1;
  plUInt32 m_bLoadContextAlive = 0;
  plUInt32 m_uiGcCycles = 0;
  plUInt32 m_uiLiveInstances = 0;
  plUInt32 m_uiReserved = 0;
};

/// Native callbacks consumed by the permanent managed bootstrap and, later, generated engine bindings.
struct plCSharpNativeApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpNativeApiV1);
  plUInt32 m_uiVersion = PL_CSHARP_ABI_VERSION;
  plUInt32 m_uiPointerSize = sizeof(void*);
  plUInt32 m_uiValueLayoutVersion = PL_CSHARP_VALUE_LAYOUT_VERSION;

  plCSharpStatus(PL_CSHARP_CALL* m_Log)(plCSharpLogLevel level, plCSharpUtf8Span message) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_ValidateObject)(plCSharpObjectHandle object, plUInt32 uiExpectedKind) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_InvokeReflected)(plUInt64 uiFunctionId, plCSharpObjectHandle target,
    const plCSharpValue* pArguments, plUInt32 uiArgumentCount, plCSharpValue* out_pResult) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_ReleaseNativeValue)(plCSharpValue* pValue) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_QueryExtension)(plCSharpUtf8Span name, plUInt32 uiMinimumVersion, void** out_ppApi) = nullptr;

  /// M0-only round-trip probe. Kept at the tail so production consumers can ignore it by table size.
  plCSharpStatus(PL_CSHARP_CALL* m_M0Probe)(plInt64 iInput, plInt64* out_pOutput) = nullptr;
};

enum class plCSharpMessageRouting : plUInt32
{
  Direct,
  Recursive,
  Event,
};

/// Optional world/message operations kept behind QueryExtension so the stable
/// host ABI does not grow whenever a gameplay convenience is added.
struct plCSharpWorldApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpWorldApiV1);
  plUInt32 m_uiVersion = 2;

  plCSharpStatus(PL_CSHARP_CALL* m_SendMessage)(
    plCSharpObjectHandle target,
    plCSharpObjectHandle senderComponent,
    plCSharpUtf8Span nativeTypeName,
    plCSharpUtf8Span payloadJson,
    plCSharpMessageRouting routing) = nullptr;

  /// Routes an object stored in the synchronous managed-message registry.
  plCSharpStatus(PL_CSHARP_CALL* m_SendManagedMessage)(
    plCSharpObjectHandle target,
    plCSharpObjectHandle senderComponent,
    plUInt64 uiMessageId,
    plUInt64 uiPayloadToken,
    plCSharpMessageRouting routing) = nullptr;
};

// Debug-renderer value types. These mirror plVec3/plColor/plTransform and plDebugRenderer's Line and
// Triangle exactly, so arrays cross the boundary as raw memory and are reinterpreted rather than
// converted. CSharpDebugApi.cpp static_asserts every one of these against the engine type it mirrors.

struct plCSharpDebugVec2
{
  float m_fX = 0.0f;
  float m_fY = 0.0f;
};

struct plCSharpDebugVec3
{
  float m_fX = 0.0f;
  float m_fY = 0.0f;
  float m_fZ = 0.0f;
};

struct plCSharpDebugColor
{
  float m_fR = 0.0f;
  float m_fG = 0.0f;
  float m_fB = 0.0f;
  float m_fA = 1.0f;
};

struct plCSharpDebugTransform
{
  plCSharpDebugVec3 m_Position;
  float m_Rotation[4] = {0.0f, 0.0f, 0.0f, 1.0f};
  plCSharpDebugVec3 m_Scale = {1.0f, 1.0f, 1.0f};
};

struct plCSharpDebugLine
{
  plCSharpDebugVec3 m_Start;
  plCSharpDebugVec3 m_End;
  plCSharpDebugColor m_StartColor;
  plCSharpDebugColor m_EndColor;
};

struct plCSharpDebugTriangle
{
  plCSharpDebugVec3 m_Positions[3];
  plCSharpDebugColor m_Color;
};

enum class plCSharpDebugLineMode : plUInt32
{
  World = 0,
  /// Always on top of scene geometry, with distance fade-out.
  Occluded = 1,
  /// Screen space; coordinates are pixels.
  Screen2D = 2,
};

enum class plCSharpDebugBoxStyle : plUInt32
{
  Lines = 0,
  Solid = 1,
  Corners = 2,
};

/// Direct debug-rendering entry points, kept behind QueryExtension like plCSharpWorldApiV1.
///
/// These exist next to the reflected plScriptExtensionClass_Debug bindings rather than replacing
/// them: the reflected path boxes every argument and allocates per call, which is the wrong shape for
/// something invoked once per drawn line. The world is taken from the active script execution scope,
/// so it is never passed across the boundary.
struct plCSharpDebugApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpDebugApiV1);
  plUInt32 m_uiVersion = 1;

  plCSharpStatus(PL_CSHARP_CALL* m_DrawLines)(const plCSharpDebugLine* pLines, plUInt32 uiCount,
    plCSharpDebugColor color, const plCSharpDebugTransform* pTransform, plCSharpDebugLineMode mode) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_AddPersistentLines)(const plCSharpDebugLine* pLines, plUInt32 uiCount,
    plCSharpDebugColor color, const plCSharpDebugTransform* pTransform, double fDurationSeconds) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawTriangles)(const plCSharpDebugTriangle* pTriangles, plUInt32 uiCount,
    plCSharpDebugColor color) = nullptr;

  plCSharpStatus(PL_CSHARP_CALL* m_DrawCross)(plCSharpDebugVec3 vPosition, float fLineLength,
    plCSharpDebugColor color, const plCSharpDebugTransform* pTransform) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawBox)(plCSharpDebugVec3 vCenter, plCSharpDebugVec3 vHalfExtents,
    plCSharpDebugColor color, const plCSharpDebugTransform* pTransform, plCSharpDebugBoxStyle style,
    float fCornerFraction) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawSphere)(plCSharpDebugVec3 vCenter, float fRadius,
    plCSharpDebugColor color, const plCSharpDebugTransform* pTransform) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawCapsuleZ)(float fLength, float fRadius,
    plCSharpDebugColor color, const plCSharpDebugTransform* pTransform) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawCylinderZ)(float fLength, float fRadius,
    plCSharpDebugColor color, const plCSharpDebugTransform* pTransform) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawFrustum)(const plCSharpDebugTransform* pTransform,
    float fFovXDegrees, float fFovYDegrees, float fNear, float fFar, plCSharpDebugColor color,
    plUInt32 bDrawPlaneNormals) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawCylinder)(float fRadiusStart, float fRadiusEnd, float fLength,
    plCSharpDebugColor solidColor, plCSharpDebugColor lineColor, const plCSharpDebugTransform* pTransform,
    plUInt32 bCapStart, plUInt32 bCapEnd, plUInt32 uiCylinderAxis) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawArrow)(float fSize, plCSharpDebugColor color,
    const plCSharpDebugTransform* pTransform, plCSharpDebugVec3 vForwardAxis) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawAngle)(float fStartDegrees, float fEndDegrees,
    plCSharpDebugColor solidColor, plCSharpDebugColor lineColor, const plCSharpDebugTransform* pTransform,
    plCSharpDebugVec3 vForwardAxis, plCSharpDebugVec3 vRotationAxis) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawOpeningCone)(float fHalfAngleDegrees, plCSharpDebugColor colorInside,
    plCSharpDebugColor colorOutside, const plCSharpDebugTransform* pTransform, plCSharpDebugVec3 vForwardAxis) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawLimitCone)(float fHalfAngle1Degrees, float fHalfAngle2Degrees,
    plCSharpDebugColor solidColor, plCSharpDebugColor lineColor, const plCSharpDebugTransform* pTransform) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawRectangle2D)(float fX, float fY, float fWidth, float fHeight,
    float fDepth, plCSharpDebugColor color, plUInt32 bLinesOnly) = nullptr;

  plCSharpStatus(PL_CSHARP_CALL* m_DrawText2D)(plCSharpUtf8Span text, plInt32 iPositionX, plInt32 iPositionY,
    plUInt32 uiSizeInPixel, plUInt32 uiHorizontalAlignment, plUInt32 uiVerticalAlignment,
    plCSharpDebugColor color, plUInt32* out_pLineCount) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawText3D)(plCSharpUtf8Span text, plCSharpDebugVec3 vPosition,
    plUInt32 uiSizeInPixel, plUInt32 uiHorizontalAlignment, plUInt32 uiVerticalAlignment,
    plUInt32 bDepthTest, plCSharpDebugColor color, plUInt32* out_pLineCount) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawText3DInWorld)(plCSharpUtf8Span text,
    const plCSharpDebugTransform* pTransform, float fGlyphSize, plUInt32 uiHorizontalAlignment,
    plUInt32 uiVerticalAlignment, plCSharpDebugColor color, plUInt32* out_pLineCount) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DrawInfoText)(plUInt32 uiPlacement, plCSharpUtf8Span groupName,
    plCSharpUtf8Span text, plCSharpDebugColor color) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_AddPersistentInfoText)(plUInt32 uiPlacement, plCSharpUtf8Span text,
    double fDurationSeconds, plCSharpDebugColor color) = nullptr;

  plCSharpStatus(PL_CSHARP_CALL* m_AddPersistentCross)(float fSize, plCSharpDebugColor color,
    const plCSharpDebugTransform* pTransform, double fDurationSeconds) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_AddPersistentSphere)(float fRadius, plCSharpDebugColor color,
    const plCSharpDebugTransform* pTransform, double fDurationSeconds) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_AddPersistentBox)(plCSharpDebugVec3 vHalfExtents, plCSharpDebugColor color,
    const plCSharpDebugTransform* pTransform, double fDurationSeconds) = nullptr;

  plCSharpStatus(PL_CSHARP_CALL* m_GetTextMetrics)(plUInt32 uiSizeInPixel, float* out_pGlyphWidth,
    float* out_pLineHeight, float* out_pTextScale) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_SetTextScale)(float fScale) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetResolution)(plCSharpDebugVec2* out_pResolution) = nullptr;
};

/// Describes an object for plCSharpSceneApiV1::m_CreateObject. Empty spans and an empty parent handle mean "not set".
struct plCSharpSceneObjectDesc
{
  plCSharpUtf8Span m_Name;
  plCSharpUtf8Span m_GlobalKey;
  /// Tags separated by ';'.
  plCSharpUtf8Span m_Tags;
  plCSharpObjectHandle m_Parent;
  float m_LocalPosition[3] = {0.0f, 0.0f, 0.0f};
  float m_LocalRotation[4] = {0.0f, 0.0f, 0.0f, 1.0f};
  float m_LocalScale[3] = {1.0f, 1.0f, 1.0f};
  plUInt32 m_bDynamic = 0;
  plUInt32 m_bActive = 1;
};

enum class plCSharpSceneShape : plUInt32
{
  Ray = 0,
  Sphere = 1,
  Box = 2,
  Capsule = 3,
};

enum class plCSharpSceneQueryFlags : plUInt32
{
  None = 0,
  AllHits = PL_BIT(0),
  IgnoreInitialOverlap = PL_BIT(1),
};

/// A physics cast or overlap. Rays and sweeps use start, direction and distance; overlaps use start as the shape centre.
struct plCSharpScenePhysicsQuery
{
  float m_Start[3] = {0.0f, 0.0f, 0.0f};
  float m_Direction[3] = {1.0f, 0.0f, 0.0f};
  float m_fDistance = 0.0f;
  plCSharpSceneShape m_Shape = plCSharpSceneShape::Ray;
  /// Sphere: radius in [0]. Box: half extents in [0..2]. Capsule: radius in [0], cylinder height in [1].
  float m_ShapeParams[4] = {0.0f, 0.0f, 0.0f, 0.0f};
  float m_Rotation[4] = {0.0f, 0.0f, 0.0f, 1.0f};
  plUInt32 m_uiCollisionLayer = 0;
  plUInt32 m_uiShapeTypes = 0xFFFFFFFFu;
  plUInt32 m_uiIgnoreCount = 0;
  plCSharpSceneQueryFlags m_Flags = plCSharpSceneQueryFlags::None;
  /// Hits on these objects or their children are skipped.
  plCSharpObjectHandle m_Ignore[4];
};

struct plCSharpSceneHit
{
  float m_Position[3] = {0.0f, 0.0f, 0.0f};
  float m_Normal[3] = {0.0f, 0.0f, 0.0f};
  float m_fDistance = 0.0f;
  plUInt32 m_uiShapeId = 0xFFFFFFFFu;
  /// The object of the hit body (actor). Empty when that object is not in the calling script's world.
  plCSharpObjectHandle m_Object;
  /// The object the hit shape is attached to, which can be a child of m_Object.
  plCSharpObjectHandle m_ShapeObject;
};

struct plCSharpSceneCameraInfo
{
  float m_Position[3] = {0.0f, 0.0f, 0.0f};
  float m_Forward[3] = {1.0f, 0.0f, 0.0f};
  float m_Up[3] = {0.0f, 0.0f, 1.0f};
  float m_Right[3] = {0.0f, 1.0f, 0.0f};
  /// Vertical field of view in radians; 0 for orthographic cameras.
  float m_fFovY = 0.0f;
  float m_fNearPlane = 0.0f;
  float m_fFarPlane = 0.0f;
  /// x, y, width, height in pixels.
  float m_Viewport[4] = {0.0f, 0.0f, 0.0f, 0.0f};
  plUInt32 m_uiOrthographic = 0;
};

/// World, hierarchy, query, asset, camera and profiling entry points for managed code: "Plasma.Scene" behind the
/// native QueryExtension. Every entry works in the world of the calling script's execution scope and fails with
/// plCSharpStatus::NotInitialized outside a script call.
///
/// List results go into caller-provided arrays. *out_pTotal always receives the full count, which can be larger
/// than the capacity: the caller grows its array and asks again.
struct plCSharpSceneApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpSceneApiV1);
  plUInt32 m_uiVersion = 1;

  // ---- hierarchy
  plCSharpStatus(PL_CSHARP_CALL* m_GetChildren)(plCSharpObjectHandle object, plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetRoot)(plCSharpObjectHandle object, plCSharpObjectHandle* out_pRoot) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_IsDescendantOf)(plCSharpObjectHandle object, plCSharpObjectHandle ancestor, plUInt32* out_pResult) = nullptr;

  // ---- components
  /// Resolves a reflected type name to the id the component entries take (its RTTI name hash).
  plCSharpStatus(PL_CSHARP_CALL* m_ResolveType)(plCSharpUtf8Span typeName, plUInt64* out_pTypeId) = nullptr;
  /// uiSearch: 0 = the object, 1 = the object and its children (depth first), 2 = the object and its parents.
  /// uiFlags: bit 0 = exact type only, bit 1 = include inactive components. A type id of 0 matches every component.
  plCSharpStatus(PL_CSHARP_CALL* m_GetComponents)(plCSharpObjectHandle object, plUInt64 uiTypeId, plUInt32 uiSearch, plUInt32 uiFlags,
    plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetWorldComponents)(plUInt64 uiTypeId, plUInt32 uiFlags,
    plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetComponentActiveFlag)(plCSharpObjectHandle component, plUInt32* out_pActive) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_SetComponentActiveFlag)(plCSharpObjectHandle component, plUInt32 uiActive) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DeleteComponent)(plCSharpObjectHandle component) = nullptr;

  // ---- objects
  plCSharpStatus(PL_CSHARP_CALL* m_CreateObject)(const plCSharpSceneObjectDesc* pDesc, plCSharpObjectHandle* out_pObject) = nullptr;
  /// A delay of 0 deletes at the end of the frame, so a script can delete its own object. Otherwise a delayed message deletes it.
  plCSharpStatus(PL_CSHARP_CALL* m_DeleteObject)(plCSharpObjectHandle object, plUInt32 uiDeleteEmptyParents, double fDelaySeconds) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_FindObjectsByName)(plCSharpUtf8Span name, plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_FindObjectsWithTag)(plCSharpUtf8Span tag, plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;

  // ---- spatial
  plCSharpStatus(PL_CSHARP_CALL* m_ResolveSpatialCategory)(plCSharpUtf8Span name, plUInt32* out_pBitmask) = nullptr;
  /// uiShape is plCSharpSceneShape::Sphere (radius in pExtents[0]) or ::Box (half extents).
  plCSharpStatus(PL_CSHARP_CALL* m_QuerySpatial)(plCSharpSceneShape shape, const float* pCenter, const float* pExtents, plUInt32 uiCategoryBitmask,
    plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;

  // ---- physics
  plCSharpStatus(PL_CSHARP_CALL* m_GetCollisionLayer)(plCSharpUtf8Span name, plUInt32* out_pLayer) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetGravity)(float* out_pGravity) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_PhysicsCast)(const plCSharpScenePhysicsQuery* pQuery, plCSharpSceneHit* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_PhysicsOverlap)(const plCSharpScenePhysicsQuery* pQuery, plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;

  // ---- messages
  /// Creates the reflected message type by name and fills it from (binding property id, value) pairs.
  /// The target is a game object or a component. uiRouting: 0 = direct, 1 = recursive (objects only), 2 = event (send only).
  /// A negative delay sends now; otherwise the message is posted with that delay to the queue uiQueue (plObjectMsgQueueType).
  plCSharpStatus(PL_CSHARP_CALL* m_SendTypedMessage)(plCSharpObjectHandle target, plCSharpObjectHandle sender, plCSharpUtf8Span typeName,
    const plUInt64* pPropertyIds, const plCSharpValue* pValues, plUInt32 uiValueCount, plUInt32 uiRouting, double fDelaySeconds, plUInt32 uiQueue) = nullptr;

  // ---- assets
  /// Starts loading an asset and keeps it referenced until the world ends or the package unloads. out_pState is a plResourceState.
  plCSharpStatus(PL_CSHARP_CALL* m_PreloadAsset)(plCSharpUtf8Span resourceType, plCSharpUtf8Span asset, plUInt32* out_pState) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetAssetState)(plCSharpUtf8Span resourceType, plCSharpUtf8Span asset, plUInt32* out_pState) = nullptr;
  /// Instantiates a prefab. With a parent, the transform is local to it; otherwise global. Returns the created root objects.
  /// Never call it again to fetch roots that did not fit: that spawns the prefab a second time. Use m_TakeInstantiatedRoots.
  plCSharpStatus(PL_CSHARP_CALL* m_InstantiatePrefab)(plCSharpUtf8Span prefab, const plCSharpDebugTransform* pTransform, plCSharpObjectHandle parent,
    plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;
  /// All root objects of the last prefab this thread instantiated, still alive. Spawns nothing; returns them once.
  plCSharpStatus(PL_CSHARP_CALL* m_TakeInstantiatedRoots)(plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal) = nullptr;
  /// Sends plMsgSetMeshMaterial to an object (and its components) or one component.
  plCSharpStatus(PL_CSHARP_CALL* m_SetMeshMaterial)(plCSharpObjectHandle target, plUInt32 uiSlot, plCSharpUtf8Span material) = nullptr;

  // ---- camera
  /// Unsupported when the world has no main view (headless, server, a world without a camera).
  plCSharpStatus(PL_CSHARP_CALL* m_GetMainCamera)(plCSharpSceneCameraInfo* out_pInfo) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_ScreenToRay)(float fScreenX, float fScreenY, float* out_pStart, float* out_pDirection) = nullptr;
  /// out_pScreen receives x, y in pixels and depth in [0] .. [2]; Unsupported when the point is behind the camera.
  plCSharpStatus(PL_CSHARP_CALL* m_WorldToScreen)(const float* pPosition, float* out_pScreen) = nullptr;

  // ---- random and clock
  plCSharpStatus(PL_CSHARP_CALL* m_RandomDouble)(double fMin, double fMax, double* out_pValue) = nullptr;
  /// Inclusive range.
  plCSharpStatus(PL_CSHARP_CALL* m_RandomInt)(plInt32 iMin, plInt32 iMax, plInt32* out_pValue) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_RandomSeed)(plUInt64 uiSeed) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetClock)(double* out_pSpeed, plUInt32* out_pPaused, double* out_pAccumulatedSeconds, double* out_pDeltaSeconds) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_SetClockSpeed)(double fSpeed) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_SetClockPaused)(plUInt32 uiPaused) = nullptr;

  // ---- profiling
  /// Names are interned for the life of the process, because profiling scopes keep a view of their name.
  plCSharpStatus(PL_CSHARP_CALL* m_InternProfileName)(plCSharpUtf8Span name, plUInt64* out_pNameId) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_BeginProfileScope)(plUInt64 uiNameId, plUInt32* out_pDepth) = nullptr;
  /// Closes every scope at or above uiDepth on this thread.
  plCSharpStatus(PL_CSHARP_CALL* m_EndProfileScope)(plUInt32 uiDepth) = nullptr;
};

/// Console output exposed to managed code, behind the native QueryExtension.
struct plCSharpConsoleApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpConsoleApiV1);
  plUInt32 m_uiVersion = 1;

  /// \a uiLineType is a plConsoleString::Type.
  plCSharpStatus(PL_CSHARP_CALL* m_Print)(plUInt32 uiLineType, plCSharpUtf8Span text) = nullptr;
};

/// Managed console operations, behind the managed QueryExtension.
struct plCSharpManagedConsoleApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpManagedConsoleApiV1);
  plUInt32 m_uiVersion = 1;

  plCSharpStatus(PL_CSHARP_CALL* m_InvokeCommand)(plUInt64 uiGeneration, plUInt64 uiCommandId,
    const plCSharpValue* pArguments, plUInt32 uiArgumentCount) = nullptr;

  /// Draws one console tool. Called from inside the console's ImGui frame, on the main thread.
  plCSharpStatus(PL_CSHARP_CALL* m_DrawTool)(plUInt64 uiGeneration, plUInt64 uiToolId) = nullptr;
};

/// Optional method-body updates. The base generation-loading ABI remains unchanged.
struct plCSharpManagedHotReloadApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpManagedHotReloadApiV1);
  plUInt32 m_uiVersion = 1;
  plCSharpStatus(PL_CSHARP_CALL* m_TryUpdate)(const plCSharpGenerationLoadDesc* pDesc, plUInt64* out_pGeneration) = nullptr;
};

struct plCSharpManagedReloadStateApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpManagedReloadStateApiV1);
  plUInt32 m_uiVersion = 1;
  plCSharpStatus(PL_CSHARP_CALL* m_Capture)(plUInt64 uiInstance, plCSharpBuffer* out_pState) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_Restore)(plUInt64 uiInstance, plCSharpUtf8Span state) = nullptr;
};

struct plCSharpManagedGenerationApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpManagedGenerationApiV1);
  plUInt32 m_uiVersion = 1;
  plCSharpStatus(PL_CSHARP_CALL* m_Retire)(plUInt64 uiGeneration) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetStatus)(plUInt32* out_pPending, plUInt32* out_pOverdue) = nullptr;
};

struct plCSharpManagedGenerationApiV2
{
  plUInt32 m_uiSize = sizeof(plCSharpManagedGenerationApiV2);
  plUInt32 m_uiVersion = 2;
  plCSharpStatus(PL_CSHARP_CALL* m_Retire)(plUInt64 uiGeneration) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetStatus)(plUInt32* out_pPending, plUInt32* out_pOverdue) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetDiagnostics)(plCSharpBuffer* out_pDiagnosticsJson) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_SweepNow)() = nullptr;
};

enum class plCSharpPlayModeTransition : plUInt32
{
  EnteringPlayMode = 0,
  ExitingPlayMode = 1,
  ResetStaticsEnter = 2,
  ResetStaticsExit = 3,
};

struct plCSharpManagedLifecycleApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpManagedLifecycleApiV1);
  plUInt32 m_uiVersion = 1;
  plCSharpStatus(PL_CSHARP_CALL* m_NotifyCodeDeinitializing)(plUInt64 uiGeneration, plCSharpBuffer* out_pErrorsJson) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_NotifyCodeInitializing)(plUInt64 uiGeneration, plCSharpBuffer* out_pErrorsJson) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_NotifyPlayMode)(plUInt64 uiGeneration, plCSharpPlayModeTransition transition, plCSharpBuffer* out_pErrorsJson) = nullptr;
};

/// Managed operations exposed to the native script-resource backend.
struct plCSharpManagedApiV1
{
  plUInt32 m_uiSize = sizeof(plCSharpManagedApiV1);
  plUInt32 m_uiVersion = PL_CSHARP_ABI_VERSION;
  plUInt32 m_uiPointerSize = sizeof(void*);
  plUInt32 m_uiValueLayoutVersion = PL_CSHARP_VALUE_LAYOUT_VERSION;

  plCSharpStatus(PL_CSHARP_CALL* m_Shutdown)() = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_LoadGeneration)(const plCSharpGenerationLoadDesc* pDesc, plUInt64* out_pGeneration) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetGenerationDescriptor)(plUInt64 uiGeneration, plCSharpBuffer* out_pDescriptor) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_CreateInstance)(const plCSharpInstanceCreateDesc* pDesc, plUInt64* out_pInstance) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DestroyInstance)(plUInt64 uiInstance) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_InvokeMethod)(plUInt64 uiInstance, plUInt64 uiMethodId,
    const plCSharpValue* pArguments, plUInt32 uiArgumentCount, plCSharpValue* out_pResult) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetField)(plUInt64 uiInstance, plUInt64 uiFieldId, plCSharpValue* out_pValue) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_SetField)(plUInt64 uiInstance, plUInt64 uiFieldId, const plCSharpValue* pValue) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_DispatchMessage)(plUInt64 uiInstance, plUInt64 uiMessageHandlerId,
    const plCSharpValue* pPayload) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_UnloadGeneration)(plUInt64 uiGeneration, plCSharpUnloadReport* out_pReport) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_GetLastError)(plCSharpBuffer* out_pError) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_FreeBuffer)(plCSharpBuffer* pBuffer) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_ReleaseValue)(plCSharpValue* pValue) = nullptr;
  plCSharpStatus(PL_CSHARP_CALL* m_QueryExtension)(plCSharpUtf8Span name, plUInt32 uiMinimumVersion, void** out_ppApi) = nullptr;

  /// M0-only native callback probe. Kept at the tail so production consumers can ignore it by table size.
  plCSharpStatus(PL_CSHARP_CALL* m_RunM0Probe)(plInt64 iInput, plInt64* out_pOutput) = nullptr;
};

/// Size of the production ABI prefixes. Fields after these offsets are
/// optional test or future-extension tails and must be gated by m_uiSize.
constexpr plUInt32 PL_CSHARP_NATIVE_API_V1_REQUIRED_SIZE =
  static_cast<plUInt32>(offsetof(plCSharpNativeApiV1, m_M0Probe));
constexpr plUInt32 PL_CSHARP_MANAGED_API_V1_REQUIRED_SIZE =
  static_cast<plUInt32>(offsetof(plCSharpManagedApiV1, m_RunM0Probe));

using plCSharpManagedInitializeFn =
  plCSharpStatus(PL_CSHARP_CALL*)(const plCSharpNativeApiV1* pNativeApi, plCSharpManagedApiV1* out_pManagedApi);

static_assert(sizeof(plCSharpUtf8Span) == 16);
static_assert(sizeof(plCSharpBuffer) == 24);
static_assert(sizeof(plCSharpObjectHandle) == 24);
static_assert(sizeof(plCSharpValue) == 24);
static_assert(sizeof(plCSharpGenerationLoadDesc) == 48);
static_assert(sizeof(plCSharpInstanceCreateDesc) == 96);
static_assert(sizeof(plCSharpDebugVec2) == 8);
static_assert(sizeof(plCSharpDebugVec3) == 12);
static_assert(sizeof(plCSharpDebugColor) == 16);
static_assert(sizeof(plCSharpDebugTransform) == 40);
static_assert(sizeof(plCSharpDebugLine) == 56);
static_assert(sizeof(plCSharpDebugTriangle) == 52);
static_assert(sizeof(plCSharpSceneObjectDesc) == 120);
static_assert(sizeof(plCSharpScenePhysicsQuery) == 176);
static_assert(sizeof(plCSharpSceneHit) == 80);
static_assert(sizeof(plCSharpSceneCameraInfo) == 80);
