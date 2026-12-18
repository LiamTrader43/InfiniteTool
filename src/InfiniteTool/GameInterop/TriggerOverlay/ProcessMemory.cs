using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>
	/// Read-only access to the hooked game for the overlay. It opens its own handle with read rights only,
	/// so the overlay never depends on (or outlives) the handle the rest of IRTV uses for poking.
	/// </summary>
	public sealed class ProcessMemory : IDisposable
	{
		private IntPtr _handle;

		public ProcessMemory(int processId)
		{
			ProcessId = processId;
			_handle = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, processId);
			if (_handle == IntPtr.Zero)
			{
				throw new InvalidOperationException("Couldn't open the game process for reading (error " + Marshal.GetLastWin32Error() + ").");
			}
		}

		public int ProcessId { get; }

		public bool HasExited => GetExitCodeProcess(_handle, out uint code) && code != STILL_ACTIVE;

		public bool Read(long address, byte[] buffer, int length)
		{
			return address > 0
				&& ReadProcessMemory(_handle, new IntPtr(address), buffer, new IntPtr(length), out IntPtr read)
				&& read.ToInt64() == length;
		}

		public byte[]? Read(long address, int length)
		{
			byte[] buffer = new byte[length];
			return Read(address, buffer, length) ? buffer : null;
		}

		public long ReadInt64(long address)
		{
			byte[]? b = Read(address, 8);
			return b == null ? 0 : BitConverter.ToInt64(b, 0);
		}

		/// <summary>
		/// Size of the module mapped at <paramref name="moduleBase"/>, measured from its memory regions. The
		/// game's anti-tamper scrambles SizeOfImage in its PE header, so Process.MainModule's size is wrong,
		/// and it remaps the image (MEM_MAPPED rather than MEM_IMAGE, still-encrypted pages no-access).
		/// </summary>
		public long ImageSize(long moduleBase)
		{
			long address = moduleBase;
			int infoSize = Marshal.SizeOf<MEMORY_BASIC_INFORMATION64>();
			while (VirtualQueryEx(_handle, new IntPtr(address), out MEMORY_BASIC_INFORMATION64 info, new IntPtr(infoSize)) != IntPtr.Zero
				&& (long) info.AllocationBase == moduleBase && (info.Type == MEM_IMAGE || info.Type == MEM_MAPPED) && info.RegionSize > 0)
			{
				address = (long) info.BaseAddress + (long) info.RegionSize;
			}
			return address - moduleBase;
		}

		/// <summary>Committed, readable, writable private memory: where the game's heaps live.</summary>
		public IEnumerable<(long Base, long Size)> PrivateReadWriteRegions()
		{
			long address = 0x10000;
			int infoSize = Marshal.SizeOf<MEMORY_BASIC_INFORMATION64>();
			while (address < 0x7FFF_FFFE_FFFF)
			{
				if (VirtualQueryEx(_handle, new IntPtr(address), out MEMORY_BASIC_INFORMATION64 info, new IntPtr(infoSize)) == IntPtr.Zero)
				{
					yield break;
				}
				long size = (long) info.RegionSize;
				if (size <= 0)
				{
					yield break;
				}
				if (info.State == MEM_COMMIT && info.Type == MEM_PRIVATE && (info.Protect & (PAGE_READWRITE | PAGE_EXECUTE_READWRITE)) != 0
					&& (info.Protect & (PAGE_GUARD | PAGE_NOACCESS | PAGE_WRITECOMBINE)) == 0)
				{
					yield return ((long) info.BaseAddress, size);
				}
				address = (long) info.BaseAddress + size;
			}
		}

		public void Dispose()
		{
			if (_handle != IntPtr.Zero)
			{
				CloseHandle(_handle);
				_handle = IntPtr.Zero;
			}
		}

		private const uint PROCESS_VM_READ = 0x0010;
		private const uint PROCESS_QUERY_INFORMATION = 0x0400;
		private const uint STILL_ACTIVE = 259;
		private const uint MEM_COMMIT = 0x1000;
		private const uint MEM_PRIVATE = 0x20000;
		private const uint MEM_IMAGE = 0x1000000;
		private const uint MEM_MAPPED = 0x40000;
		private const uint PAGE_NOACCESS = 0x01;
		private const uint PAGE_READWRITE = 0x04;
		private const uint PAGE_EXECUTE_READWRITE = 0x40;
		private const uint PAGE_GUARD = 0x100;
		private const uint PAGE_WRITECOMBINE = 0x400;

		[StructLayout(LayoutKind.Sequential)]
		private struct MEMORY_BASIC_INFORMATION64
		{
			public ulong BaseAddress;
			public ulong AllocationBase;
			public uint AllocationProtect;
			public uint Alignment1;
			public ulong RegionSize;
			public uint State;
			public uint Protect;
			public uint Type;
			public uint Alignment2;
		}

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool CloseHandle(IntPtr handle);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool ReadProcessMemory(IntPtr process, IntPtr baseAddress, byte[] buffer, IntPtr size, out IntPtr bytesRead);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address, out MEMORY_BASIC_INFORMATION64 buffer, IntPtr length);
	}
}
