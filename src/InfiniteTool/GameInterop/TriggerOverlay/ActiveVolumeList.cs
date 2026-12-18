using System;
using System.Collections.Generic;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>
	/// The engine's runtime list of trigger volumes for the active level. Scripts name a volume by its
	/// position in this list (that is the value volume_test_players receives). Each entry packs a source
	/// in the top 13 bits and an element index in the low 19: source 0 is the active level's own
	/// "trigger volumes" block, other sources are kits/prefabs placed in it.
	///
	/// Found from the engine's point-in-volume test: [global] -> +0x8 is the active level's levl tag
	/// data, whose "block offsets" block (+0xB24 on the speedrun build) holds one runtime list per object
	/// type (0x18 bytes each); trigger volumes are type 0x21, with the entry array at +0x4 and the count
	/// at +0x14.
	/// </summary>
	public static class ActiveVolumeList
	{
		/// <summary>Build -> (image offset of the global holding the active level, levl "block offsets" block offset).</summary>
		private static readonly Dictionary<string, (long GlobalRva, int TypeListsBlock)> KnownGlobals = new()
		{
			["6.10021.16272.0"] = (0x47195C8, 0xB24), // March 2022 speedrun build
			["6.10026.18197.0"] = (0x445D5A8, 0xA94), // current patch: levl lost 0x90 bytes ahead of the block
		};

		private const int ActiveLevelOffset = 0x8;
		private const int TriggerVolumeType = 0x21;
		private const int TypeListSize = 0x18;
		private const int ListArrayOffset = 0x4;
		private const int ListCountOffset = 0x14;

		public sealed class Result
		{
			/// <summary>Tag data of the active level's levl tag.</summary>
			public long LevelData { get; init; }

			/// <summary>Element index in the active level's trigger volume block -> the index scripts use.</summary>
			public Dictionary<int, uint> ScriptIndexByElement { get; init; } = new();
		}

		public static bool IsKnown(string version) => KnownGlobals.ContainsKey(version);

		public static Result? Read(ProcessMemory memory, long moduleBase, string version)
		{
			if (!KnownGlobals.TryGetValue(version, out (long GlobalRva, int TypeListsBlock) known))
			{
				return null;
			}
			long global = memory.ReadInt64(moduleBase + known.GlobalRva);
			long level = global > 0x10000 ? memory.ReadInt64(global + ActiveLevelOffset) : 0;
			byte[]? block = level > 0x10000 ? memory.Read(level + known.TypeListsBlock, 20) : null;
			if (block == null || BitConverter.ToInt32(block, 16) <= TriggerVolumeType)
			{
				return null;
			}
			long typeList = BitConverter.ToInt64(block, 0) + (TriggerVolumeType * TypeListSize);
			byte[]? list = memory.Read(typeList, TypeListSize);
			if (list == null)
			{
				return null;
			}
			long array = BitConverter.ToInt64(list, ListArrayOffset);
			int count = BitConverter.ToInt32(list, ListCountOffset);
			byte[]? entries = count is > 0 and < 65536 ? memory.Read(array, count * 4) : null;
			if (entries == null)
			{
				return null;
			}
			Dictionary<int, uint> map = new();
			for (int i = 0; i < count; i++)
			{
				uint entry = BitConverter.ToUInt32(entries, i * 4);
				if (entry >> 19 == 0)
				{
					map.TryAdd((int) (entry & 0x7FFFF), (uint) i);
				}
			}
			return new Result { LevelData = level, ScriptIndexByElement = map };
		}
	}
}
