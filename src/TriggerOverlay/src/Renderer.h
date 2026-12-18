#pragma once
#include <d3d12.h>
#include <dxgi1_4.h>
#include <string>
#include <vector>
#include "Overlay.h"

struct ImGuiContext;
struct ImGui_ImplDX12_InitInfo;

namespace irtv
{
	/// Draws ImGui into the game's back buffer on the game's own command queue, just before Present.
	class Renderer
	{
	public:
		/// Records the overlay for this frame and submits it on the queue the game presents with.
		/// False (with error set) if it couldn't.
		bool Render(IDXGISwapChain3* swapChain, ID3D12CommandQueue* queue, Overlay& overlay, const Camera& camera, SharedHeader* shared, std::string& error);

		/// Waits for the GPU to finish everything the overlay submitted (before ResizeBuffers or unloading).
		void WaitIdle();

		void Shutdown();

	private:
		bool Init(IDXGISwapChain3* swapChain, ID3D12CommandQueue* queue, const DXGI_SWAP_CHAIN_DESC1& desc, std::string& error);

		static void SrvAlloc(::ImGui_ImplDX12_InitInfo* info, D3D12_CPU_DESCRIPTOR_HANDLE* cpu, D3D12_GPU_DESCRIPTOR_HANDLE* gpu);
		static void SrvFree(::ImGui_ImplDX12_InitInfo* info, D3D12_CPU_DESCRIPTOR_HANDLE cpu, D3D12_GPU_DESCRIPTOR_HANDLE gpu);

		struct FrameContext
		{
			ID3D12CommandAllocator* allocator = nullptr;
			UINT64 fenceValue = 0;
		};

		IDXGISwapChain3* m_swapChain = nullptr; // not owned; identifies which swap chain we set up for
		ID3D12Device* m_device = nullptr;
		ID3D12CommandQueue* m_queue = nullptr;
		ID3D12DescriptorHeap* m_rtvHeap = nullptr;
		ID3D12DescriptorHeap* m_srvHeap = nullptr;
		ID3D12GraphicsCommandList* m_commandList = nullptr;
		ID3D12Fence* m_fence = nullptr;
		HANDLE m_fenceEvent = nullptr;
		UINT64 m_fenceValue = 0;
		UINT64 m_frameCounter = 0;
		UINT m_rtvSize = 0;
		UINT m_srvSize = 0;
		UINT m_bufferCount = 0;
		DXGI_FORMAT m_format = DXGI_FORMAT_UNKNOWN;
		std::vector<FrameContext> m_frames;
		std::vector<int> m_freeSrv;
		ImGuiContext* m_imgui = nullptr;
		LARGE_INTEGER m_lastTime{};
		LARGE_INTEGER m_frequency{};
	};
}
