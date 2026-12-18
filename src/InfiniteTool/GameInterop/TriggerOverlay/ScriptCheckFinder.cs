using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>
	/// Finds where the mission scripts' volume tests (volume_test_players and friends) reach native code,
	/// so the overlay DLL can see which volumes are being checked. Read-only.
	///
	/// HavokScript globals are table entries [string name][C function]. Each C function object points at
	/// the shared binding dispatcher and holds a binding object (+0x30); the binding keeps a functor
	/// (+0x98) whose call method loads the volume into ecx and jumps through the functor's native
	/// function pointer (+0x8). That pointer, in game heap memory, is what the DLL redirects.
	/// </summary>
	public static class ScriptCheckFinder
	{
		/// <summary>Script functions whose first argument is a trigger volume.</summary>
		public static readonly string[] Functions =
		{
			"volume_test_players", "volume_test_players_all", "volume_test_object", "TriggerVolume_ContainsUnit",
		};

		// HavokScript layout (same on the builds checked so far).
		private const int StringLengthOffset = 0x8;
		private const int StringCharsOffset = 0x14;
		private const uint TypeString = 4;
		private const uint TypeCFunction = 10;
		private const int ClosureBindingOffset = 0x30;
		private const int BindingFunctorOffset = 0x98;
		private const int FunctorNativeOffset = 0x8;

		// Functor call methods that pass the first argument in ecx and tail-jump to the native function.
		private static readonly byte[][] FunctorCallPatterns =
		{
			new byte[] { 0x48, 0x8B, 0x41, 0x08, 0x8B, 0x0A, 0x48, 0xFF, 0xE0 },                                     // f(int)
			new byte[] { 0x48, 0x8B, 0x41, 0x08, 0x4C, 0x8B, 0xCA, 0x41, 0x8B, 0x10, 0x41, 0x8B, 0x09, 0x48, 0xFF, 0xE0 }, // f(int, int)
		};

		public sealed record Hook(string Function, long Slot, long Native);

		/// <summary>
		/// Finds the hook points. <paramref name="current"/> are the ones already handed to the DLL: their
		/// slots now hold the DLL's thunk rather than the native function, so they're recognised by slot.
		/// </summary>
		public static List<Hook> Find(ProcessMemory memory, long moduleBase, long moduleSize, CancellationToken cancel,
			IReadOnlyCollection<Hook>? current = null, Action<string>? log = null)
		{
			Dictionary<long, Hook> hooked = (current ?? Array.Empty<Hook>()).GroupBy(h => h.Slot).ToDictionary(g => g.Key, g => g.First());
			// 1. The interned name strings (one per script VM).
			Dictionary<long, string> names = new();
			byte[][] needles = Functions.Select(f => Encoding.ASCII.GetBytes(f + "\0")).ToArray();
			const int chunk = 4 * 1024 * 1024;
			byte[] buffer = new byte[chunk + 64];
			List<(long Base, long Size)> regions = memory.PrivateReadWriteRegions().Where(r => r.Size < 0x8000_0000L).ToList();
			foreach ((long regionBase, long regionSize) in regions)
			{
				for (long offset = 0; offset < regionSize; offset += chunk)
				{
					cancel.ThrowIfCancellationRequested();
					int length = (int) Math.Min(chunk + 64, regionSize - offset);
					if (!memory.Read(regionBase + offset, buffer, length))
					{
						continue;
					}
					ReadOnlySpan<byte> span = buffer.AsSpan(0, length);
					for (int n = 0; n < needles.Length; n++)
					{
						int at = 0;
						while (true)
						{
							int index = span.Slice(at).IndexOf(needles[n]);
							if (index < 0 || at + index >= chunk)
							{
								break;
							}
							int chars = at + index;
							if (chars >= StringCharsOffset && BitConverter.ToInt32(buffer, chars - StringCharsOffset + StringLengthOffset) == needles[n].Length - 1)
							{
								names[regionBase + offset + chars - StringCharsOffset] = Functions[n];
							}
							at = chars + 1;
						}
					}
				}
			}
			log?.Invoke($"volume test names found: {names.Count}");
			if (names.Count == 0)
			{
				return new List<Hook>();
			}

			// 2. Table entries keyed by those strings: [tag 4][name][tag 10][C function].
			long min = names.Keys.Min(), max = names.Keys.Max();
			List<(long Closure, string Function)> functions = new();
			foreach ((long regionBase, long regionSize) in regions)
			{
				for (long offset = 0; offset < regionSize; offset += chunk)
				{
					cancel.ThrowIfCancellationRequested();
					int length = (int) Math.Min(chunk + 32, regionSize - offset);
					if (!memory.Read(regionBase + offset, buffer, length))
					{
						continue;
					}
					ReadOnlySpan<long> q = MemoryMarshal.Cast<byte, long>(buffer.AsSpan(0, length - (length % 8)));
					int limit = Math.Min(q.Length - 2, chunk / 8);
					for (int i = 1; i < limit; i++)
					{
						long v = q[i];
						if (v < min || v > max || !names.TryGetValue(v, out string? function))
						{
							continue;
						}
						if ((uint) q[i - 1] == TypeString && (uint) q[i + 1] == TypeCFunction)
						{
							functions.Add((q[i + 2], function));
						}
					}
				}
			}

			log?.Invoke($"script functions found: {functions.Count}");

			// 3. Follow each C function to its functor and check it is the kind the DLL understands.
			List<Hook> hooks = new();
			foreach ((long closure, string function) in functions.Distinct())
			{
				long binding = memory.ReadInt64(closure + ClosureBindingOffset);
				long functor = binding > 0x10000 ? memory.ReadInt64(binding + BindingFunctorOffset) : 0;
				if (functor < 0x10000)
				{
					log?.Invoke($"{function}: closure 0x{closure:X} binding 0x{binding:X} has no functor");
					continue;
				}
				long vtable = memory.ReadInt64(functor);
				long native = memory.ReadInt64(functor + FunctorNativeOffset);
				if (!InImage(native, moduleBase, moduleSize) && hooked.TryGetValue(functor + FunctorNativeOffset, out Hook? existing))
				{
					native = existing.Native; // already redirected to the DLL's thunk
				}
				if (!InImage(vtable, moduleBase, moduleSize) || !InImage(native, moduleBase, moduleSize))
				{
					log?.Invoke($"{function}: functor 0x{functor:X} vtable 0x{vtable:X} native 0x{native:X} not in the image");
					continue;
				}
				long call = memory.ReadInt64(vtable + 0x10);
				byte[]? code = InImage(call, moduleBase, moduleSize) ? memory.Read(call, 16) : null;
				if (code != null && FunctorCallPatterns.Any(p => code.AsSpan(0, p.Length).SequenceEqual(p)))
				{
					hooks.Add(new Hook(function, functor + FunctorNativeOffset, native));
				}
				else
				{
					log?.Invoke($"{function}: functor call method 0x{call:X} isn't a known shape ({(code == null ? "unreadable" : Convert.ToHexString(code))})");
				}
			}
			return hooks.GroupBy(h => h.Slot).Select(g => g.First()).ToList();
		}

		private static bool InImage(long address, long moduleBase, long moduleSize) => address >= moduleBase && address < moduleBase + moduleSize;
	}
}
