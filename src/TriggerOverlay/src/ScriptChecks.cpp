#include "ScriptChecks.h"

#include <Windows.h>
#include <atomic>
#include <cstring>
#include <vector>

namespace irtv
{
	namespace
	{
		std::atomic<uint64_t> g_lastCheck[MaxTrackedVolumes];
		SharedHeader* g_shared = nullptr;

		struct Installed
		{
			uint64_t slot;
			uint64_t original;
			uint8_t* thunk;
		};
		std::vector<Installed> g_installed;
		uint32_t g_sequence = 0xFFFFFFFF;
		bool g_pulse = false;

		// Called by a thunk with the volume the script is testing in ecx.
		void Record(uint32_t volume)
		{
			if (volume < MaxTrackedVolumes)
			{
				g_lastCheck[volume].store(GetTickCount64(), std::memory_order_relaxed);
			}
			if (SharedHeader* s = g_shared)
			{
				s->dllChecksSeen++;
				s->dllRecentChecks[s->dllRecentIndex++ % 16] = volume;
			}
		}

		/// x64 thunk: save the argument registers (and xmm0-3 for any float arguments), call
		/// Record(ecx), restore them, then jump to the native function so it returns straight to its
		/// caller in the game.
		uint8_t* MakeThunk(uint64_t original)
		{
			uint8_t* code = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
			if (code == nullptr)
			{
				return nullptr;
			}
			uint8_t* p = code;
			auto emit = [&](std::initializer_list<uint8_t> bytes) { for (uint8_t b : bytes) *p++ = b; };
			auto emit64 = [&](uint64_t v) { memcpy(p, &v, 8); p += 8; };

			emit({ 0x51 });                                     // push rcx
			emit({ 0x52 });                                     // push rdx
			emit({ 0x41, 0x50 });                               // push r8
			emit({ 0x41, 0x51 });                               // push r9
			emit({ 0x48, 0x83, 0xEC, 0x68 });                   // sub rsp, 0x68 (keeps rsp 16-byte aligned for the call)
			emit({ 0xF3, 0x0F, 0x7F, 0x44, 0x24, 0x20 });       // movdqu [rsp+0x20], xmm0
			emit({ 0xF3, 0x0F, 0x7F, 0x4C, 0x24, 0x30 });       // movdqu [rsp+0x30], xmm1
			emit({ 0xF3, 0x0F, 0x7F, 0x54, 0x24, 0x40 });       // movdqu [rsp+0x40], xmm2
			emit({ 0xF3, 0x0F, 0x7F, 0x5C, 0x24, 0x50 });       // movdqu [rsp+0x50], xmm3
			emit({ 0x48, 0xB8 }); emit64(reinterpret_cast<uint64_t>(&Record)); // mov rax, Record
			emit({ 0xFF, 0xD0 });                               // call rax
			emit({ 0xF3, 0x0F, 0x6F, 0x44, 0x24, 0x20 });       // movdqu xmm0, [rsp+0x20]
			emit({ 0xF3, 0x0F, 0x6F, 0x4C, 0x24, 0x30 });       // movdqu xmm1, [rsp+0x30]
			emit({ 0xF3, 0x0F, 0x6F, 0x54, 0x24, 0x40 });       // movdqu xmm2, [rsp+0x40]
			emit({ 0xF3, 0x0F, 0x6F, 0x5C, 0x24, 0x50 });       // movdqu xmm3, [rsp+0x50]
			emit({ 0x48, 0x83, 0xC4, 0x68 });                   // add rsp, 0x68
			emit({ 0x41, 0x59 });                               // pop r9
			emit({ 0x41, 0x58 });                               // pop r8
			emit({ 0x5A });                                     // pop rdx
			emit({ 0x59 });                                     // pop rcx
			emit({ 0x48, 0xB8 }); emit64(original);             // mov rax, original
			emit({ 0xFF, 0xE0 });                               // jmp rax

			DWORD old;
			VirtualProtect(code, 4096, PAGE_EXECUTE_READ, &old);
			FlushInstructionCache(GetCurrentProcess(), code, p - code);
			return code;
		}

