using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>What a volume is for, which decides its colour and filter.</summary>
	public enum VolumeCategory { Checkpoint, Script, Teleport, Kill, ZoneSet, Location, Other, BspEdge }

	/// <summary>One trigger volume from the loaded level's levl tag, in world space.</summary>
	public sealed class TriggerVolume
	{
		public static readonly string[] BehaviorNames =
		{
			"none", "kill volume", "safe zone", "unsafe spawn", "begin zone set", "commit zone set", "location", "object kill volume",
		};

		public int Index { get; init; }
		public uint NameId { get; init; }

		/// <summary>The volume's name if a script names it (VOLUMES.x), else null.</summary>
		public string? Name { get; init; }
		public bool IsSector { get; init; }
		public byte Behavior { get; init; }
		public string? ZoneSetName { get; init; }
		public VolumeCategory Category { get; init; }

		/// <summary>Short text under the name: checkpoint title or the script functions that test the volume.</summary>
		public string? ScriptText { get; init; }

		public Vector3 Center { get; init; }
		public float Radius { get; init; }

		// Local frame: world = Position + Vector3.Transform(local, Rotation); local z runs ZMin..ZMax over the footprint.
		public Vector3 Position { get; init; }
		public Matrix4x4 Rotation { get; init; }
		public Vector2[] Footprint { get; init; } = Array.Empty<Vector2>();
		public float ZMin { get; init; }
		public float ZMax { get; init; }

		public string DisplayName => Name ?? $"#{Index} 0x{NameId:X8}";

		public string BehaviorName => Behavior < BehaviorNames.Length ? BehaviorNames[Behavior] : "behavior " + Behavior;

		/// <summary>The label drawn over the volume: name, then what the scripts use it for, then its behavior.</summary>
		public string LabelText
		{
			get
			{
				string text = DisplayName;
				if (ScriptText != null)
				{
					text += "\n" + ScriptText;
				}
				if (ZoneSetName != null)
				{
					text += "\n" + BehaviorName + ": " + ZoneSetName;
				}
				else if (Behavior != 0)
				{
					text += "\n" + BehaviorName;
				}
				return text;
			}
		}
	}

	/// <summary>The trigger volumes of one loaded level tag.</summary>
	public sealed class LevelVolumes
	{
		public uint LevelId { get; init; }

		/// <summary>The levl tag's data in game memory (identifies the level the engine treats as active).</summary>
		public long TagData { get; init; }

		/// <summary>The level's script folder (e.g. dungeon_banished_ship), worked out from which script names match.</summary>
		public string? LevelFolder { get; init; }
		public IReadOnlyList<TriggerVolume> Volumes { get; init; } = Array.Empty<TriggerVolume>();
	}

	/// <summary>
	/// Reads trigger volumes from every loaded levl tag. The layout below is the same on the March 2022
	/// speedrun build and the current campaign build (from IRTV's levl plugins for both).
	/// </summary>
	public sealed class TriggerVolumeReader
	{
		// Tag instance table (datum array) header and entries.
		private const int TagCountOffset = 0x6C;
		private const int TagDataOffset = 0x78;
		private const int TagEntrySize = 52;
		private const int EntryGroupOffset = 0x8;
		private const int EntryDataOffset = 0x10;
		private const int GroupTagOffset = 0xC;

		// levl tag: the "trigger volumes" block and its element fields.
		private const int BlockOffset = 0x3BC;
		private const int ElementSize = 0xD0;
		private const int FieldName = 0x00, FieldObject = 0x04, FieldType = 0x14, FieldBehavior = 0x16, FieldZoneSet = 0x18, FieldOrientation = 0x38,
			FieldPosition = 0x44, FieldExtents = 0x58, FieldZHeight = 0x64, FieldZSink = 0x68, FieldSectorPoints = 0x6C, SectorPointSize = 12;

		private readonly ProcessMemory _memory;
		private readonly Dictionary<long, bool> _isLevelGroup = new();

		private static readonly Dictionary<uint, List<ScriptVolumeLabel>> LabelsByHash = BuildLabels();
		private static readonly Dictionary<uint, string> ZoneSetsByHash =
			ScriptVolumeLabels.ZoneSets.GroupBy(Murmur3.Hash).ToDictionary(g => g.Key, g => g.First());

		public TriggerVolumeReader(ProcessMemory memory)
		{
			_memory = memory;
		}

		/// <summary>
		/// Cheap check of what's loaded: (level id, tag data, volume count, block address) for each levl tag.
		/// The full read only needs repeating when this changes.
		/// </summary>
		public List<(uint Id, long Data, int Count, long Block)> Probe(long tagTableHeader)
		{
			List<(uint, long, int, long)> result = new();
			foreach ((uint id, long data) in FindLevelTags(tagTableHeader))
			{
				byte[]? block = _memory.Read(data + BlockOffset, 20);
				if (block != null)
				{
					result.Add((id, data, BitConverter.ToInt32(block, 16), BitConverter.ToInt64(block, 0)));
				}
			}
			return result;
		}

		public List<LevelVolumes> ReadAll(long tagTableHeader)
		{
			List<LevelVolumes> levels = new();
			foreach ((uint id, long data, int count, long block) in Probe(tagTableHeader))
			{
				byte[]? raw = count > 0 && count < 20000 && block != 0 ? _memory.Read(block, count * ElementSize) : null;
				string? folder = raw == null ? null : GuessLevelFolder(raw, count);
				List<TriggerVolume> volumes = new();
				for (int i = 0; raw != null && i < count; i++)
				{
					TriggerVolume? v = ReadVolume(raw, i * ElementSize, i, folder ?? "");
					if (v != null)
					{
						volumes.Add(v);
					}
				}
				levels.Add(new LevelVolumes { LevelId = id, TagData = data, LevelFolder = folder, Volumes = volumes });
			}
			return levels;
		}

		/// <summary>The script folder whose volume names match this level's volumes best.</summary>
		private static string? GuessLevelFolder(byte[] raw, int count)
		{
			Dictionary<string, int> votes = new();
			for (int i = 0; i < count; i++)
			{
				if (LabelsByHash.TryGetValue(BitConverter.ToUInt32(raw, i * ElementSize), out List<ScriptVolumeLabel>? labels))
				{
					foreach (string level in labels.Select(l => l.Level).Where(l => l != "*").Distinct())
					{
						votes[level] = votes.GetValueOrDefault(level) + 1;
					}
				}
			}
			return votes.Count == 0 ? null : votes.MaxBy(v => v.Value).Key;
		}

		private IEnumerable<(uint Id, long Data)> FindLevelTags(long header)
		{
			byte[]? h = header > 0 ? _memory.Read(header, 0x80) : null;
			if (h == null)
			{
				yield break;
			}
			int count = BitConverter.ToInt32(h, TagCountOffset);
			long data = BitConverter.ToInt64(h, TagDataOffset);
			if (count <= 0 || count > 0x100000)
			{
				yield break;
			}
			byte[]? table = _memory.Read(data, count * TagEntrySize);
			if (table == null)
			{
				yield break;
			}
			for (int i = 0; i < count; i++)
			{
				int e = i * TagEntrySize;
				long group = BitConverter.ToInt64(table, e + EntryGroupOffset);
				if (group == 0 || !IsLevelGroup(group))
				{
					continue;
				}
				long tagData = BitConverter.ToInt64(table, e + EntryDataOffset);
				if (tagData != 0)
				{
					yield return (BitConverter.ToUInt32(table, e + 4), tagData);
				}
			}
		}

		private bool IsLevelGroup(long group)
		{
			if (!_isLevelGroup.TryGetValue(group, out bool isLevel))
			{
				byte[]? b = _memory.Read(group + GroupTagOffset, 4);
				// The group tag is a little-endian int, so "levl" is stored as "lvel".
				isLevel = b != null && b[0] == 'l' && b[1] == 'v' && b[2] == 'e' && b[3] == 'l';
				_isLevelGroup[group] = isLevel;
			}
			return isLevel;
		}

		private TriggerVolume? ReadVolume(byte[] raw, int e, int index, string levelFolder)
		{
			uint nameId = BitConverter.ToUInt32(raw, e + FieldName);
			bool sector = BitConverter.ToInt16(raw, e + FieldType) == 1;
			byte behavior = raw[e + FieldBehavior];
			Vector3 angles = Vec(raw, e + FieldOrientation);
			Vector3 position = Vec(raw, e + FieldPosition);
			Vector3 extents = Vec(raw, e + FieldExtents);
			float zHeight = BitConverter.ToSingle(raw, e + FieldZHeight);
			float zSink = BitConverter.ToSingle(raw, e + FieldZSink);
			if (!Finite(position) || !Finite(extents) || !Finite(angles))
			{
				return null;
			}
			// A volume attached to an object (its object name is set) is placed relative to that object's
			// transform, which the overlay doesn't follow yet; drawn at its stored position it would be
			// in the wrong place, so leave it out.
			if (BitConverter.ToUInt32(raw, e + FieldObject) != 0)
			{
				return null;
			}

			Vector2[] footprint;
			float zMin, zMax;
			if (sector)
			{
				long pointsAddress = BitConverter.ToInt64(raw, e + FieldSectorPoints);
				int pointCount = BitConverter.ToInt32(raw, e + FieldSectorPoints + 16);
				byte[]? points = pointCount is > 2 and < 1024 ? _memory.Read(pointsAddress, pointCount * SectorPointSize) : null;
				if (points == null)
				{
					return null;
				}
				footprint = new Vector2[pointCount];
				for (int i = 0; i < pointCount; i++)
				{
					footprint[i] = new Vector2(BitConverter.ToSingle(points, i * SectorPointSize), BitConverter.ToSingle(points, (i * SectorPointSize) + 4));
				}
				// A sector is a prism: its points are relative to the position, z from -sink to +height.
				zMin = -zSink;
				zMax = zHeight;
			}
			else
			{
				// A box is centred on its position and extents are HALF its size along its own forward,
				// left and up axes: the engine's point test (image+0x5C3A7C on the speedrun build) accepts
				// -extents < local < extents.
				float hx = extents.X, hy = extents.Y;
				footprint = new[] { new Vector2(-hx, -hy), new Vector2(hx, -hy), new Vector2(hx, hy), new Vector2(-hx, hy) };
				zMin = -extents.Z;
				zMax = extents.Z;
			}

			// Orientation is yaw, pitch, roll in radians, z up. This matches the engine's matrix
			// (image+0x5C42E8): forward = (cos yaw cos pitch, sin yaw cos pitch, sin pitch), i.e.
			// Rz(yaw) * Ry(-pitch) * Rx(roll); left and up follow from roll.
			Matrix4x4 rotation = Matrix4x4.CreateRotationX(angles.Z) * Matrix4x4.CreateRotationY(-angles.Y) * Matrix4x4.CreateRotationZ(angles.X);
			Vector3 sum = Vector3.Zero;
			List<Vector3> corners = new();
			foreach (Vector2 p in footprint)
			{
				corners.Add(position + Vector3.Transform(new Vector3(p, zMin), rotation));
				corners.Add(position + Vector3.Transform(new Vector3(p, zMax), rotation));
			}
			foreach (Vector3 c in corners)
			{
				sum += c;
			}
			Vector3 center = sum / corners.Count;
			float radius = corners.Max(p => Vector3.Distance(p, center));

			ScriptVolumeLabel? label = FindLabel(nameId, levelFolder);
			string? zoneSet = null;
			if (behavior is 4 or 5)
			{
				uint zoneId = BitConverter.ToUInt32(raw, e + FieldZoneSet);
				zoneSet = ZoneSetsByHash.TryGetValue(zoneId, out string? z) ? z : zoneId != 0 && zoneId != uint.MaxValue ? $"0x{zoneId:X8}" : null;
			}

			return new TriggerVolume
			{
				Index = index,
				NameId = nameId,
				Name = label?.Name,
				IsSector = sector,
				Behavior = behavior,
				ZoneSetName = zoneSet,
				Category = Categorize(label, behavior),
				ScriptText = label == null ? null
					: !string.IsNullOrEmpty(label.Text) ? label.Text
					: label.Kind == VolumeKind.Named ? null // name recovered by hash cracking; nothing more to say
					: label.Kind.ToString().ToLowerInvariant(),
				Center = center,
				Radius = radius,
				Position = position,
				Rotation = rotation,
				Footprint = footprint,
				ZMin = zMin,
				ZMax = zMax,
			};
		}

		private static VolumeCategory Categorize(ScriptVolumeLabel? label, byte behavior)
		{
			if (label?.Kind == VolumeKind.Checkpoint)
			{
				return VolumeCategory.Checkpoint;
			}
			if (label?.Kind == VolumeKind.Teleport)
			{
				return VolumeCategory.Teleport;
			}
			if (label?.Kind == VolumeKind.Kill || behavior is 1 or 7)
			{
				return VolumeCategory.Kill;
			}
			if (behavior is 4 or 5)
			{
				return VolumeCategory.ZoneSet;
			}
			if (behavior == 6)
			{
				return VolumeCategory.Location;
			}
			// Volumes the scripts test are script triggers; ones whose name was only recovered by hash
			// cracking aren't used by any script, so they stay in Other.
			return label != null && label.Kind != VolumeKind.Named ? VolumeCategory.Script : VolumeCategory.Other;
		}

		private static ScriptVolumeLabel? FindLabel(uint nameId, string levelFolder)
		{
			if (!LabelsByHash.TryGetValue(nameId, out List<ScriptVolumeLabel>? labels))
			{
				return null;
			}
			return labels.FirstOrDefault(x => x.Level.Equals(levelFolder, StringComparison.OrdinalIgnoreCase))
				?? labels.FirstOrDefault(x => x.Level == "*")
				?? labels[0];
		}

		private static Dictionary<uint, List<ScriptVolumeLabel>> BuildLabels()
		{
			Dictionary<uint, List<ScriptVolumeLabel>> map = new();
			foreach (ScriptVolumeLabel label in ScriptVolumeLabels.All)
			{
				uint hash = Murmur3.Hash(label.Name);
				if (!map.TryGetValue(hash, out List<ScriptVolumeLabel>? list))
				{
					map[hash] = list = new List<ScriptVolumeLabel>();
				}
				list.Add(label);
			}
			return map;
		}

		private static Vector3 Vec(byte[] b, int offset) =>
			new(BitConverter.ToSingle(b, offset), BitConverter.ToSingle(b, offset + 4), BitConverter.ToSingle(b, offset + 8));

		private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && v.Length() < 1e6f;
	}
}
