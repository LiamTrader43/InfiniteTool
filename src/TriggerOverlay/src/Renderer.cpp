#include "Renderer.h"

#include <Windows.h>
#include <algorithm>
#include "../imgui/imgui.h"
#include "../imgui/imgui_impl_dx12.h"

namespace irtv
{
	namespace
	{
		template <typename T>
		void SafeRelease(T*& p)
		{
			if (p)
			{
				p->Release();
				p = nullptr;
			}
		}

		std::string HResultText(const char* what, HRESULT hr)
		{
			char buffer[160];
			sprintf_s(buffer, "%s failed (0x%08X)", what, static_cast<unsigned>(hr));
			return buffer;
		}

		constexpr UINT SrvHeapSize = 64;
	}

	bool Renderer::Init(IDXGISwapChain3* swapChain, ID3D12CommandQueue* queue, const DXGI_SWAP_CHAIN_DESC1& desc, std::string& error)
	{
		m_queue = queue;
		m_queue->AddRef();
		HRESULT hr = m_queue->GetDevice(IID_PPV_ARGS(&m_device));
		if (FAILED(hr))
		{
			error = HResultText("Getting the D3D12 device", hr);
			return false;
		}

		m_swapChain = swapChain;
		m_bufferCount = desc.BufferCount;
		m_format = desc.Format;

		D3D12_DESCRIPTOR_HEAP_DESC rtvDesc{};
		rtvDesc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
		rtvDesc.NumDescriptors = m_bufferCount;
		hr = m_device->CreateDescriptorHeap(&rtvDesc, IID_PPV_ARGS(&m_rtvHeap));
		if (FAILED(hr))
		{
			error = HResultText("CreateDescriptorHeap (RTV)", hr);
			return false;
		}
		m_rtvSize = m_device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_RTV);

		D3D12_DESCRIPTOR_HEAP_DESC srvDesc{};
		srvDesc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
		srvDesc.NumDescriptors = SrvHeapSize;
		srvDesc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
		hr = m_device->CreateDescriptorHeap(&srvDesc, IID_PPV_ARGS(&m_srvHeap));
		if (FAILED(hr))
		{
			error = HResultText("CreateDescriptorHeap (SRV)", hr);
			return false;
		}
		m_srvSize = m_device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
		m_freeSrv.clear();
		for (int i = SrvHeapSize - 1; i >= 0; i--)
		{
			m_freeSrv.push_back(i);
		}

