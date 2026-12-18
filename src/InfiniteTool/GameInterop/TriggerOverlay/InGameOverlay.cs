using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>
	/// The tool's side of the in-game renderer (shared with Infinite-runtime-tagviewer). Loads IRTVOverlay.dll into the game, which hooks the game's
	/// Present and draws the volumes into the game's own frames using the camera of each frame, so the
	/// overlay never lags the picture. Volumes and settings reach the DLL through shared memory.
	/// </summary>
	public sealed class InGameOverlay : IDisposable
	{
		// Layout mirrors src/TriggerOverlay/src/SharedLayout.h.
		private const uint Magic = 0x56545249;
		private const uint LayoutVersion = 2;
		private const int SharedSize = 8 * 1024 * 1024;
		private const int HooksOffset = 0x400;
		private const int MaxHooks = 16;
		private const int HookEntrySize = 32;
		private const int VolumesOffset = 0x1000;
		private const int MaxVolumes = 16384;
		private const int FloatsOffset = 0x200000;
		private const int MaxFloats = 0x100000;
		private const int TextOffset = 0x600000;
		private const int MaxTextBytes = 0x200000;
		private const int RecordSize = 96;

		private const int OffMagic = 0, OffVersion = 4, OffSequence = 8, OffEnabled = 12, OffCamera = 16, OffShowLabels = 24,
			OffCategoryMask = 28, OffMaxDistance = 32, OffMaxLabels = 36, OffUnload = 40, OffVolumeCount = 44, OffFloatCount = 48,
			OffTextBytes = 52, OffColors = 56, OffHookSequence = 88, OffHookCount = 92, OffPulseChecked = 96, OffBspOptions = 100, OffBspUnloadedColor = 104,
			OffDllState = 152, OffDllFrames = 156, OffDllWidth = 160, OffDllHeight = 164, OffDllMessage = 300,
			OffDllHooksActive = 556, OffDllChecksSeen = 560, OffDllRecentChecks = 564;

		public enum DllState : uint { None = 0, Loaded = 1, Hooked = 2, Drawing = 3, Unloaded = 4, Failed = 0xFFFFFFFF }

		private readonly int _processId;
		private IntPtr _mapping;
		private IntPtr _view;

		public InGameOverlay(int processId)
		{
			_processId = processId;
			string user = WindowsIdentity.GetCurrent().User?.Value ?? "IU";
			// The game runs as the same user at medium integrity, while the tool may run elevated, so the
			// mapping grants that user access explicitly and carries a medium label the game can write to.
			string sddl = $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{user})S:(ML;;NW;;;ME)";
			if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out IntPtr descriptor, IntPtr.Zero))
			{
				throw new InvalidOperationException("Couldn't build the shared memory permissions (error " + Marshal.GetLastWin32Error() + ").");
			}
			try
			{
				SECURITY_ATTRIBUTES attributes = new() { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = descriptor };
				_mapping = CreateFileMappingW(new IntPtr(-1), ref attributes, PAGE_READWRITE, 0, SharedSize, MappingName(processId));
			}
			finally
			{
				LocalFree(descriptor);
			}
			if (_mapping == IntPtr.Zero)
			{
				throw new InvalidOperationException("Couldn't create the overlay's shared memory (error " + Marshal.GetLastWin32Error() + ").");
			}
			_view = MapViewOfFile(_mapping, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, new IntPtr(SharedSize));
			if (_view == IntPtr.Zero)
			{
				CloseHandle(_mapping);
				throw new InvalidOperationException("Couldn't map the overlay's shared memory (error " + Marshal.GetLastWin32Error() + ").");
			}
			// A DLL left loaded by an earlier session (of this tool or IRTV) keeps the mapping alive; its data stays valid.
			if ((uint) Marshal.ReadInt32(_view, OffMagic) != Magic)
			{
				Marshal.WriteInt32(_view, OffVersion, (int) LayoutVersion);
				Marshal.WriteInt32(_view, OffMagic, unchecked((int) Magic));
			}
			Marshal.WriteInt32(_view, OffUnload, 0);
		}

		public static string MappingName(int processId) => "Local\\IRTVOverlay_" + processId;

		/// <summary>Where the tool expects the DLL: next to its own exe.</summary>
		public static string DllPath => Path.Combine(AppContext.BaseDirectory, "IRTVOverlay.dll");

		public DllState State => (DllState) (uint) Marshal.ReadInt32(_view, OffDllState);

		public bool IsDllRunning => State is DllState.Loaded or DllState.Hooked or DllState.Drawing;

		public uint FramesDrawn => (uint) Marshal.ReadInt32(_view, OffDllFrames);

		public string Message
		{
			get
			{
				byte[] bytes = new byte[256];
				Marshal.Copy(_view + OffDllMessage, bytes, 0, bytes.Length);
				int end = Array.IndexOf(bytes, (byte) 0);
				return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
			}
		}

		public (int Width, int Height) BackBufferSize => (Marshal.ReadInt32(_view, OffDllWidth), Marshal.ReadInt32(_view, OffDllHeight));

		/// <summary>Script check hooks the DLL has in place.</summary>
		public int HooksActive => Marshal.ReadInt32(_view, OffDllHooksActive);

		/// <summary>Volume checks the DLL has seen since it loaded.</summary>
		public uint ChecksSeen => (uint) Marshal.ReadInt32(_view, OffDllChecksSeen);

		/// <summary>The last volume values the scripts tested (diagnostics).</summary>
		public uint[] RecentChecks => Enumerable.Range(0, 16).Select(i => (uint) Marshal.ReadInt32(_view, OffDllRecentChecks + (i * 4))).ToArray();

		/// <summary>Tells the DLL which native-function pointers to redirect so it can see volume checks.</summary>
		public void SetHooks(IReadOnlyList<ScriptCheckFinder.Hook> hooks, bool pulse)
		{
			int count = Math.Min(hooks.Count, MaxHooks);
			for (int i = 0; i < count; i++)
			{
				IntPtr entry = _view + HooksOffset + (i * HookEntrySize);
				Marshal.WriteInt64(entry, 0, hooks[i].Slot);
				Marshal.WriteInt64(entry, 8, hooks[i].Native);
				Marshal.WriteInt32(entry, 16, 0); // volume is in rcx
				Marshal.WriteInt32(entry, 20, 0);
				Marshal.WriteInt64(entry, 24, 0);
			}
			Marshal.WriteInt32(_view, OffHookCount, count);
			Marshal.WriteInt32(_view, OffPulseChecked, pulse ? 1 : 0);
			Interlocked.MemoryBarrier();
			Marshal.WriteInt32(_view, OffHookSequence, Marshal.ReadInt32(_view, OffHookSequence) + 1);
		}

		public void SetPulse(bool pulse)
		{
			Marshal.WriteInt32(_view, OffPulseChecked, pulse ? 1 : 0);
		}

		/// <summary>
		/// Loads the DLL into the game unless it's already there. A copy is loaded rather than the file
		/// itself, so the DLL can be rebuilt or replaced while the game still has an older one loaded.
		/// </summary>
		public void Load()
		{
			if (IsDllRunning)
			{
				return;
			}
			if (!File.Exists(DllPath))
			{
				throw new FileNotFoundException("IRTVOverlay.dll isn't next to InfiniteTool. Build src\\TriggerOverlay\\IRTVOverlay.vcxproj first.", DllPath);
			}

			string folder = Path.Combine(Path.GetTempPath(), "IRTVOverlay");
			Directory.CreateDirectory(folder);
			foreach (string old in Directory.EnumerateFiles(folder, "IRTVOverlay_*.dll"))
			{
				try
				{
					File.Delete(old); // fails for copies still loaded somewhere, which is fine
				}
				catch (IOException)
				{
				}
				catch (UnauthorizedAccessException)
				{
				}
			}
			string copy = Path.Combine(folder, $"IRTVOverlay_{DateTime.Now:yyyyMMdd_HHmmss_fff}.dll");
			File.Copy(DllPath, copy);

			Marshal.WriteInt32(_view, OffDllState, (int) DllState.None);
			Marshal.WriteInt32(_view, OffUnload, 0);
			LoadLibraryInGame(copy);
		}

		/// <summary>Asks the DLL to remove its hooks and unload itself.</summary>
		public void RequestUnload()
		{
			Marshal.WriteInt32(_view, OffEnabled, 0);
			Marshal.WriteInt32(_view, OffUnload, 1);
		}

		[Flags]
		public enum BspOptions : uint { None = 0, Grid = 1, DistanceReadout = 2 }

		/// <summary>Set in a BSP face's index field: the BSP isn't loaded, the face is drawn for reference only.</summary>
		public const uint BspFaceUnloaded = 0x8000_0000;

		public void Configure(bool enabled, bool showLabels, uint categoryMask, float maxDistance, int maxLabels, IReadOnlyList<uint> colors, BspOptions bspOptions, uint unloadedBspColor)
		{
			Marshal.WriteInt32(_view, OffBspOptions, (int) bspOptions);
			Marshal.WriteInt32(_view, OffBspUnloadedColor, unchecked((int) unloadedBspColor));
			Marshal.WriteInt32(_view, OffShowLabels, showLabels ? 1 : 0);
			Marshal.WriteInt32(_view, OffCategoryMask, unchecked((int) categoryMask));
			Marshal.WriteInt32(_view, OffMaxDistance, BitConverter.SingleToInt32Bits(maxDistance));
			Marshal.WriteInt32(_view, OffMaxLabels, maxLabels);
			for (int i = 0; i < 8; i++)
			{
				Marshal.WriteInt32(_view, OffColors + (i * 4), unchecked((int) (i < colors.Count ? colors[i] : 0xFFFFFFFF)));
			}
			Marshal.WriteInt32(_view, OffEnabled, enabled ? 1 : 0);
		}

		public void SetCamera(long address)
		{
			Marshal.WriteInt64(_view, OffCamera, address);
		}

		/// <summary>Index for volumes the scripts can't test (other loaded levels); never pulses.</summary>
		public const uint NoScriptIndex = uint.MaxValue;

		/// <summary>
		/// Replaces the volumes the DLL draws. The DLL picks them up at its next frame.
		/// <paramref name="scriptIndex"/> gives each volume the index scripts test it by (see
		/// <see cref="ActiveVolumeList"/>), or <see cref="NoScriptIndex"/>.
		/// </summary>
		public void Publish(IEnumerable<LevelVolumes> levels, Func<LevelVolumes, TriggerVolume, uint> scriptIndex, IReadOnlyList<BspEdgeFace> bspFaces)
		{
			// BSP edge faces go in as flat volumes: footprint on the face's plane, zero height. Their index field
			// carries which sides to outline instead of a script index, and whether the BSP is loaded (see
			// SharedLayout.h).
			List<(TriggerVolume Volume, uint ScriptIndex)> volumes = levels
				.SelectMany(l => l.Volumes.Select(v => (v, scriptIndex(l, v))))
				.Concat(bspFaces.Select(f => (FaceVolume(f), (f.OutlineMask & BspEdgeFace.AllSides) | (f.Loaded ? 0 : BspFaceUnloaded))))
				.Take(MaxVolumes)
				.ToList();
			byte[] records = new byte[volumes.Count * RecordSize];
			List<float> floats = new();
			MemoryStream text = new();
			for (int i = 0; i < volumes.Count; i++)
			{
				TriggerVolume v = volumes[i].Volume;
				if (floats.Count + (v.Footprint.Length * 2) > MaxFloats)
				{
					break;
				}
				byte[] label = v.Category == VolumeCategory.BspEdge ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(v.LabelText);
				int textOffset = (int) text.Length;
				if (textOffset + label.Length <= MaxTextBytes)
				{
					text.Write(label, 0, label.Length);
				}
				else
				{
					label = Array.Empty<byte>();
				}

				Span<byte> r = records.AsSpan(i * RecordSize, RecordSize);
				Matrix4x4 m = v.Rotation;
				float[] values =
				{
					v.Position.X, v.Position.Y, v.Position.Z,
					m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33,
					v.ZMin, v.ZMax,
					v.Center.X, v.Center.Y, v.Center.Z, v.Radius,
				};
				MemoryMarshal.Cast<float, byte>(values.AsSpan()).CopyTo(r);
				BitConverter.TryWriteBytes(r.Slice(72), (uint) v.Category);
				BitConverter.TryWriteBytes(r.Slice(76), (uint) floats.Count);
				BitConverter.TryWriteBytes(r.Slice(80), (uint) v.Footprint.Length);
				BitConverter.TryWriteBytes(r.Slice(84), (uint) textOffset);
				BitConverter.TryWriteBytes(r.Slice(88), (uint) label.Length);
				BitConverter.TryWriteBytes(r.Slice(92), volumes[i].ScriptIndex); // the value scripts pass to volume tests
				foreach (Vector2 p in v.Footprint)
				{
					floats.Add(p.X);
					floats.Add(p.Y);
				}
			}

			// Seqlock: an odd sequence tells the DLL the data is being rewritten.
			int sequence = Marshal.ReadInt32(_view, OffSequence) & ~1;
			Marshal.WriteInt32(_view, OffSequence, sequence + 1);
			Interlocked.MemoryBarrier();
			Marshal.Copy(records, 0, _view + VolumesOffset, records.Length);
			float[] floatArray = floats.ToArray();
			Marshal.Copy(floatArray, 0, _view + FloatsOffset, floatArray.Length);
			byte[] textBytes = text.ToArray();
			Marshal.Copy(textBytes, 0, _view + TextOffset, textBytes.Length);
			Marshal.WriteInt32(_view, OffVolumeCount, volumes.Count);
			Marshal.WriteInt32(_view, OffFloatCount, floatArray.Length);
			Marshal.WriteInt32(_view, OffTextBytes, textBytes.Length);
			Interlocked.MemoryBarrier();
			Marshal.WriteInt32(_view, OffSequence, sequence + 2);
		}

		/// <summary>
		/// A BSP edge face as a flat volume. Its frame is the face's plane (local z = the outward normal) with the
		/// origin where the plane is nearest the world origin, so pieces on the same plane share a grid.
		/// </summary>
		private static TriggerVolume FaceVolume(BspEdgeFace face)
		{
			Vector3 n = Vector3.Normalize(face.Normal);
			Vector3 u = Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX));
			Vector3 v = Vector3.Cross(n, u);
			Vector3 origin = n * Vector3.Dot(n, face.Points[0]);
			Vector3 centre = face.Points.Aggregate(Vector3.Zero, (sum, p) => sum + p) / face.Points.Length;
			return new TriggerVolume
			{
				Category = VolumeCategory.BspEdge,
				Index = face.Bsp,
				Position = origin,
				Rotation = new Matrix4x4(u.X, u.Y, u.Z, 0, v.X, v.Y, v.Z, 0, n.X, n.Y, n.Z, 0, 0, 0, 0, 1),
				Footprint = face.Points.Select(p => new Vector2(Vector3.Dot(p - origin, u), Vector3.Dot(p - origin, v))).ToArray(),
				ZMin = 0,
				ZMax = 0,
				Center = centre,
				Radius = face.Points.Max(p => Vector3.Distance(p, centre)),
			};
		}

		private void LoadLibraryInGame(string dllPath)
		{
			IntPtr process = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ, false, _processId);
			if (process == IntPtr.Zero)
			{
				throw new InvalidOperationException("Couldn't open the game to load the overlay (error " + Marshal.GetLastWin32Error() + ").");
			}
			IntPtr remote = IntPtr.Zero;
			try
			{
				byte[] path = Encoding.Unicode.GetBytes(dllPath + "\0");
				remote = VirtualAllocEx(process, IntPtr.Zero, new IntPtr(path.Length), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
				if (remote == IntPtr.Zero || !WriteProcessMemory(process, remote, path, new IntPtr(path.Length), out _))
				{
					throw new InvalidOperationException("Couldn't pass the DLL path to the game (error " + Marshal.GetLastWin32Error() + ").");
				}
				// kernel32 sits at the same address in every process for this boot.
				IntPtr loadLibrary = GetProcAddress(GetModuleHandleW("kernel32.dll"), "LoadLibraryW");
				IntPtr thread = CreateRemoteThread(process, IntPtr.Zero, IntPtr.Zero, loadLibrary, remote, 0, out _);
				if (thread == IntPtr.Zero)
				{
					throw new InvalidOperationException("Couldn't start the loader thread in the game (error " + Marshal.GetLastWin32Error() + ").");
				}
				WaitForSingleObject(thread, 10000);
				GetExitCodeThread(thread, out uint module);
				CloseHandle(thread);
				if (module == 0)
				{
					throw new InvalidOperationException("The game couldn't load IRTVOverlay.dll.");
				}
			}
			finally
			{
				if (remote != IntPtr.Zero)
				{
					VirtualFreeEx(process, remote, IntPtr.Zero, MEM_RELEASE);
				}
				CloseHandle(process);
			}
		}

		public void Dispose()
		{
			if (_view != IntPtr.Zero)
			{
				UnmapViewOfFile(_view);
				_view = IntPtr.Zero;
			}
			if (_mapping != IntPtr.Zero)
			{
				CloseHandle(_mapping);
				_mapping = IntPtr.Zero;
			}
		}

		private const uint PAGE_READWRITE = 0x04;
		private const uint FILE_MAP_WRITE = 0x0002;
		private const uint FILE_MAP_READ = 0x0004;
		private const uint MEM_COMMIT = 0x1000;
		private const uint MEM_RESERVE = 0x2000;
		private const uint MEM_RELEASE = 0x8000;
		private const uint PROCESS_CREATE_THREAD = 0x0002;
		private const uint PROCESS_VM_OPERATION = 0x0008;
		private const uint PROCESS_VM_READ = 0x0010;
		private const uint PROCESS_VM_WRITE = 0x0020;
		private const uint PROCESS_QUERY_INFORMATION = 0x0400;

		[StructLayout(LayoutKind.Sequential)]
		private struct SECURITY_ATTRIBUTES
		{
			public int nLength;
			public IntPtr lpSecurityDescriptor;
			public int bInheritHandle;
		}

		[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, IntPtr size);

		[DllImport("kernel32.dll")]
		private static extern IntPtr LocalFree(IntPtr memory);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		private static extern IntPtr CreateFileMappingW(IntPtr file, ref SECURITY_ATTRIBUTES attributes, uint protect, uint sizeHigh, uint sizeLow, string name);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, IntPtr size);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool UnmapViewOfFile(IntPtr view);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool CloseHandle(IntPtr handle);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, IntPtr size, uint type, uint protect);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, IntPtr size, uint type);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr written);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
		private static extern IntPtr GetModuleHandleW(string name);

		[DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
		private static extern IntPtr GetProcAddress(IntPtr module, string name);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attributes, IntPtr stackSize, IntPtr start, IntPtr parameter, uint flags, out uint threadId);

		[DllImport("kernel32.dll")]
		private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

		[DllImport("kernel32.dll")]
		private static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);
	}
}
