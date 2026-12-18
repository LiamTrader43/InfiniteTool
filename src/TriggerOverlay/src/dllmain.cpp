// IRTVOverlay: draws IRTV's trigger volume overlay inside Halo Infinite's own frames.
//
// IRTV loads this DLL into the campaign process. It hooks IDXGISwapChain::Present (and Present1,
// ResizeBuffers, ResizeBuffers1) by patching DXGI's swap chain function table, which every swap
// chain in the process shares, and ID3D12CommandQueue::ExecuteCommandLists the same way to learn
// which queue the game draws with. No game code is modified. Just before the game presents a frame,
// the overlay reads the render camera and draws the volumes IRTV published into that frame's back
// buffer, so the overlay can't lag the picture. IRTV unloads it by setting unloadRequested.

#include <Windows.h>
#include <d3d12.h>
#include <dxgi1_4.h>
#include <atomic>
#include <cstdio>
#include <mutex>
#include <string>
#include "Overlay.h"
#include "Renderer.h"
#include "ScriptChecks.h"
#include "SharedLayout.h"

#pragma comment(lib, "d3d12.lib")
#pragma comment(lib, "dxgi.lib")

namespace
{
	using namespace irtv;

	// IDXGISwapChain3 function table slots (stable COM ABI).
	constexpr int PresentSlot = 8;
	constexpr int ResizeBuffersSlot = 13;
	constexpr int Present1Slot = 22;
	constexpr int ResizeBuffers1Slot = 39;

