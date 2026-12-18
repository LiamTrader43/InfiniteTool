using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>
	/// One flat, convex piece of the edge of the space the loaded BSPs cover. Past it (along <see cref="Normal"/>)
	/// no loaded BSP's location tree has a leaf, so an object that crosses it freezes.
	/// </summary>
	public sealed class BspEdgeFace
	{
		public int Bsp { get; init; }

		/// <summary>Corners in order, in world space.</summary>
		public Vector3[] Points { get; init; } = Array.Empty<Vector3>();

		/// <summary>Points out of the covered space, toward where objects freeze.</summary>
		public Vector3 Normal { get; init; }

		/// <summary>
		/// Bit i (0..30) set: the side from corner i to corner i + 1 is a real edge, not a seam with a neighbouring
		/// piece on the same plane. Sides past 30 are always edges.
		/// </summary>
		public uint OutlineMask { get; init; } = AllSides;

		/// <summary>
		/// False for a BSP that isn't loaded right now: the face is part of its whole outline, drawn for reference,
		/// and doesn't stop anything freezing.
		/// </summary>
		public bool Loaded { get; init; } = true;

		public const uint AllSides = 0x7FFF_FFFF;
	}

	/// <summary>One BSP of the running level, for picking which ones to draw.</summary>
	public sealed class BspInfo
	{
		public int Index { get; init; }

		/// <summary>The sbsp tag's global id (0 if it couldn't be read): the same BSP in every session.</summary>
		public uint TagId { get; init; }

		public string Name { get; init; } = "";

		public bool Loaded { get; init; }

		/// <summary>Its shape is known: loaded now, or loaded at some point before and remembered.</summary>
		public bool Known { get; init; }
	}

	/// <summary>What <see cref="BspEdgeReader.Read"/> found: the level's BSPs and the faces to draw for each.</summary>
	public sealed class BspScene
	{
		private readonly Func<Vector3, int> _locate;

		internal BspScene(List<BspInfo> bsps, Dictionary<int, List<BspEdgeFace>> faces, string summary, Func<Vector3, int> locate)
		{
			Bsps = bsps;
			Faces = faces;
			Summary = summary;
			_locate = locate;
		}

		/// <summary>The level's BSPs that count for location (not HLOD), in index order.</summary>
		public IReadOnlyList<BspInfo> Bsps { get; }

		/// <summary>
		/// By BSP index. A loaded BSP: its freeze edges (the parts no other loaded BSP covers). A known BSP that
		/// isn't loaded: its whole outline, marked not loaded.
		/// </summary>
		public IReadOnlyDictionary<int, List<BspEdgeFace>> Faces { get; }

		public string Summary { get; }

		/// <summary>The lowest-index loaded BSP containing the point, or -1 if none does (an object there freezes).</summary>
		public int Locate(Vector3 point) => _locate(point);
	}

	/// <summary>
	/// Works out where the loaded structure BSPs stop, read-only. Each loaded BSP has a location tree (the tree
	/// the "No Freeze Barriers" hack edits): a point that ends in a leaf is inside that BSP, one that ends in
	/// "outside" isn't, and an object outside every loaded BSP freezes. The edge is every face between a leaf
	/// and outside, minus the parts another loaded BSP covers. Trees are remembered (on disk, by tag id) once a
	/// BSP has been loaded, so BSPs that aren't loaded right now can still be drawn.
	/// </summary>
	public sealed class BspEdgeReader
	{
		private readonly record struct Layout(long Records, int RecordSize, long LevelHolder, int BspBlock, int EntrySize);

		// Per build: the BSP record array, the active level holder, and the levl "structure bsps" block.
		private static readonly Dictionary<string, Layout> Known = new()
		{
			["6.10021.16272.0"] = new(0x4475778, 0x6A0, 0x47195C8, 0x80C, 0xF0),
			["6.10026.18197.0"] = new(0x41E9258, 0x6A0, 0x445D5A8, 0x7AC, 0xDC),
		};

		private const int RecordTagData = 0x08, RecordCollision = 0x80;
		private const int BlockSize = 20, BlockCountOffset = 0x10; // collision blocks: nodes, supernodes, planes, leaves
		// levl "structure bsps" entry: the sbsp tag reference first (global id at +0x08, group tag at +0x14), then
		// flags and the box.
		private const int EntryTagId = 0x08, EntryGroup = 0x14, EntryFlags = 0x40, EntryBox = 0x44;
		private const uint SbspGroup = 0x73627370; // 'sbsp'
		private const ushort HlodFlag = 0x40; // the engine doesn't use HLOD BSPs for location
		private const int Outside = 0xFFFFFF, LeafFlag = 0x800000;
		private const int MaxBsps = 1024, MaxNodes = 500_000, MaxPlanes = 500_000, MaxSupernodes = 100_000;

		// Node = u64: plane u16, child a u24, child b u24. Child b is the front (n.p - d >= 0) side, as in the
		// engine's own lookup.
		private const bool FrontIsB = true;

		// The lookup starts in the supernodes when there are any: 4-level axis-aligned splits that pick one of 16
		// children. Each is 0x80 bytes: split values f32[15] and children u32[16], then the split axes (2 bits
		// per split, 0 x, 1 y, 2 z). Splits are in heap order (split k leads to 2k + 1 below the value, 2k + 2 at
		// or above it). Child: 0xFFFFFFFF outside, bit 31 leaf, bit 30 node, otherwise another supernode.
		private const int SupernodeSize = 0x80, KdSplits = 15, SupernodeChildren = 0x3C, SupernodeAxes = 0x7C;
		private const int MaxSupernodeHops = 64, MaxKdNodes = 200_000, MaxWalkSteps = 1_000_000;

		private const double Margin = 2000;   // how far past a BSP's box its faces are followed
		private const double Push = 0.02;     // faces are tested this far out, so a face on a neighbour's plane counts as outside it
		private const double MinArea = 0.05;

		private readonly ProcessMemory _memory;
		private readonly long _moduleBase;
		private readonly Layout _layout;
		private readonly BspTreeStore _store;

		// Built trees with their own boundary faces, by tag id (or index when the tag id is unknown). Rebuilt when
		// the tree data changes; trees of other levels are dropped.
		private readonly Dictionary<string, Tree> _built = new();

		public BspEdgeReader(ProcessMemory memory, long moduleBase, string version)
		{
			_memory = memory;
			_moduleBase = moduleBase;
			_layout = Known[version];
			_store = new BspTreeStore(version);
		}

		public static bool Supports(string version) => Known.ContainsKey(version);

		/// <summary>Cheap check of which BSPs are loaded; <see cref="Read"/> only needs repeating when this changes.</summary>
		public string Probe()
		{
			StringBuilder key = new();
			foreach ((int index, long tagData, long collision) in LoadedRecords())
			{
				byte[]? blocks = _memory.Read(collision, BlockSize * 3);
				long nodes = blocks == null ? 0 : BitConverter.ToInt64(blocks, 0);
				int nodeCount = blocks == null ? 0 : BitConverter.ToInt32(blocks, BlockCountOffset);
				key.Append(index).Append(':').Append(tagData.ToString("X")).Append(':').Append(nodes.ToString("X")).Append(':').Append(nodeCount).Append(';');
			}
			return key.ToString();
		}

		/// <summary>The level's BSPs and the faces to draw for each, or null if the loaded BSPs changed while reading.</summary>
		public BspScene? Read()
		{
			string before = Probe();
			List<Entry> entries = LevelEntries();
			Dictionary<int, long> collisions = LoadedRecords().ToDictionary(r => r.Index, r => r.Collision);
			List<BspInfo> bsps = new();
			List<Tree> loaded = new(), remembered = new();
			HashSet<string> keys = new();
			int unreadable = 0;
			foreach (Entry entry in entries)
			{
				if (entry.IsHlod)
				{
					continue;
				}
				bool isLoaded = collisions.TryGetValue(entry.Index, out long collision);
				TreeData? data;
				if (isLoaded)
				{
					data = ReadTreeData(collision);
					if (data != null && entry.TagId != 0)
					{
						data = _store.Remember(entry.TagId, data);
					}
				}
				else
				{
					data = entry.TagId != 0 ? _store.Recall(entry.TagId) : null;
				}
				string key = entry.TagId != 0 ? entry.TagId.ToString("X8") : "#" + entry.Index;
				Tree? tree = data == null ? null : TreeFor(key, entry, data);
				if (tree != null)
				{
					keys.Add(key);
					(isLoaded ? loaded : remembered).Add(tree);
				}
				else if (isLoaded)
				{
					unreadable++;
				}
				bsps.Add(new BspInfo
				{
					Index = entry.Index,
					TagId = entry.TagId,
					Name = BspNames.Get(entry.TagId) ?? $"BSP {entry.Index}",
					Loaded = isLoaded && tree != null,
					Known = tree != null,
				});
			}
			if (Probe() != before)
			{
				return null;
			}
			foreach (string stale in _built.Keys.Where(k => !keys.Contains(k)).ToList())
			{
				_built.Remove(stale);
			}

			// Loaded BSPs: the parts of their faces no other loaded BSP covers, which is where objects freeze.
			Dictionary<int, List<BspEdgeFace>> faces = new();
			List<(Face Face, int Bsp)> edges = Uncovered(loaded, tree => tree.Faces);
			uint[] masks = OutlineMasks(edges);
			for (int i = 0; i < edges.Count; i++)
			{
				if (!faces.TryGetValue(edges[i].Bsp, out List<BspEdgeFace>? list))
				{
					faces[edges[i].Bsp] = list = new();
				}
				list.Add(ToFace(edges[i], masks[i], true));
			}
			// BSPs that aren't loaded: their whole outline, for reference.
			foreach (Tree tree in remembered)
			{
				List<(Face Face, int Bsp)> outline = tree.Faces.Select(f => (f, tree.Index)).ToList();
				uint[] outlineMasks = OutlineMasks(outline);
				faces[tree.Index] = outline.Select((piece, i) => ToFace(piece, outlineMasks[i], false)).ToList();
			}

			string summary = $"{loaded.Count} BSPs loaded, {edges.Count} edge faces"
				+ (remembered.Count > 0 ? $", {remembered.Count} more remembered" : "")
				+ (unreadable > 0 ? $" ({unreadable} unreadable)" : "");
			Tree[] locateIn = loaded.ToArray();
			return new BspScene(bsps, faces, summary, point => Locate(locateIn, point));
		}

		private static BspEdgeFace ToFace((Face Face, int Bsp) piece, uint mask, bool loaded) => new()
		{
			Bsp = piece.Bsp,
			Points = piece.Face.Points.Select(p => p.ToVector3()).ToArray(),
			Normal = piece.Face.Outward.ToVector3(),
			OutlineMask = mask,
			Loaded = loaded,
		};

		/// <summary>The tree for this data, built (with its boundary faces) only when it's new or changed.</summary>
		private Tree? TreeFor(string key, Entry entry, TreeData data)
		{
			if (_built.TryGetValue(key, out Tree? tree) && tree.Data == data && tree.Index == entry.Index && tree.Box.SequenceEqual(entry.Box))
			{
				return tree;
			}
			tree = BuildTree(entry, data);
			if (tree == null)
			{
				_built.Remove(key);
				return null;
			}
			tree.Faces = Boundary(tree);
			_built[key] = tree;
			return tree;
		}

		/// <summary>The lowest-index tree with a leaf at the point (as the engine looks it up), or -1.</summary>
		private static int Locate(Tree[] trees, Vector3 point)
		{
			D3 p = new(point.X, point.Y, point.Z);
			foreach (Tree tree in trees)
			{
				int child = tree.Root;
				for (int step = 0; step < 4096 && child != Outside; step++)
				{
					if ((child & LeafFlag) != 0)
					{
						return tree.Index;
					}
					int plane = tree.Plane[child];
					child = tree.Planes[plane].Dot(p) - tree.PlaneD[plane] >= 0 ? tree.Front[child] : tree.Back[child];
				}
			}
			return -1;
		}

		/// <summary>Each tree's boundary faces minus the parts another loaded BSP covers.</summary>
		private static List<(Face Face, int Bsp)> Uncovered(List<Tree> trees, Func<Tree, List<Face>> facesOf)
		{
			List<(Face Face, int Bsp)> pieces = new();
			foreach (Tree tree in trees)
			{
				foreach (Face face in facesOf(tree))
				{
					List<List<D3>> remaining = new() { face.Points };
					(D3 faceMin, D3 faceMax) = Bounds(face.Points, 2 * Push);
					foreach (Tree other in trees)
					{
						if (other == tree || remaining.Count == 0)
						{
							continue;
						}
						if (faceMax.X < other.InsideMin.X || faceMax.Y < other.InsideMin.Y || faceMax.Z < other.InsideMin.Z
							|| faceMin.X > other.InsideMax.X || faceMin.Y > other.InsideMax.Y || faceMin.Z > other.InsideMax.Z)
						{
							continue; // nowhere near anything the other BSP covers
						}
						// Tested just outside the face, so parts another BSP covers drop out. Against a lower BSP
						// it's also tested just inside: where both BSPs stop on the same plane, the lower one keeps
						// that part, so it's drawn once.
						List<List<D3>> next = new();
						foreach (List<D3> piece in remaining)
						{
							FilterOutside(other, piece, face.Outward, other.Root, 0, next);
						}
						if (other.Index < tree.Index)
						{
							List<List<D3>> outsideBoth = new();
							foreach (List<D3> piece in next)
							{
								FilterOutside(other, piece, face.Outward * -1, other.Root, 0, outsideBoth);
							}
							next = outsideBoth;
						}
						remaining = next;
					}
					foreach (List<D3> piece in remaining)
					{
						if (Area(piece) >= MinArea)
						{
							pieces.Add((new Face(piece, face.Outward, face.PlaneD), tree.Index));
						}
					}
				}
			}
			return pieces;
		}

		private IEnumerable<(int Index, long TagData, long Collision)> LoadedRecords()
		{
			long level = _memory.ReadInt64(_memory.ReadInt64(_moduleBase + _layout.LevelHolder) + 8);
			byte[]? block = level == 0 ? null : _memory.Read(level + _layout.BspBlock, 0x14);
			if (block == null)
			{
				yield break;
			}
			int count = BitConverter.ToInt32(block, 0x10);
			long records = _memory.ReadInt64(_moduleBase + _layout.Records);
			if (count <= 0 || count > MaxBsps || records == 0)
			{
				yield break;
			}
			for (int i = 0; i < count; i++)
			{
				long record = records + ((long) i * _layout.RecordSize);
				long tagData = _memory.ReadInt64(record + RecordTagData);
				long collision = tagData == 0 ? 0 : _memory.ReadInt64(record + RecordCollision);
				if (tagData != 0 && collision != 0)
				{
					yield return (i, tagData, collision);
				}
			}
		}

		/// <summary>One entry of the levl "structure bsps" block: every BSP of the level, loaded or not.</summary>
		private readonly record struct Entry(int Index, uint TagId, bool IsHlod, float[] Box);

		private List<Entry> LevelEntries()
		{
			List<Entry> entries = new();
			long level = _memory.ReadInt64(_memory.ReadInt64(_moduleBase + _layout.LevelHolder) + 8);
			byte[]? block = level == 0 ? null : _memory.Read(level + _layout.BspBlock, 0x14);
			int count = block == null ? 0 : BitConverter.ToInt32(block, 0x10);
			if (block == null || count <= 0 || count > MaxBsps)
			{
				return entries;
			}
			byte[]? table = _memory.Read(BitConverter.ToInt64(block, 0), count * _layout.EntrySize);
			if (table == null)
			{
				return entries;
			}
			for (int i = 0; i < count; i++)
			{
				int at = i * _layout.EntrySize;
				uint tagId = BitConverter.ToUInt32(table, at + EntryGroup) == SbspGroup ? BitConverter.ToUInt32(table, at + EntryTagId) : 0;
				float[] box = new float[6];
				for (int j = 0; j < 6; j++)
				{
					box[j] = BitConverter.ToSingle(table, at + EntryBox + (j * 4));
				}
				entries.Add(new Entry(i, tagId == uint.MaxValue ? 0 : tagId, (BitConverter.ToUInt16(table, at + EntryFlags) & HlodFlag) != 0, box));
			}
			return entries;
		}

		/// <summary>A loaded BSP's location tree as raw bytes: nodes, supernodes and planes.</summary>
		private TreeData? ReadTreeData(long collision)
		{
			byte[]? blocks = _memory.Read(collision, BlockSize * 3);
			if (blocks == null)
			{
				return null;
			}
			long nodesAddress = BitConverter.ToInt64(blocks, 0);
			int nodeCount = BitConverter.ToInt32(blocks, BlockCountOffset);
			long supernodesAddress = BitConverter.ToInt64(blocks, BlockSize);
			int supernodeCount = BitConverter.ToInt32(blocks, BlockSize + BlockCountOffset);
			long planesAddress = BitConverter.ToInt64(blocks, (BlockSize * 2));
			int planeCount = BitConverter.ToInt32(blocks, (BlockSize * 2) + BlockCountOffset);
			if (nodeCount <= 0 || nodeCount > MaxNodes || planeCount <= 0 || planeCount > MaxPlanes
				|| supernodeCount < 0 || supernodeCount > MaxSupernodes)
			{
				return null;
			}
			byte[]? nodeBytes = _memory.Read(nodesAddress, nodeCount * 8);
			byte[]? planeBytes = _memory.Read(planesAddress, planeCount * 16);
			byte[]? supernodeBytes = supernodeCount == 0 ? Array.Empty<byte>() : _memory.Read(supernodesAddress, supernodeCount * SupernodeSize);
			return nodeBytes == null || planeBytes == null || supernodeBytes == null ? null : new TreeData(nodeBytes, supernodeBytes, planeBytes);
		}

		/// <summary>Turns raw tree data into a tree, or null if it doesn't hold together.</summary>
		private static Tree? BuildTree(Entry entry, TreeData data)
		{
			byte[] nodeBytes = data.Nodes, supernodeBytes = data.Supernodes, planeBytes = data.Planes;
			int nodeCount = nodeBytes.Length / 8, supernodeCount = supernodeBytes.Length / SupernodeSize, planeCount = planeBytes.Length / 16;
			if (nodeBytes.Length % 8 != 0 || supernodeBytes.Length % SupernodeSize != 0 || planeBytes.Length % 16 != 0 || nodeCount <= 0 || nodeCount > MaxNodes || planeCount <= 0 || planeCount > MaxPlanes || supernodeCount > MaxSupernodes
				|| entry.Box.Any(v => !float.IsFinite(v)))
			{
				return null;
			}
			Tree tree = new()
			{
				Index = entry.Index,
				Data = data,
				Box = entry.Box,
				Plane = new int[nodeCount],
				Front = new int[nodeCount],
				Back = new int[nodeCount],
				Planes = new D3[planeCount],
				PlaneD = new double[planeCount],
			};
			for (int i = 0; i < planeCount; i++)
			{
				D3 n = new(BitConverter.ToSingle(planeBytes, i * 16), BitConverter.ToSingle(planeBytes, (i * 16) + 4), BitConverter.ToSingle(planeBytes, (i * 16) + 8));
				double length = n.Length;
				double d = BitConverter.ToSingle(planeBytes, (i * 16) + 12);
				if (!(length > 0.5 && length < 1.5) || !double.IsFinite(d))
				{
					return null;
				}
				tree.Planes[i] = n * (1 / length);
				tree.PlaneD[i] = d / length;
			}
			for (int i = 0; i < nodeCount; i++)
			{
				ulong v = BitConverter.ToUInt64(nodeBytes, i * 8);
				int plane = (int) (v & 0xFFFF), a = (int) ((v >> 16) & 0xFFFFFF), b = (int) ((v >> 40) & 0xFFFFFF);
				if (plane >= planeCount || !ValidChild(a, nodeCount) || !ValidChild(b, nodeCount))
				{
					return null;
				}
				tree.Plane[i] = plane;
				tree.Front[i] = FrontIsB ? b : a;
				tree.Back[i] = FrontIsB ? a : b;
			}
			if (supernodeCount > 0 && !AddSupernodes(tree, supernodeBytes, supernodeCount))
			{
				return null;
			}
			return tree;
		}

		private static bool ValidChild(int child, int nodeCount) => child == Outside || (child & LeafFlag) != 0 || child < nodeCount;

		/// <summary>
		/// Adds the supernodes as ordinary nodes after the real ones (their splits as planes after the real planes)
		/// and makes the first one the root. They're followed from the root, keeping the range each cell covers on
		/// each axis, and a split that doesn't cut the cell is skipped: a supernode that uses fewer than 4 levels
		/// repeats its splits, and the child slots behind them can't be reached and hold 0, which would otherwise
		/// lead back to the root.
		/// </summary>
		private static bool AddSupernodes(Tree tree, byte[] supernodes, int supernodeCount)
		{
			int nodeCount = tree.Plane.Length;
			List<int> plane = new(tree.Plane), front = new(tree.Front), back = new(tree.Back);
			List<D3> planes = new(tree.Planes);
			List<double> planeD = new(tree.PlaneD);
			double[] low = { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
			double[] high = { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };

			// Slot 0..14 is a split, 15..30 a child; a cell is low <= p < high on each axis.
			int? Slot(int s, int slot, int hops)
			{
				int at = s * SupernodeSize;
				if (slot >= KdSplits)
				{
					uint child = BitConverter.ToUInt32(supernodes, at + SupernodeChildren + ((slot - KdSplits) * 4));
					if (child == uint.MaxValue)
					{
						return Outside;
					}
					if ((child & 0x8000_0000) != 0)
					{
						return LeafFlag | (int) (child & 0x7F_FFFF);
					}
					if ((child & 0x4000_0000) != 0)
					{
						uint node = child & 0x3FFF_FFFF;
						return node < nodeCount ? (int) node : null;
					}
					return child < supernodeCount && hops < MaxSupernodeHops ? Slot((int) child, 0, hops + 1) : null;
				}
				int axis = (int) ((BitConverter.ToUInt32(supernodes, at + SupernodeAxes) >> (2 * slot)) & 3);
				float value = BitConverter.ToSingle(supernodes, at + (slot * 4));
				if (axis > 2 || !float.IsFinite(value))
				{
					return null;
				}
				if (value <= low[axis])
				{
					return Slot(s, (2 * slot) + 2, hops); // the whole cell is at or above the split
				}
				if (value >= high[axis])
				{
					return Slot(s, (2 * slot) + 1, hops); // the whole cell is below it
				}
				if (plane.Count - nodeCount >= MaxKdNodes)
				{
					return null;
				}
				int index = plane.Count;
				plane.Add(planes.Count);
				front.Add(Outside);
				back.Add(Outside);
				planes.Add(axis == 0 ? new D3(1, 0, 0) : axis == 1 ? new D3(0, 1, 0) : new D3(0, 0, 1));
				planeD.Add(value);

				double bound = high[axis];
				high[axis] = value;
				int? below = Slot(s, (2 * slot) + 1, hops);
				high[axis] = bound;
				bound = low[axis];
				low[axis] = value;
				int? above = Slot(s, (2 * slot) + 2, hops);
				low[axis] = bound;
				if (below == null || above == null)
				{
					return null;
				}
				front[index] = above.Value;
				back[index] = below.Value;
				return index;
			}

			int? root = Slot(0, 0, 0);
			if (root == null)
			{
				return false;
			}
			tree.Root = root.Value;
			tree.Plane = plane.ToArray();
			tree.Front = front.ToArray();
			tree.Back = back.ToArray();
			tree.Planes = planes.ToArray();
			tree.PlaneD = planeD.ToArray();
			return true;
		}

		/// <summary>Every face between one of the tree's leaves and outside it, cut to the box around the BSP.</summary>
		private static List<Face> Boundary(Tree tree)
		{
			float[] box = tree.Box;
			D3 centre = new((box[0] + box[1]) / 2, (box[2] + box[3]) / 2, (box[4] + box[5]) / 2);
			double half = (Math.Max(box[1] - box[0], Math.Max(box[3] - box[2], box[5] - box[4])) / 2) + Margin;
			HalfSpace[] bounds =
			{
				new(new D3(1, 0, 0), centre.X - half, 1, -1), new(new D3(1, 0, 0), centre.X + half, -1, -1),
				new(new D3(0, 1, 0), centre.Y - half, 1, -1), new(new D3(0, 1, 0), centre.Y + half, -1, -1),
				new(new D3(0, 0, 1), centre.Z - half, 1, -1), new(new D3(0, 0, 1), centre.Z + half, -1, -1),
			};
			List<Face> faces = new();
			List<HalfSpace> path = new();
			Walk(tree, tree.Root, path, bounds, centre, half, faces, 0);
			return faces;
		}

		private static void Walk(Tree tree, int child, List<HalfSpace> path, HalfSpace[] bounds, D3 centre, double half, List<Face> faces, int depth)
		{
			if (child == Outside || depth > 256 || ++tree.WalkSteps > MaxWalkSteps)
			{
				return;
			}
			if ((child & LeafFlag) != 0)
			{
				LeafFaces(tree, path, bounds, centre, half, faces);
				return;
			}
			int plane = tree.Plane[child];
			path.Add(new HalfSpace(tree.Planes[plane], tree.PlaneD[plane], 1, plane));
			Walk(tree, tree.Front[child], path, bounds, centre, half, faces, depth + 1);
			path[path.Count - 1] = new HalfSpace(tree.Planes[plane], tree.PlaneD[plane], -1, plane);
			Walk(tree, tree.Back[child], path, bounds, centre, half, faces, depth + 1);
			path.RemoveAt(path.Count - 1);
		}

		private static void LeafFaces(Tree tree, List<HalfSpace> path, HalfSpace[] bounds, D3 centre, double half, List<Face> faces)
		{
			List<HalfSpace> all = new(path);
			all.AddRange(bounds);
			for (int i = 0; i < path.Count; i++)
			{
				for (int j = 0; j < i; j++)
				{
					if (path[i].Plane == path[j].Plane && path[i].Keep != path[j].Keep)
					{
						return; // a flat cell with no inside
					}
				}
			}
			// Every side of the leaf's cell, the box sides too: they all count toward the tree's inside bounds,
			// and the sides on the tree's own planes are checked for outside beyond them.
			for (int i = 0; i < all.Count; i++)
			{
				HalfSpace h = all[i];
				bool repeat = false;
				for (int j = 0; j < i && h.Plane >= 0; j++)
				{
					repeat |= all[j].Plane == h.Plane;
				}
				if (repeat)
				{
					continue;
				}
				List<D3> polygon = Quad(h.Normal, h.D, centre, half * 4);
				for (int j = 0; j < all.Count && polygon.Count >= 3; j++)
				{
					if (j != i && (h.Plane < 0 || all[j].Plane != h.Plane))
					{
						polygon = Clip(polygon, all[j].Normal, all[j].D, all[j].Keep);
					}
				}
				if (polygon.Count < 3 || Area(polygon) < MinArea)
				{
					continue;
				}
				foreach (D3 p in polygon)
				{
					tree.InsideMin = new D3(Math.Min(tree.InsideMin.X, p.X), Math.Min(tree.InsideMin.Y, p.Y), Math.Min(tree.InsideMin.Z, p.Z));
					tree.InsideMax = new D3(Math.Max(tree.InsideMax.X, p.X), Math.Max(tree.InsideMax.Y, p.Y), Math.Max(tree.InsideMax.Z, p.Z));
				}
				if (h.Plane < 0)
				{
					continue; // a side of the box, not an edge of the BSP
				}
				D3 outward = h.Normal * -h.Keep;
				List<List<D3>> outside = new();
				FilterOutside(tree, polygon, outward, tree.Root, 0, outside);
				foreach (List<D3> piece in outside)
				{
					if (Area(piece) >= MinArea)
					{
						faces.Add(new Face(piece, outward, h.D * -h.Keep));
					}
				}
			}
		}

		/// <summary>Adds to <paramref name="result"/> the parts of <paramref name="polygon"/>, pushed a little along <paramref name="outward"/>, that land outside the tree.</summary>
		private static void FilterOutside(Tree tree, List<D3> polygon, D3 outward, int child, int depth, List<List<D3>> result)
		{
			if (child == Outside)
			{
				result.Add(polygon);
				return;
			}
			if ((child & LeafFlag) != 0 || depth > 256)
			{
				return;
			}
			int plane = tree.Plane[child];
			D3 n = tree.Planes[plane];
			double d = tree.PlaneD[plane] - (Push * n.Dot(outward));
			bool anyFront = false, anyBack = false;
			foreach (D3 p in polygon)
			{
				double s = n.Dot(p) - d;
				anyFront |= s > 1e-6;
				anyBack |= s < -1e-6;
			}
			if (!anyBack)
			{
				FilterOutside(tree, polygon, outward, tree.Front[child], depth + 1, result);
			}
			else if (!anyFront)
			{
				FilterOutside(tree, polygon, outward, tree.Back[child], depth + 1, result);
			}
			else
			{
				List<D3> front = Clip(polygon, n, d, 1), back = Clip(polygon, n, d, -1);
				if (front.Count >= 3)
				{
					FilterOutside(tree, front, outward, tree.Front[child], depth + 1, result);
				}
				if (back.Count >= 3)
				{
					FilterOutside(tree, back, outward, tree.Back[child], depth + 1, result);
				}
			}
		}

		/// <summary>
		/// Which sides of each piece are real edges (see <see cref="BspEdgeFace.OutlineMask"/>): a side shared
		/// with another piece on the same plane is a seam. Pieces are grouped by plane first, so only pieces that
		/// can share a side are compared.
		/// </summary>
		private static uint[] OutlineMasks(List<(Face Face, int Bsp)> pieces)
		{
			// Same plane: outward normals within ~0.8 degrees and plane distances within 0.01. Keys are coarse
			// and neighbouring distance keys are searched too, so near-equal planes still meet.
			static (int, int, int, long) Key(Face f, long distanceKey) => ((int) Math.Round(f.Outward.X * 100), (int) Math.Round(f.Outward.Y * 100), (int) Math.Round(f.Outward.Z * 100), distanceKey);
			Dictionary<(int, int, int, long), List<int>> groups = new();
			for (int i = 0; i < pieces.Count; i++)
			{
				var key = Key(pieces[i].Face, (long) Math.Floor(pieces[i].Face.PlaneD * 20));
				if (!groups.TryGetValue(key, out List<int>? group))
				{
					groups[key] = group = new();
				}
				group.Add(i);
			}
			uint[] masks = new uint[pieces.Count];
			for (int i = 0; i < pieces.Count; i++)
			{
				long distanceKey = (long) Math.Floor(pieces[i].Face.PlaneD * 20);
				List<int> nearby = new();
				for (long k = distanceKey - 1; k <= distanceKey + 1; k++)
				{
					if (groups.TryGetValue(Key(pieces[i].Face, k), out List<int>? group))
					{
						nearby.AddRange(group);
					}
				}
				masks[i] = OutlineMask(pieces, i, nearby);
			}
			return masks;
		}

		private static uint OutlineMask(List<(Face Face, int Bsp)> pieces, int index, List<int> nearby)
		{
			Face face = pieces[index].Face;
			List<D3> points = face.Points;
			if (points.Count > 31)
			{
				return BspEdgeFace.AllSides;
			}
			D3 centroid = Centroid(points);
			uint mask = 0;
			for (int e = 0; e < points.Count; e++)
			{
				D3 a = points[e], b = points[(e + 1) % points.Count];
				D3 mid = (a + b) * 0.5;
				D3 across = face.Outward.Cross(b - a);
				if (across.Length < 1e-9)
				{
					continue;
				}
				across = across * (1 / across.Length);
				if (across.Dot(centroid - mid) > 0)
				{
					across = across * -1;
				}
				D3 probe = mid + (across * 0.05);
				bool seam = false;
				foreach (int k in nearby)
				{
					Face other = pieces[k].Face;
					seam = k != index && other.Outward.Dot(face.Outward) > 0.9999 && Math.Abs(other.PlaneD - face.PlaneD) < 0.01
						&& Contains(other.Points, other.Outward, probe);
					if (seam)
					{
						break;
					}
				}
				if (!seam)
				{
					mask |= 1u << e;
				}
			}
			return mask;
		}

		private static bool Contains(List<D3> polygon, D3 normal, D3 point)
		{
			bool? sign = null;
			for (int i = 0; i < polygon.Count; i++)
			{
				D3 a = polygon[i], b = polygon[(i + 1) % polygon.Count];
				double s = normal.Dot((b - a).Cross(point - a));
				if (Math.Abs(s) < 1e-9)
				{
					continue;
				}
				if (sign == null)
				{
					sign = s > 0;
				}
				else if (sign != (s > 0))
				{
					return false;
				}
			}
			return true;
		}

		private static List<D3> Quad(D3 normal, double d, D3 centre, double size)
		{
			D3 origin = centre - (normal * (normal.Dot(centre) - d));
			D3 u = normal.Cross(Math.Abs(normal.Z) < 0.9 ? new D3(0, 0, 1) : new D3(1, 0, 0));
			u = u * (1 / u.Length);
			D3 v = normal.Cross(u);
			return new List<D3>
			{
				origin - (u * size) - (v * size), origin + (u * size) - (v * size), origin + (u * size) + (v * size), origin - (u * size) + (v * size),
			};
		}

		/// <summary>The part of the polygon on one side of the plane: <paramref name="keep"/> 1 keeps n.p - d >= 0, -1 keeps n.p - d &lt;= 0.</summary>
		private static List<D3> Clip(List<D3> polygon, D3 n, double d, int keep)
		{
			List<D3> result = new(polygon.Count + 2);
			for (int i = 0; i < polygon.Count; i++)
			{
				D3 a = polygon[i], b = polygon[(i + 1) % polygon.Count];
				double sa = (n.Dot(a) - d) * keep, sb = (n.Dot(b) - d) * keep;
				if (sa >= 0)
				{
					result.Add(a);
				}
				if ((sa >= 0) != (sb >= 0))
				{
					result.Add(a + ((b - a) * (sa / (sa - sb))));
				}
			}
			return result;
		}

		private static double Area(List<D3> polygon)
		{
			D3 sum = new(0, 0, 0);
			for (int i = 1; i < polygon.Count - 1; i++)
			{
				sum = sum + (polygon[i] - polygon[0]).Cross(polygon[i + 1] - polygon[0]);
			}
			return sum.Length / 2;
		}

		private static D3 Centroid(List<D3> polygon)
		{
			D3 sum = new(0, 0, 0);
			foreach (D3 p in polygon)
			{
				sum = sum + p;
			}
			return sum * (1.0 / polygon.Count);
		}

		private sealed class Tree
		{
			public int Index;
			public TreeData? Data; // what it was built from
			public int Root; // where lookups start: the first supernode if there are any, else node 0
			public int WalkSteps; // guards against a tree that would take too long to walk
			public float[] Box = new float[6]; // x min, x max, y min, y max, z min, z max
			public int[] Plane = Array.Empty<int>();
			public int[] Front = Array.Empty<int>();
			public int[] Back = Array.Empty<int>();
			public D3[] Planes = Array.Empty<D3>();
			public double[] PlaneD = Array.Empty<double>();

			// Its own boundary faces (before other BSPs are taken out), and the box around everything its
			// leaves cover (worked out with them).
			public List<Face> Faces = new();
			public D3 InsideMin = new(double.MaxValue, double.MaxValue, double.MaxValue);
			public D3 InsideMax = new(double.MinValue, double.MinValue, double.MinValue);
		}

		private static (D3 Min, D3 Max) Bounds(List<D3> points, double margin)
		{
			D3 min = new(double.MaxValue, double.MaxValue, double.MaxValue), max = new(double.MinValue, double.MinValue, double.MinValue);
			foreach (D3 p in points)
			{
				min = new D3(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
				max = new D3(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
			}
			return (new D3(min.X - margin, min.Y - margin, min.Z - margin), new D3(max.X + margin, max.Y + margin, max.Z + margin));
		}

		/// <summary>n.p - d >= 0 when Keep is 1, &lt;= 0 when Keep is -1. Plane is the tree's plane index, or -1 for the bounding box.</summary>
		private readonly record struct HalfSpace(D3 Normal, double D, int Keep, int Plane);

		/// <summary>A boundary polygon; Outward.p = PlaneD on its plane.</summary>
		private sealed record Face(List<D3> Points, D3 Outward, double PlaneD);

		private readonly record struct D3(double X, double Y, double Z)
		{
			public static D3 operator +(D3 a, D3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
			public static D3 operator -(D3 a, D3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
			public static D3 operator *(D3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
			public double Dot(D3 b) => (X * b.X) + (Y * b.Y) + (Z * b.Z);
			public D3 Cross(D3 b) => new((Y * b.Z) - (Z * b.Y), (Z * b.X) - (X * b.Z), (X * b.Y) - (Y * b.X));
			public double Length => Math.Sqrt(Dot(this));
			public Vector3 ToVector3() => new((float) X, (float) Y, (float) Z);
		}
	}
}
