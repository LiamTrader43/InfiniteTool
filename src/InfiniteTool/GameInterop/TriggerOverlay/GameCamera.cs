using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>The game's render camera for one frame.</summary>
	public readonly struct CameraFrame
	{
		public CameraFrame(Vector3 position, Vector3 forward, Vector3 up, float tanHalfWidth, float tanHalfHeight)
		{
			Position = position;
			Forward = Vector3.Normalize(forward);
			Up = Vector3.Normalize(up);
			// Halo is right-handed with z up, so forward x up points right.
			Right = Vector3.Normalize(Vector3.Cross(Forward, Up));
			TanHalfWidth = tanHalfWidth;
			TanHalfHeight = tanHalfHeight;
		}

		public Vector3 Position { get; }
		public Vector3 Forward { get; }
		public Vector3 Up { get; }
		public Vector3 Right { get; }

		/// <summary>Half the view width at distance 1 (tan of half the horizontal FOV).</summary>
		public float TanHalfWidth { get; }

		/// <summary>Half the view height at distance 1 (tan of half the vertical FOV).</summary>
		public float TanHalfHeight { get; }

		/// <summary>World point to camera space: x right, y up, z forward (depth).</summary>
		public Vector3 ToView(Vector3 world)
		{
			Vector3 d = world - Position;
			return new Vector3(Vector3.Dot(d, Right), Vector3.Dot(d, Up), Vector3.Dot(d, Forward));
		}
	}

	/// <summary>
	/// Finds and reads the camera the game renders with (gameplay, cutscenes and the menu).
	///
	/// The struct is the engine's render camera. Offsets from its start:
	///   0x00 position, 0x0C forward, 0x18 up, 0x28 vertical FOV (radians),
	///   0x30 window pixel bounds (short top, left, bottom, right),
	///   0xE4 frustum bounds at distance 1 (-tanH, tanH, -tanV, tanV), followed by the projection matrix.
	/// It lives in a heap object the image keeps a pointer to. Builds without a known location are
	/// found by scanning the heaps for that layout.
	/// </summary>
	public sealed class GameCamera
	{
		/// <summary>Build -> (image offset of the pointer to the object holding the camera, camera offset in it).</summary>
		private static readonly Dictionary<string, (long PointerRva, int Offset)> KnownLocations = new()
		{
			["6.10021.16272.0"] = (0x41E6A78, 0x198FC), // March 2022 speedrun build
			["6.10026.18197.0"] = (0x3F108B8, 0x198FC), // current patch (pointer from code signatures; checked before use, scan if wrong)
		};

		private const int FrustumOffset = 0xE4;
		private const int ReadSize = FrustumOffset + 16;

		private readonly ProcessMemory _memory;
		private readonly long _moduleBase;
		private readonly string _version;
		private readonly byte[] _buffer = new byte[ReadSize];
		private long _address;

		public GameCamera(ProcessMemory memory, long moduleBase, string version)
		{
			_memory = memory;
			_moduleBase = moduleBase;
			_version = version;
		}

		/// <summary>Address of the camera struct, or 0 if not found yet.</summary>
		public long Address => Interlocked.Read(ref _address);

		/// <summary>How the camera was found, for the status line.</summary>
		public string Source { get; private set; } = "not found";

		public bool TryRead(out CameraFrame frame)
		{
			frame = default;
			long address = Address;
			return address != 0 && _memory.Read(address, _buffer, ReadSize) && TryParse(_buffer, 0, out frame);
		}

		/// <summary>Tries the known location for this build. Cheap; safe to call often.</summary>
		public bool TryKnownLocation()
		{
			if (!KnownLocations.TryGetValue(_version, out (long PointerRva, int Offset) known))
			{
				return false;
			}
			long holder = _memory.ReadInt64(_moduleBase + known.PointerRva);
			long address = holder == 0 ? 0 : holder + known.Offset;
			if (address != 0 && IsValidAt(address))
			{
				Interlocked.Exchange(ref _address, address);
				Source = $"image+0x{known.PointerRva:X} -> +0x{known.Offset:X}";
				return true;
			}
			return false;
		}

		public bool IsValidAt(long address)
		{
			byte[]? b = _memory.Read(address, ReadSize);
			return b != null && TryParse(b, 0, out _);
		}

		/// <summary>
		/// Scans the game's heaps for render camera structs and keeps the one that moves. Slow (seconds);
		/// run it off the UI thread.
		/// </summary>
		public bool Scan(Action<string>? progress, CancellationToken cancel)
		{
			List<long> candidates = new();
			const int chunk = 4 * 1024 * 1024;
			byte[] buffer = new byte[chunk + ReadSize];
			long scanned = 0, nextReport = 0;
			foreach ((long regionBase, long regionSize) in _memory.PrivateReadWriteRegions())
			{
				if (regionSize > 0x8000_0000L || candidates.Count >= 64)
				{
					continue;
				}
				for (long offset = 0; offset < regionSize && candidates.Count < 64; offset += chunk)
				{
					cancel.ThrowIfCancellationRequested();
					// Read a little past the chunk so a struct starting near its end is seen whole.
					int length = (int) Math.Min(chunk + ReadSize, regionSize - offset);
					if (!_memory.Read(regionBase + offset, buffer, length))
					{
						continue;
					}
					scanned += Math.Min(length, chunk);
					FindCandidates(buffer, length, chunk, regionBase + offset, candidates);
				}
				if (scanned >= nextReport)
				{
					progress?.Invoke($"Looking for the camera... {scanned / (1024 * 1024)} MB searched");
					nextReport = scanned + (256L * 1024 * 1024);
				}
			}

			long best = PickLiveCandidate(candidates);
			if (best == 0)
			{
				return false;
			}
			Interlocked.Exchange(ref _address, best);
			Source = $"heap scan (0x{best:X})";
			return true;
		}

		/// <summary>Adds every struct that starts in the first <paramref name="chunk"/> bytes of the buffer.</summary>
		private static void FindCandidates(byte[] buffer, int length, int chunk, long bufferAddress, List<long> candidates)
		{
			ReadOnlySpan<uint> u = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(0, length - (length % 4)));
			for (int k = FrustumOffset / 4; k + 3 < u.Length; k++)
			{
				// Frustum bounds are (-a, a, -b, b): each pair differs only in the sign bit.
				if ((u[k] ^ u[k + 1]) != 0x8000_0000 || (u[k + 2] ^ u[k + 3]) != 0x8000_0000 || u[k + 1] == 0 || (u[k + 1] & 0x8000_0000) != 0)
				{
					continue;
				}
				int start = (k * 4) - FrustumOffset;
				if (start < chunk && start + ReadSize <= length && TryParse(buffer, start, out _))
				{
					candidates.Add(bufferAddress + start);
				}
			}
		}

		private long PickLiveCandidate(List<long> candidates)
		{
			if (candidates.Count == 0)
			{
				return 0;
			}
			// Copies of the camera exist (last frame, saved game state). The live one changes as the game
			// renders, so sample for a moment and prefer candidates that moved.
			Dictionary<long, byte[]> first = new();
			foreach (long c in candidates)
			{
				byte[]? b = _memory.Read(c, 0x24);
				if (b != null)
				{
					first[c] = b;
				}
			}
			for (int i = 0; i < 20; i++)
			{
				Thread.Sleep(25);
				foreach (long c in candidates)
				{
					byte[]? b = _memory.Read(c, 0x24);
					if (b != null && first.TryGetValue(c, out byte[]? before) && !b.AsSpan().SequenceEqual(before) && IsValidAt(c))
					{
						return c;
					}
				}
			}
			foreach (long c in candidates)
			{
				if (IsValidAt(c))
				{
					return c;
				}
			}
			return 0;
		}

		private static bool TryParse(byte[] b, int start, out CameraFrame frame)
		{
			frame = default;
			Vector3 position = ReadVector(b, start);
			Vector3 forward = ReadVector(b, start + 0x0C);
			Vector3 up = ReadVector(b, start + 0x18);
			if (!IsFinite(position) || position.Length() > 1e6f || !IsUnit(forward) || !IsUnit(up) || Math.Abs(Vector3.Dot(forward, up)) > 0.02f)
			{
				return false;
			}

			short top = BitConverter.ToInt16(b, start + 0x30);
			short left = BitConverter.ToInt16(b, start + 0x32);
			short bottom = BitConverter.ToInt16(b, start + 0x34);
			short right = BitConverter.ToInt16(b, start + 0x36);
			if (top != 0 || left != 0 || bottom < 100 || right < 100)
			{
				return false;
			}

			float tanW = BitConverter.ToSingle(b, start + FrustumOffset + 4);
			float tanH = BitConverter.ToSingle(b, start + FrustumOffset + 12);
			if (BitConverter.ToSingle(b, start + FrustumOffset) != -tanW || BitConverter.ToSingle(b, start + FrustumOffset + 8) != -tanH
				|| !(tanH > 0.05f && tanH < 10f) || !(tanW / tanH > 0.3f && tanW / tanH < 5f))
			{
				return false;
			}

			frame = new CameraFrame(position, forward, up, tanW, tanH);
			return true;
		}

		private static Vector3 ReadVector(byte[] b, int offset) =>
			new(BitConverter.ToSingle(b, offset), BitConverter.ToSingle(b, offset + 4), BitConverter.ToSingle(b, offset + 8));

		private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

		private static bool IsUnit(Vector3 v) => IsFinite(v) && Math.Abs(v.LengthSquared() - 1f) < 0.04f;
	}
}