	using PresentFn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT);
	using Present1Fn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);
	using ResizeBuffersFn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);
	using ResizeBuffers1Fn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain3*, UINT, UINT, UINT, DXGI_FORMAT, UINT, const UINT*, IUnknown* const*);

	HMODULE g_module = nullptr;
	HANDLE g_mapping = nullptr;
	SharedHeader* g_shared = nullptr;
	Overlay* g_overlay = nullptr;
	Renderer g_renderer;
	std::mutex g_renderMutex;
	std::atomic<int> g_callsInHooks{ 0 };
	std::atomic<bool> g_active{ false };
	bool g_renderFailed = false;

	void** g_vtable = nullptr;
	PresentFn g_present = nullptr;
	Present1Fn g_present1 = nullptr;
	ResizeBuffersFn g_resizeBuffers = nullptr;
	ResizeBuffers1Fn g_resizeBuffers1 = nullptr;

	// ID3D12CommandQueue function table slot. D3D12 swap chains don't hand out the queue they present
	// with, so the overlay watches which graphics queues the game submits work to.
	constexpr int ExecuteCommandListsSlot = 10;
	using ExecuteCommandListsFn = void(STDMETHODCALLTYPE*)(ID3D12CommandQueue*, UINT, ID3D12CommandList* const*);
	void** g_queueVtable = nullptr;
	ExecuteCommandListsFn g_executeCommandLists = nullptr;

	constexpr int MaxQueues = 8;
	std::atomic<ID3D12CommandQueue*> g_directQueues[MaxQueues]{}; // graphics queues seen, not owned
	thread_local ID3D12CommandQueue* t_lastDirectQueue = nullptr;
	IDXGISwapChain* g_queueOwner = nullptr; // swap chain g_presentQueue was found for
	ID3D12CommandQueue* g_presentQueue = nullptr;
	const char* g_queueSource = "";

	void SetStatus(DllState state, const char* message)
	{
		if (g_shared == nullptr)
		{
			return;
		}
		strncpy_s(g_shared->dllMessage, message, _TRUNCATE);
		g_shared->dllState = static_cast<uint32_t>(state);
	}

	struct HookCall
	{
		HookCall() { g_callsInHooks++; }
		~HookCall() { g_callsInHooks--; }
	};

	void STDMETHODCALLTYPE HookExecuteCommandLists(ID3D12CommandQueue* queue, UINT count, ID3D12CommandList* const* lists)
	{
		HookCall call;
		if (queue->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT)
		{
			t_lastDirectQueue = queue;
			bool known = false;
			for (auto& slot : g_directQueues)
			{
				if (slot.load(std::memory_order_relaxed) == queue)
				{
					known = true;
					break;
				}
			}
			for (int i = 0; !known && i < MaxQueues; i++)
			{
				ID3D12CommandQueue* empty = nullptr;
				if (g_directQueues[i].compare_exchange_strong(empty, queue))
				{
					break;
				}
			}
		}
		g_executeCommandLists(queue, count, lists);
	}

	bool LooksLikePointer(uintptr_t value)
	{
		return value >= 0x10000 && value < 0x7FFFFFFF0000 && (value & 7) == 0;
	}

	/// The graphics queue this swap chain presents on, or null until the game has submitted to one.
	ID3D12CommandQueue* FindPresentQueue(IDXGISwapChain* swapChain)
	{
		if (swapChain == g_queueOwner && g_presentQueue != nullptr)
		{
			return g_presentQueue;
		}
		ID3D12CommandQueue* candidates[MaxQueues];
		int count = 0;
		for (auto& slot : g_directQueues)
		{
			if (ID3D12CommandQueue* q = slot.load())
			{
				candidates[count++] = q;
			}
		}
		if (count == 0)
		{
			return nullptr;
		}

		// The swap chain keeps a pointer to its queue: look for a known queue in it, one level deep.
		ID3D12CommandQueue* found = nullptr;
		auto match = [&](uintptr_t value) -> ID3D12CommandQueue*
		{
			for (int i = 0; i < count; i++)
			{
				if (value == reinterpret_cast<uintptr_t>(candidates[i]))
				{
					return candidates[i];
				}
			}
			return nullptr;
		};
		static uintptr_t object[512];
		static uintptr_t inner[128];
		if (SafeCopy(object, swapChain, sizeof(object)))
		{
			for (int i = 0; i < 512 && found == nullptr; i++)
			{
				found = match(object[i]);
				if (found == nullptr && LooksLikePointer(object[i]) && SafeCopy(inner, reinterpret_cast<void*>(object[i]), sizeof(inner)))
				{
					for (int j = 0; j < 128 && found == nullptr; j++)
					{
						found = match(inner[j]);
					}
				}
			}
		}
		g_queueSource = "found in the swap chain";
		if (found == nullptr && count == 1)
		{
			found = candidates[0];
			g_queueSource = "the game's only graphics queue";
		}
		if (found == nullptr)
		{
			found = t_lastDirectQueue;
			g_queueSource = "the last graphics queue used on the presenting thread";
		}
		if (found != nullptr)
		{
			g_queueOwner = swapChain;
			g_presentQueue = found;
		}
		return found;
	}

	void DrawFrame(IDXGISwapChain* swapChain)
	{
		if (!g_active || g_shared == nullptr || g_shared->enabled == 0)
		{
			g_renderFailed = false; // turning the overlay off and on again retries after a failure
			return;
		}
		if (g_renderFailed)
		{
			return;
		}

		std::lock_guard<std::mutex> lock(g_renderMutex);
		IDXGISwapChain3* swapChain3 = nullptr;
		if (FAILED(swapChain->QueryInterface(IID_PPV_ARGS(&swapChain3))))
		{
			return;
		}
		g_overlay->SyncVolumes();
		ID3D12CommandQueue* queue = FindPresentQueue(swapChain);
		Camera camera;
		if (queue == nullptr)
		{
			SetStatus(DllState::Hooked, "Hooked; waiting to see the game's graphics queue.");
		}
		else if (g_overlay->ReadCamera(camera))
		{
			std::string error;
			if (g_renderer.Render(swapChain3, queue, *g_overlay, camera, g_shared, error))
			{
				if (g_shared->dllState != static_cast<uint32_t>(DllState::Drawing))
				{
					int queues = 0;
					for (auto& slot : g_directQueues)
					{
						queues += slot.load() != nullptr ? 1 : 0;
					}
					char message[256];
					sprintf_s(message, "Drawing in the game (queue: %s; %d graphics queue%s seen).", g_queueSource, queues, queues == 1 ? "" : "s");
					SetStatus(DllState::Drawing, message);
				}
				g_shared->dllFrames++;
			}
			else
			{
				g_renderFailed = true;
				SetStatus(DllState::Failed, ("Drawing failed: " + error).c_str());
			}
		}
		swapChain3->Release();
	}

	void DrawFrameGuarded(IDXGISwapChain* swapChain)
	{
		try
		{
			DrawFrame(swapChain);
		}
		catch (...)
		{
			g_renderFailed = true;
			SetStatus(DllState::Failed, "Drawing threw an exception.");
		}
	}

	HRESULT STDMETHODCALLTYPE HookPresent(IDXGISwapChain* swapChain, UINT syncInterval, UINT flags)
	{
		HookCall call;
		if ((flags & DXGI_PRESENT_TEST) == 0)
		{
			DrawFrameGuarded(swapChain);
		}
		return g_present(swapChain, syncInterval, flags);
	}

	HRESULT STDMETHODCALLTYPE HookPresent1(IDXGISwapChain1* swapChain, UINT syncInterval, UINT flags, const DXGI_PRESENT_PARAMETERS* parameters)
	{
		HookCall call;
		if ((flags & DXGI_PRESENT_TEST) == 0)
		{
			DrawFrameGuarded(swapChain);
		}
		return g_present1(swapChain, syncInterval, flags, parameters);
	}

	HRESULT STDMETHODCALLTYPE HookResizeBuffers(IDXGISwapChain* swapChain, UINT count, UINT width, UINT height, DXGI_FORMAT format, UINT flags)
	{
		HookCall call;
		{
			// The overlay holds no back buffer references, but its commands must finish first.
			std::lock_guard<std::mutex> lock(g_renderMutex);
			g_renderer.WaitIdle();
		}
		return g_resizeBuffers(swapChain, count, width, height, format, flags);
	}

	HRESULT STDMETHODCALLTYPE HookResizeBuffers1(IDXGISwapChain3* swapChain, UINT count, UINT width, UINT height, DXGI_FORMAT format, UINT flags,
		const UINT* nodeMasks, IUnknown* const* queues)
	{
		HookCall call;
		{
			std::lock_guard<std::mutex> lock(g_renderMutex);
			g_renderer.WaitIdle();
		}
		return g_resizeBuffers1(swapChain, count, width, height, format, flags, nodeMasks, queues);
	}

	bool PatchSlot(void** table, int slot, void* hook, void** original)
	{
		DWORD oldProtect;
		if (!VirtualProtect(&table[slot], sizeof(void*), PAGE_READWRITE, &oldProtect))
		{
			return false;
		}
		if (original != nullptr)
		{
			*original = table[slot];
		}
		InterlockedExchangePointer(&table[slot], hook);
		VirtualProtect(&table[slot], sizeof(void*), oldProtect, &oldProtect);
		return true;
	}

	bool PatchSlot(int slot, void* hook, void** original)
	{
		return PatchSlot(g_vtable, slot, hook, original);
	}

	/// Finds the swap chain and command queue function tables (shared by every swap chain and queue
	/// in the process) by making throwaway ones, then patches them.
	bool InstallHooks(std::string& error)
	{
		WNDCLASSEXW windowClass{ sizeof(windowClass) };
		windowClass.lpfnWndProc = DefWindowProcW;
		windowClass.hInstance = g_module;
		windowClass.lpszClassName = L"IRTVOverlayProbe";
		RegisterClassExW(&windowClass);
		HWND window = CreateWindowExW(0, windowClass.lpszClassName, L"", WS_OVERLAPPEDWINDOW, 0, 0, 64, 64, nullptr, nullptr, g_module, nullptr);
		if (window == nullptr)
		{
			error = "Couldn't create the probe window.";
			UnregisterClassW(windowClass.lpszClassName, g_module);
			return false;
		}

		bool ok = false;
		IDXGIFactory4* factory = nullptr;
		ID3D12Device* device = nullptr;
		ID3D12CommandQueue* queue = nullptr;
		IDXGISwapChain1* swapChain = nullptr;
		HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
		if (SUCCEEDED(hr))
		{
			hr = D3D12CreateDevice(nullptr, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device));
		}
		if (SUCCEEDED(hr))
		{
			D3D12_COMMAND_QUEUE_DESC queueDesc{};
			queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
			hr = device->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&queue));
		}
		if (SUCCEEDED(hr))
		{
			DXGI_SWAP_CHAIN_DESC1 desc{};
			desc.Width = 64;
			desc.Height = 64;
			desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
			desc.SampleDesc.Count = 1;
			desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
			desc.BufferCount = 2;
			desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
			hr = factory->CreateSwapChainForHwnd(queue, window, &desc, nullptr, nullptr, &swapChain);
		}
		if (SUCCEEDED(hr))
		{
			g_queueVtable = *reinterpret_cast<void***>(queue);
			g_vtable = *reinterpret_cast<void***>(swapChain);
			ok = PatchSlot(g_queueVtable, ExecuteCommandListsSlot, reinterpret_cast<void*>(&HookExecuteCommandLists), reinterpret_cast<void**>(&g_executeCommandLists))
				&& PatchSlot(PresentSlot, reinterpret_cast<void*>(&HookPresent), reinterpret_cast<void**>(&g_present))
				&& PatchSlot(Present1Slot, reinterpret_cast<void*>(&HookPresent1), reinterpret_cast<void**>(&g_present1))
				&& PatchSlot(ResizeBuffersSlot, reinterpret_cast<void*>(&HookResizeBuffers), reinterpret_cast<void**>(&g_resizeBuffers))
				&& PatchSlot(ResizeBuffers1Slot, reinterpret_cast<void*>(&HookResizeBuffers1), reinterpret_cast<void**>(&g_resizeBuffers1));
			if (!ok)
			{
				error = "Couldn't patch the swap chain function table.";
			}
		}
		else
		{
			char buffer[128];
			sprintf_s(buffer, "Couldn't create the probe swap chain (0x%08X).", static_cast<unsigned>(hr));
			error = buffer;
		}

		if (swapChain) swapChain->Release();
		if (queue) queue->Release();
		if (device) device->Release();
		if (factory) factory->Release();
		DestroyWindow(window);
		UnregisterClassW(windowClass.lpszClassName, g_module);
		return ok;
	}

	void RemoveHooks()
	{
		if (g_vtable == nullptr)
		{
			return;
		}
		if (g_present) PatchSlot(PresentSlot, reinterpret_cast<void*>(g_present), nullptr);
		if (g_present1) PatchSlot(Present1Slot, reinterpret_cast<void*>(g_present1), nullptr);
		if (g_resizeBuffers) PatchSlot(ResizeBuffersSlot, reinterpret_cast<void*>(g_resizeBuffers), nullptr);
		if (g_resizeBuffers1) PatchSlot(ResizeBuffers1Slot, reinterpret_cast<void*>(g_resizeBuffers1), nullptr);
		if (g_queueVtable && g_executeCommandLists) PatchSlot(g_queueVtable, ExecuteCommandListsSlot, reinterpret_cast<void*>(g_executeCommandLists), nullptr);

		// Let calls already inside a hook return before the code goes away.
		for (int i = 0; i < 400 && g_callsInHooks.load() != 0; i++)
		{
			Sleep(5);
		}
		Sleep(100);
	}

	DWORD WINAPI MainThread(LPVOID)
	{
		wchar_t name[64];
		swprintf_s(name, L"Local\\IRTVOverlay_%lu", GetCurrentProcessId());
		for (int i = 0; i < 50 && g_mapping == nullptr; i++)
		{
			g_mapping = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name);
			if (g_mapping == nullptr)
			{
				Sleep(100);
			}
		}
		if (g_mapping != nullptr)
		{
			g_shared = static_cast<SharedHeader*>(MapViewOfFile(g_mapping, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, SharedSize));
		}
		if (g_shared == nullptr || g_shared->magic != SharedMagic || g_shared->layoutVersion != LayoutVersion)
		{
			if (g_shared != nullptr)
			{
				SetStatus(DllState::Failed, "IRTV and the overlay DLL are different versions.");
				UnmapViewOfFile(g_shared);
			}
			if (g_mapping != nullptr)
			{
				CloseHandle(g_mapping);
			}
			FreeLibraryAndExitThread(g_module, 1);
		}

		SetStatus(DllState::Loaded, "Loaded; hooking Present...");
		g_overlay = new Overlay(g_shared);
		std::string error;
		if (InstallHooks(error))
		{
			g_active = true;
			SetStatus(DllState::Hooked, "Hooked; waiting for the game's next frame.");
		}
		else
		{
			SetStatus(DllState::Failed, error.c_str());
		}

		ScriptChecks checks(g_shared);
		while (g_shared->unloadRequested == 0)
		{
			checks.Sync();
			Sleep(100);
		}

		checks.RemoveAll();
		g_active = false;
		RemoveHooks();
		{
			std::lock_guard<std::mutex> lock(g_renderMutex);
			g_renderer.Shutdown();
		}
		delete g_overlay;
		g_overlay = nullptr;
		SetStatus(DllState::Unloaded, "Unloaded.");
		UnmapViewOfFile(g_shared);
		g_shared = nullptr;
		CloseHandle(g_mapping);
		FreeLibraryAndExitThread(g_module, 0);
	}
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
	if (reason == DLL_PROCESS_ATTACH)
	{
		g_module = module;
		DisableThreadLibraryCalls(module);
		HANDLE thread = CreateThread(nullptr, 0, MainThread, nullptr, 0, nullptr);
		if (thread != nullptr)
		{
			CloseHandle(thread);
		}
	}
	return TRUE;
}