		m_frames.resize(std::max<UINT>(m_bufferCount, 2));
		for (FrameContext& frame : m_frames)
		{
			hr = m_device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&frame.allocator));
			if (FAILED(hr))
			{
				error = HResultText("CreateCommandAllocator", hr);
				return false;
			}
		}
		hr = m_device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, m_frames[0].allocator, nullptr, IID_PPV_ARGS(&m_commandList));
		if (FAILED(hr))
		{
			error = HResultText("CreateCommandList", hr);
			return false;
		}
		m_commandList->Close();

		hr = m_device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&m_fence));
		if (FAILED(hr))
		{
			error = HResultText("CreateFence", hr);
			return false;
		}
		m_fenceEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
		QueryPerformanceFrequency(&m_frequency);
		m_lastTime.QuadPart = 0;

		m_imgui = ImGui::CreateContext();
		ImGui::SetCurrentContext(m_imgui);
		ImGuiIO& io = ImGui::GetIO();
		io.IniFilename = nullptr;
		io.LogFilename = nullptr;
		io.ConfigFlags |= ImGuiConfigFlags_NoMouseCursorChange;

		char fontPath[MAX_PATH];
		UINT length = GetWindowsDirectoryA(fontPath, MAX_PATH);
		if (length > 0 && length < MAX_PATH - 32)
		{
			strcat_s(fontPath, "\\Fonts\\segoeui.ttf");
		}
		if (GetFileAttributesA(fontPath) == INVALID_FILE_ATTRIBUTES || !io.Fonts->AddFontFromFileTTF(fontPath, 16.0f))
		{
			io.Fonts->AddFontDefault();
		}

		ImGui_ImplDX12_InitInfo info;
		info.Device = m_device;
		info.CommandQueue = m_queue;
		info.NumFramesInFlight = static_cast<int>(m_frames.size());
		info.RTVFormat = m_format;
		info.DSVFormat = DXGI_FORMAT_UNKNOWN;
		info.UserData = this;
		info.SrvDescriptorHeap = m_srvHeap;
		info.SrvDescriptorAllocFn = &Renderer::SrvAlloc;
		info.SrvDescriptorFreeFn = &Renderer::SrvFree;
		if (!ImGui_ImplDX12_Init(&info))
		{
			ImGui::DestroyContext(m_imgui);
			m_imgui = nullptr;
			error = "ImGui_ImplDX12_Init failed";
			return false;
		}
		return true;
	}

	bool Renderer::Render(IDXGISwapChain3* swapChain, ID3D12CommandQueue* queue, Overlay& overlay, const Camera& camera, SharedHeader* shared, std::string& error)
	{
		DXGI_SWAP_CHAIN_DESC1 desc{};
		HRESULT hr = swapChain->GetDesc1(&desc);
		if (FAILED(hr))
		{
			error = HResultText("GetDesc1", hr);
			return false;
		}
		if (swapChain != m_swapChain || queue != m_queue || desc.Format != m_format || desc.BufferCount != m_bufferCount)
		{
			Shutdown();
			if (!Init(swapChain, queue, desc, error))
			{
				Shutdown();
				return false;
			}
		}

		// Don't reuse a command allocator (or ImGui's per-frame buffers) the GPU may still be reading.
		FrameContext& frame = m_frames[m_frameCounter % m_frames.size()];
		if (m_fence->GetCompletedValue() < frame.fenceValue)
		{
			m_fence->SetEventOnCompletion(frame.fenceValue, m_fenceEvent);
			WaitForSingleObject(m_fenceEvent, 1000);
		}

		LARGE_INTEGER now;
		QueryPerformanceCounter(&now);
		float dt = m_lastTime.QuadPart != 0 ? static_cast<float>(now.QuadPart - m_lastTime.QuadPart) / static_cast<float>(m_frequency.QuadPart) : 1.0f / 60.0f;
		m_lastTime = now;

		float width = static_cast<float>(desc.Width), height = static_cast<float>(desc.Height);
		ImGui::SetCurrentContext(m_imgui);
		ImGuiIO& io = ImGui::GetIO();
		io.DisplaySize = ImVec2(width, height);
		io.DeltaTime = dt > 0 ? dt : 0.0001f;
		ImGui_ImplDX12_NewFrame();
		ImGui::NewFrame();
		overlay.Draw(ImGui::GetBackgroundDrawList(), width, height, camera);
		ImGui::Render();

		UINT index = swapChain->GetCurrentBackBufferIndex();
		ID3D12Resource* buffer = nullptr;
		hr = swapChain->GetBuffer(index, IID_PPV_ARGS(&buffer));
		if (FAILED(hr))
		{
			error = HResultText("GetBuffer", hr);
			return false;
		}
		D3D12_CPU_DESCRIPTOR_HANDLE rtv = m_rtvHeap->GetCPUDescriptorHandleForHeapStart();
		rtv.ptr += static_cast<SIZE_T>(index) * m_rtvSize;
		m_device->CreateRenderTargetView(buffer, nullptr, rtv);

		frame.allocator->Reset();
		m_commandList->Reset(frame.allocator, nullptr);

		D3D12_RESOURCE_BARRIER barrier{};
		barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
		barrier.Transition.pResource = buffer;
		barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
		barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_PRESENT;
		barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET;
		m_commandList->ResourceBarrier(1, &barrier);
		m_commandList->OMSetRenderTargets(1, &rtv, FALSE, nullptr);
		m_commandList->SetDescriptorHeaps(1, &m_srvHeap);
		ImGui_ImplDX12_RenderDrawData(ImGui::GetDrawData(), m_commandList);
		barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET;
		barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
		m_commandList->ResourceBarrier(1, &barrier);
		m_commandList->Close();

		ID3D12CommandList* lists[] = { m_commandList };
		m_queue->ExecuteCommandLists(1, lists);
		m_queue->Signal(m_fence, ++m_fenceValue);
		frame.fenceValue = m_fenceValue;
		m_frameCounter++;
		buffer->Release();

		shared->dllWidth = desc.Width;
		shared->dllHeight = desc.Height;
		return true;
	}

	void Renderer::WaitIdle()
	{
		if (m_queue == nullptr || m_fence == nullptr || m_fenceEvent == nullptr)
		{
			return;
		}
		m_queue->Signal(m_fence, ++m_fenceValue);
		if (m_fence->GetCompletedValue() < m_fenceValue)
		{
			m_fence->SetEventOnCompletion(m_fenceValue, m_fenceEvent);
			WaitForSingleObject(m_fenceEvent, 2000);
		}
	}

	void Renderer::Shutdown()
	{
		WaitIdle();
		if (m_imgui != nullptr)
		{
			ImGui::SetCurrentContext(m_imgui);
			ImGui_ImplDX12_Shutdown();
			ImGui::DestroyContext(m_imgui);
			m_imgui = nullptr;
		}
		for (FrameContext& frame : m_frames)
		{
			SafeRelease(frame.allocator);
		}
		m_frames.clear();
		SafeRelease(m_commandList);
		SafeRelease(m_fence);
		SafeRelease(m_rtvHeap);
		SafeRelease(m_srvHeap);
		SafeRelease(m_device);
		SafeRelease(m_queue);
		if (m_fenceEvent != nullptr)
		{
			CloseHandle(m_fenceEvent);
			m_fenceEvent = nullptr;
		}
		m_swapChain = nullptr;
		m_bufferCount = 0;
		m_format = DXGI_FORMAT_UNKNOWN;
		m_fenceValue = 0;
		m_frameCounter = 0;
	}

	void Renderer::SrvAlloc(::ImGui_ImplDX12_InitInfo* info, D3D12_CPU_DESCRIPTOR_HANDLE* cpu, D3D12_GPU_DESCRIPTOR_HANDLE* gpu)
	{
		auto* self = static_cast<Renderer*>(info->UserData);
		int i = self->m_freeSrv.empty() ? 0 : self->m_freeSrv.back();
		if (!self->m_freeSrv.empty())
		{
			self->m_freeSrv.pop_back();
		}
		cpu->ptr = self->m_srvHeap->GetCPUDescriptorHandleForHeapStart().ptr + (static_cast<SIZE_T>(i) * self->m_srvSize);
		gpu->ptr = self->m_srvHeap->GetGPUDescriptorHandleForHeapStart().ptr + (static_cast<UINT64>(i) * self->m_srvSize);
	}

	void Renderer::SrvFree(::ImGui_ImplDX12_InitInfo* info, D3D12_CPU_DESCRIPTOR_HANDLE cpu, D3D12_GPU_DESCRIPTOR_HANDLE)
	{
		auto* self = static_cast<Renderer*>(info->UserData);
		SIZE_T start = self->m_srvHeap->GetCPUDescriptorHandleForHeapStart().ptr;
		self->m_freeSrv.push_back(static_cast<int>((cpu.ptr - start) / self->m_srvSize));
	}
}
