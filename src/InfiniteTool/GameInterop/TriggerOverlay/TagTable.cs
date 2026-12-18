using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>
	/// Finds the game's "tag instances" table (every loaded tag, with its group and data pointer).
	/// The table names itself at the start of its header, so builds without a known pointer are found
	/// by searching the heaps for that name.
	/// </summary>
	public static class TagTable
	{
		/// <summary>Build -> image offset of the pointer to the table header.</summary>
		private static readonly Dictionary<string, long> KnownPointers = new()
		{
			["6.10021.16272.0"] = 0x41A79E8, // March 2022 speedrun build
			["6.10026.18197.0"] = 0x3ED1A80, // current patch
		};

		private static readonly byte[] HeaderName = Encoding.ASCII.GetBytes("tag instances\0");

		/// <summary>Address of the table header, or 0. <paramref name="source"/> says how it was found.</summary>
		public static long Find(ProcessMemory memory, long moduleBase, long moduleSize, string version, CancellationToken cancel, out string source)
		{
			if (KnownPointers.TryGetValue(version, out long rva))
			{
				long header = memory.ReadInt64(moduleBase + rva);
				if (IsValidHeader(memory, header))
				{
					source = $"image+0x{rva:X}";
					return header;
				}
			}

			const int chunk = 4 * 1024 * 1024;
			byte[] buffer = new byte[chunk + HeaderName.Length];
			foreach ((long regionBase, long regionSize) in memory.PrivateReadWriteRegions())
			{
				for (long offset = 0; offset < regionSize; offset += chunk)
				{
					cancel.ThrowIfCancellationRequested();
					int length = (int) Math.Min(chunk + HeaderName.Length, regionSize - offset);
					if (!memory.Read(regionBase + offset, buffer, length))
					{
						continue;
					}
					ReadOnlySpan<byte> span = buffer.AsSpan(0, length);
					int at = 0;
					while (true)
					{
						int index = span.Slice(at).IndexOf(HeaderName);
						if (index < 0 || at + index >= chunk)
						{
							break;
						}
						long header = regionBase + offset + at + index;
						if (IsValidHeader(memory, header))
						{
							long pointer = FindPointerInImage(memory, moduleBase, moduleSize, header);
							source = pointer != 0 ? $"heap search (pointer at image+0x{pointer - moduleBase:X})" : "heap search";
							return header;
						}
						at += index + 1;
					}
				}
			}
			source = "not found";
			return 0;
		}

		public static bool IsValidHeader(ProcessMemory memory, long address)
		{
			byte[]? header = address > 0x10000 ? memory.Read(address, 0x80) : null;
			if (header == null || !header.AsSpan(0, HeaderName.Length).SequenceEqual(HeaderName))
			{
				return false;
			}
			int count = BitConverter.ToInt32(header, 0x6C);
			long data = BitConverter.ToInt64(header, 0x78);
			if (count <= 0 || count > 0x100000 || data < 0x10000)
			{
				return false;
			}
			// A stray copy of the name won't be followed by entries pointing at real tag groups.
			int entries = Math.Min(count, 64);
			byte[]? table = memory.Read(data, entries * 52);
			if (table == null)
			{
				return false;
			}
			int valid = 0;
			for (int i = 0; i < entries; i++)
			{
				long group = BitConverter.ToInt64(table, (i * 52) + 8);
				byte[]? tag = group > 0x10000 ? memory.Read(group + 0xC, 4) : null;
				if (tag != null && Array.TrueForAll(tag, b => b >= 0x20 && b <= 0x7E))
				{
					valid++;
				}
			}
			return valid > 0;
		}

		private static long FindPointerInImage(ProcessMemory memory, long moduleBase, long moduleSize, long value)
		{
			const int chunk = 4 * 1024 * 1024;
			byte[] buffer = new byte[chunk];
			for (long offset = 0; offset < moduleSize; offset += chunk)
			{
				int length = (int) Math.Min(chunk, moduleSize - offset);
				if (!memory.Read(moduleBase + offset, buffer, length))
				{
					continue;
				}
				int index = MemoryMarshal.Cast<byte, long>(buffer.AsSpan(0, length - (length % 8))).IndexOf(value);
				if (index >= 0)
				{
					return moduleBase + offset + (index * 8L);
				}
			}
			return 0;
		}
	}
}
