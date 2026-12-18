#pragma once
#include <cstdint>

// Memory shared between the tool (writer) and the overlay DLL inside the game (reader).
// The tool creates the mapping "Local\IRTVOverlay_<game pid>" before it loads the DLL.
// Mirrored in GameInterop/TriggerOverlay/InGameOverlay.cs; keep the two in step and bump LayoutVersion on change.
namespace irtv
{
	constexpr uint32_t SharedMagic = 0x56545249; // "IRTV"
	constexpr uint32_t LayoutVersion = 2;
	constexpr uint32_t SharedSize = 8 * 1024 * 1024;

	constexpr uint32_t HooksOffset = 0x400;
	constexpr uint32_t MaxHooks = 16;
	constexpr uint32_t VolumesOffset = 0x1000;
	constexpr uint32_t MaxVolumes = 16384;
	constexpr uint32_t FloatsOffset = 0x200000;
	constexpr uint32_t MaxFloats = 0x100000;
	constexpr uint32_t TextOffset = 0x600000;
	constexpr uint32_t MaxTextBytes = 0x200000;
	constexpr uint32_t CategoryCount = 8;

	// Category of BSP edge records: one flat convex face each, where the loaded BSPs stop (objects past it
	// freeze). The footprint is the face in its local frame (local z = the outward normal), zMin = zMax = 0,
	// and the index field holds a bit per footprint side to outline (side i runs from point i to i + 1, for
	// sides 0..30; later sides are always outlined). Bit 31 (BspFaceUnloaded) marks a face of a BSP that isn't
	// loaded: drawn in bspUnloadedColor for reference, left out of the grid and the distance readout.
	constexpr uint32_t BspEdgeCategory = 7;
	constexpr uint32_t BspFaceUnloaded = 0x80000000;
	constexpr uint32_t BspOutlineSides = 31;
	constexpr uint32_t BspOptionGrid = 1;            // grid fades in on edges near the camera
	constexpr uint32_t BspOptionDistanceReadout = 2; // distance to the nearest edge at the top of the screen

	enum class DllState : uint32_t
	{
		None = 0,
		Loaded = 1,      // DLL running, hooks not installed yet
		Hooked = 2,      // Present is hooked, waiting for the first frame
		Drawing = 3,     // drawing into the game's frames
		Unloaded = 4,
		Failed = 0xFFFFFFFF,
	};

#pragma pack(push, 4)
	struct SharedHeader
	{
		// Written by the tool.
		uint32_t magic;
		uint32_t layoutVersion;
		uint32_t dataSequence;       // even when the volume data is stable, odd while the tool rewrites it
		uint32_t enabled;            // draw at all
		uint64_t cameraAddress;      // render camera struct in the game, 0 = unknown
		uint32_t showLabels;
		uint32_t categoryMask;       // bit per category
		float maxDistance;
		uint32_t maxLabels;
		uint32_t unloadRequested;    // DLL removes its hooks and unloads itself
		uint32_t volumeCount;
		uint32_t floatCount;
		uint32_t textBytes;
		uint32_t categoryColors[CategoryCount]; // ImGui IM_COL32 order: R | G<<8 | B<<16 | A<<24
		uint32_t hookSequence;       // bumped whenever the hook entries change
		uint32_t hookCount;          // HookEntry records at HooksOffset
		uint32_t pulseChecked;       // pulse volumes the scripts are testing
		uint32_t bspOptions;         // BspOption* bits
		uint32_t bspUnloadedColor;   // colour of faces marked BspFaceUnloaded (same order as categoryColors)
		uint32_t reservedIn[11];

		// Written by the DLL.
		uint32_t dllState;           // DllState
		uint32_t dllFrames;          // frames drawn
		uint32_t dllWidth;           // back buffer size
		uint32_t dllHeight;
		uint32_t dllInsideCount;     // volumes the camera is in (first 32 listed below)
		uint32_t dllInside[32];
		char dllMessage[256];        // last status or error
		uint32_t dllHooksActive;     // script check hooks currently installed
		uint32_t dllChecksSeen;      // volume checks recorded since load
		uint32_t dllRecentChecks[16]; // ring of the last volume values checked (for diagnostics)
		uint32_t dllRecentIndex;
	};

	// A script function whose native call the DLL watches. The tool finds the functor that calls the
	// native function through a pointer (slot); the DLL points that slot at a small thunk that records
	// the volume argument and then jumps to the original native function.
	struct HookEntry
	{
		uint64_t slot;               // address of the functor's pointer to the native function
		uint64_t original;           // the native function the slot must hold
		uint32_t argument;           // register holding the volume: 0 = rcx (only rcx is supported)
		uint32_t reserved0;
		uint64_t reserved1;
	};

	// One volume, in world space via its local frame.
	struct VolumeRecord
	{
		float position[3];
		float rotation[9];           // rows: local x, y, z axes in world space (world = position + x*row0 + y*row1 + z*row2)
		float zMin, zMax;            // local z range
		float center[3];
		float radius;
		uint32_t category;
		uint32_t footprintOffset;    // index of the first float of the (x, y) footprint pairs
		uint32_t footprintCount;     // number of footprint points
		uint32_t textOffset;         // UTF-8 label in the text area
		uint32_t textLength;
		uint32_t index;              // index in the level's trigger volume block
	};
#pragma pack(pop)

	static_assert(sizeof(SharedHeader) <= HooksOffset, "header too big");
	static_assert(HooksOffset + (MaxHooks * sizeof(HookEntry)) <= VolumesOffset, "hooks overlap volumes");
	static_assert(sizeof(HookEntry) == 32, "HookEntry layout changed");
	static_assert(sizeof(VolumeRecord) == 96, "VolumeRecord layout changed");
}