		// The slot lives in a game heap object that can be freed when scripts reload.
		bool SwapSlot(uint64_t slot, uint64_t expected, uint64_t desired)
		{
			__try
			{
				return static_cast<uint64_t>(InterlockedCompareExchange64(reinterpret_cast<volatile LONG64*>(slot),
					static_cast<LONG64>(desired), static_cast<LONG64>(expected))) == expected;
			}
			__except (EXCEPTION_EXECUTE_HANDLER)
			{
				return false;
			}
		}

		void Uninstall(const Installed& hook)
		{
			SwapSlot(hook.slot, reinterpret_cast<uint64_t>(hook.thunk), hook.original);
		}
	}

	uint64_t LastScriptCheck(uint32_t volume)
	{
		return volume < MaxTrackedVolumes ? g_lastCheck[volume].load(std::memory_order_relaxed) : 0;
	}

	ScriptChecks::ScriptChecks(SharedHeader* shared)
	{
		g_shared = shared;
	}

	void ScriptChecks::Sync()
	{
		SharedHeader* s = g_shared;
		bool pulse = s->pulseChecked != 0;
		if (s->hookSequence == g_sequence && pulse == g_pulse)
		{
			return;
		}
		g_sequence = s->hookSequence;
		g_pulse = pulse;

		std::vector<HookEntry> wanted;
		if (pulse)
		{
			const auto* entries = reinterpret_cast<const HookEntry*>(reinterpret_cast<const uint8_t*>(s) + HooksOffset);
			for (uint32_t i = 0; i < s->hookCount && i < MaxHooks; i++)
			{
				if (entries[i].slot != 0 && entries[i].original != 0 && entries[i].argument == 0)
				{
					wanted.push_back(entries[i]);
				}
			}
		}

		// Take out hooks that are no longer wanted.
		std::vector<Installed> keep, removed;
		for (const Installed& hook : g_installed)
		{
			bool stillWanted = false;
			for (const HookEntry& e : wanted)
			{
				stillWanted |= e.slot == hook.slot && e.original == hook.original;
			}
			if (stillWanted)
			{
				keep.push_back(hook);
			}
			else
			{
				Uninstall(hook);
				removed.push_back(hook);
			}
		}

		// Put in new ones, only where the slot still holds the native function the tool found.
		for (const HookEntry& e : wanted)
		{
			bool present = false;
			for (const Installed& hook : keep)
			{
				present |= hook.slot == e.slot;
			}
			if (present)
			{
				continue;
			}
			uint8_t* thunk = MakeThunk(e.original);
			if (thunk == nullptr)
			{
				continue;
			}
			if (SwapSlot(e.slot, e.original, reinterpret_cast<uint64_t>(thunk)))
			{
				keep.push_back({ e.slot, e.original, thunk });
			}
			else
			{
				VirtualFree(thunk, 0, MEM_RELEASE);
			}
		}

		g_installed.swap(keep);
		s->dllHooksActive = static_cast<uint32_t>(g_installed.size());
		if (!removed.empty())
		{
			Sleep(200); // let any call already inside a thunk leave it
			for (const Installed& hook : removed)
			{
				VirtualFree(hook.thunk, 0, MEM_RELEASE);
			}
		}
	}

	void ScriptChecks::RemoveAll()
	{
		for (const Installed& hook : g_installed)
		{
			Uninstall(hook);
		}
		if (!g_installed.empty())
		{
			Sleep(200);
			for (const Installed& hook : g_installed)
			{
				VirtualFree(hook.thunk, 0, MEM_RELEASE);
			}
		}
		g_installed.clear();
		if (g_shared != nullptr)
		{
			g_shared->dllHooksActive = 0;
		}
		g_sequence = 0xFFFFFFFF;
		g_pulse = false;
	}
}
