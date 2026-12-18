#pragma once
#include <cstdint>
#include "SharedLayout.h"

namespace irtv
{
	constexpr uint32_t MaxTrackedVolumes = 16384;

	/// GetTickCount64() of the last time a script tested this volume, or 0 if it never has.
	uint64_t LastScriptCheck(uint32_t volume);

	/// Watches the script functions that test trigger volumes (volume_test_players and friends).
	/// The tool finds each one's functor, which calls the native function through a pointer held
	/// in game memory. The DLL swaps that pointer for a small thunk that records the volume and then
	/// jumps on to the native function, so no game code is changed and the native function still
	/// sees the game's own return address.
	class ScriptChecks
	{
	public:
		explicit ScriptChecks(SharedHeader* shared);

		/// Installs or removes hooks to match the tool's entries. Call from the DLL's own thread.
		void Sync();

		/// Restores every swapped pointer (before unloading).
		void RemoveAll();
	};
}
