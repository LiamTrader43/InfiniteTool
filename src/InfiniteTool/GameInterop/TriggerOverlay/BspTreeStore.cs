using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>A BSP's location tree as raw bytes, as the game holds it: nodes, supernodes and planes.</summary>
	internal sealed class TreeData
	{
		public TreeData(byte[] nodes, byte[] supernodes, byte[] planes)
		{
			Nodes = nodes;
			Supernodes = supernodes;
			Planes = planes;
		}

		public byte[] Nodes { get; }
		public byte[] Supernodes { get; }
		public byte[] Planes { get; }

		public bool SameAs(TreeData other) => Nodes.AsSpan().SequenceEqual(other.Nodes) && Supernodes.AsSpan().SequenceEqual(other.Supernodes) && Planes.AsSpan().SequenceEqual(other.Planes);
	}

	/// <summary>
	/// Remembers every BSP tree seen loaded, by the sbsp tag's global id, in memory and on disk
	/// (%LOCALAPPDATA%\InfiniteTool\BspCache\&lt;build&gt;), so BSPs that aren't loaded can still be drawn, in
	/// later sessions too. Disk errors only cost the memory: the overlay works without it.
	/// </summary>
	internal sealed class BspTreeStore
	{
		private const uint Magic = 0x54505342; // "BSPT"
		private const uint FormatVersion = 1;
		private const int MaxBytes = 64 * 1024 * 1024;

		private readonly string? _folder;
		private readonly Dictionary<uint, TreeData> _trees = new();
		private readonly HashSet<uint> _notOnDisk = new();

		public BspTreeStore(string version)
		{
			try
			{
				_folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniteTool", "BspCache", version);
			}
			catch
			{
				_folder = null;
			}
		}

		/// <summary>
		/// Notes a loaded BSP's tree and returns the copy to use: the one already held when nothing changed (so
		/// work built from it can be kept), otherwise this one, saved to disk.
		/// </summary>
		public TreeData Remember(uint tagId, TreeData data)
		{
			if (Recall(tagId) is TreeData known && known.SameAs(data))
			{
				return known;
			}
			_trees[tagId] = data;
			_notOnDisk.Remove(tagId);
			Save(tagId, data);
			return data;
		}

		/// <summary>The tree last seen for this BSP, from memory or disk, or null if it's never been loaded.</summary>
		public TreeData? Recall(uint tagId)
		{
			if (_trees.TryGetValue(tagId, out TreeData? data))
			{
				return data;
			}
			if (_notOnDisk.Contains(tagId))
			{
				return null;
			}
			data = Load(tagId);
			if (data == null)
			{
				_notOnDisk.Add(tagId);
			}
			else
			{
				_trees[tagId] = data;
			}
			return data;
		}

		private string? FileFor(uint tagId) => _folder == null ? null : Path.Combine(_folder, tagId.ToString("X8", CultureInfo.InvariantCulture) + ".bspt");

		private void Save(uint tagId, TreeData data)
		{
			string? file = FileFor(tagId);
			if (file == null)
			{
				return;
			}
			try
			{
				Directory.CreateDirectory(_folder!);
				string temp = file + ".tmp";
				using (BinaryWriter writer = new(File.Create(temp)))
				{
					writer.Write(Magic);
					writer.Write(FormatVersion);
					writer.Write(data.Nodes.Length);
					writer.Write(data.Supernodes.Length);
					writer.Write(data.Planes.Length);
					writer.Write(data.Nodes);
					writer.Write(data.Supernodes);
					writer.Write(data.Planes);
				}
				File.Move(temp, file, true);
			}
			catch
			{
				// best effort: it's still remembered for this session
			}
		}

		private TreeData? Load(uint tagId)
		{
			string? file = FileFor(tagId);
			if (file == null || !File.Exists(file))
			{
				return null;
			}
			try
			{
				using BinaryReader reader = new(File.OpenRead(file));
				if (reader.ReadUInt32() != Magic || reader.ReadUInt32() != FormatVersion)
				{
					return null;
				}
				int nodes = reader.ReadInt32(), supernodes = reader.ReadInt32(), planes = reader.ReadInt32();
				if (nodes <= 0 || supernodes < 0 || planes <= 0 || (long) nodes + supernodes + planes > MaxBytes)
				{
					return null;
				}
				byte[] n = reader.ReadBytes(nodes), s = reader.ReadBytes(supernodes), p = reader.ReadBytes(planes);
				return n.Length == nodes && s.Length == supernodes && p.Length == planes ? new TreeData(n, s, p) : null;
			}
			catch
			{
				return null;
			}
		}
	}

	/// <summary>
	/// BSP names by sbsp tag global id, from Data\bsp_names.txt (the file names from the community tag name list,
	/// e.g. "bsp02" or "x20_y07"). Ids are written as the value read from the tag reference.
	/// </summary>
	internal static class BspNames
	{
		private static readonly Lazy<Dictionary<uint, string>> Names = new(Load);

		public static string? Get(uint tagId) => tagId != 0 && Names.Value.TryGetValue(tagId, out string? name) ? name : null;

		private static Dictionary<uint, string> Load()
		{
			Dictionary<uint, string> names = new();
			try
			{
				string file = Path.Combine(AppContext.BaseDirectory, "Data", "bsp_names.txt");
				foreach (string line in File.ReadLines(file))
				{
					int space = line.IndexOf(' ');
					if (space > 0 && uint.TryParse(line.AsSpan(0, space), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id))
					{
						names[id] = line[(space + 1)..].Trim();
					}
				}
			}
			catch
			{
				// no names: BSPs are listed by index
			}
			return names;
		}
	}
}
