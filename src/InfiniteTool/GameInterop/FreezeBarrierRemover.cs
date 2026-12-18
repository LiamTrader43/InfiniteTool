using Microsoft.Extensions.Logging;
using Superintendent.Core.Remote;
using System;
using System.Collections.Generic;

namespace InfiniteTool.GameInterop
{
    // The engine freezes any object whose position doesn't resolve to a leaf in a loaded structure BSP's location
    // tree ("freeze barriers"). This removes them with level data edits only, no code changes:
    //
    // The highest-index loaded BSP that isn't an HLOD BSP (the engine skips those for location) becomes a catch-all:
    // every "outside" child (0xFFFFFF) in its bsp3d node tree is pointed at the nearest leaf on the inside of that
    // node's plane, so any point outside the real BSPs resolves to it. Lower-index BSPs are still checked first, so
    // wherever the point really is inside one, that BSP wins and normal play is unaffected. Zones stream BSPs in and
    // out, so this is re-evaluated on every tick.
    //
    // The BSP's levl bounding box is deliberately left alone: location doesn't need it, and widening it made the
    // resource streamer halt (defaultVariantHandle.IsValid()) on Silent Auditorium.
    //
    // Memory is read and written from outside the process (not through the injected module) so a BSP unloading
    // under us can only make a read fail, never fault inside the game.
    internal sealed class FreezeBarrierRemover : IDisposable
    {
        // levl tag: "structure bsps" block (pointer +0, count +0x10), flags u16 at +0x40 of each entry.
        // Block offset and entry size are per build (speedrun 0x80C / 0xF0, current patch 0x7AC / 0xDC).
        private const int DefaultLevelBspBlock = 0x80C;
        private const int DefaultLevelBspEntrySize = 0xF0;
        private const int LevelBspFlags = 0x40;
        private const ushort HlodBspFlag = 0x40;

        // per-BSP runtime record: +0x08 sbsp tag data (0 = not loaded), +0x80 -> collision bsp blocks
        // (20 bytes each: pointer, definition, count at +0x10); block 0 is the bsp3d nodes
        private const int RecordTagData = 0x08;
        private const int RecordCollision = 0x80;
        private const int CollisionBlockCount = 0x10;

        // bsp3d node: plane u16, then two 24-bit children; 0x800000|n = leaf n, 0xFFFFFF = outside
        private const ulong OutsideChild = 0xFFFFFF;
        private const ulong LeafFlag = 0x800000;

        private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(250);

        private readonly ILogger logger;
        private readonly object sync = new();
        private PinvokeRemoteProcess? proc;
        private int procId;
        private DateTimeOffset lastTick = DateTimeOffset.MinValue;

        // the catch-all we currently maintain
        private Edit? current;

        // edits we couldn't check or undo because their BSP briefly read as unloaded (zone switches do this for a
        // tick or two). If the same tree comes back with our edit still in it, it's recognised instead of the edited
        // data being mistaken for the original.
        private readonly List<Edit> pending = new();

        public bool Enabled { get; private set; }

        private sealed record Edit(nint Level, int Bsp, nint TagData, nint Nodes, ulong[] Original, ulong[] Filled);

        private enum TreeState { Ours, Fresh, Gone }

        public FreezeBarrierRemover(ILogger logger)
        {
            this.logger = logger;
        }

        public static bool IsSupported(InfiniteOffsets offsets)
            => offsets.LevelTagHolder != 0 && offsets.BspRecordArray != 0 && offsets.BspRecordSize != 0;

        public void SetEnabled(bool enabled, int processId, InfiniteOffsets offsets)
        {
            lock (sync)
            {
                this.Enabled = enabled;
                this.lastTick = DateTimeOffset.MinValue;

                if (enabled)
                    TickCore(processId, offsets);
                else
                    ReleaseCore(processId, offsets);
            }
        }

        // called from the periodic loop; throttled
        public void Tick(int processId, InfiniteOffsets offsets)
        {
            lock (sync)
            {
                if (!this.Enabled || DateTimeOffset.UtcNow - lastTick < TickInterval)
                    return;

                lastTick = DateTimeOffset.UtcNow;
                TickCore(processId, offsets);
            }
        }

        // put everything back (tool closing, feature off)
        public void Release(int processId, InfiniteOffsets offsets)
        {
            lock (sync)
            {
                ReleaseCore(processId, offsets);
            }
        }

        private void TickCore(int processId, InfiniteOffsets offsets)
        {
            if (!IsSupported(offsets) || processId == 0)
                return;

            try
            {
                var p = GetProcess(processId);
                if (!TryReadLevel(p, offsets, out var level, out var table, out var count, out var records))
                    return;

                var target = FindCatchAll(p, offsets, table, count, records);

                if (current != null)
                {
                    switch (Check(p, offsets, records, level, current))
                    {
                        case TreeState.Ours when current.Bsp != target:
                            Restore(p, current, $"bsp {target} is now the catch-all");
                            current = null;
                            break;
                        case TreeState.Ours:
                            break; // still in place
                        case TreeState.Fresh:
                            this.logger.LogInformation("Freeze barriers: bsp {bsp} was reloaded", current.Bsp);
                            current = null;
                            break;
                        case TreeState.Gone:
                            pending.Add(current); // might just be a zone switch blip
                            current = null;
                            break;
                    }
                }

                // settle edits that came back (or turned out to be gone for good)
                for (var i = pending.Count - 1; i >= 0; i--)
                {
                    var edit = pending[i];
                    var state = Check(p, offsets, records, level, edit);

                    if (state == TreeState.Gone && edit.Level == level)
                        continue; // keep waiting

                    pending.RemoveAt(i);

                    if (state == TreeState.Ours)
                    {
                        if (edit.Bsp == target && current == null)
                            current = edit; // our edit survived the blip, keep it
                        else
                            Restore(p, edit, "came back after a zone switch");
                    }
                }

                if (current == null && target >= 0)
                    current = Apply(p, offsets, level, records, target);
            }
            catch (Exception e)
            {
                this.logger.LogError(e, "Freeze barrier maintenance failed");
            }
        }

        private void ReleaseCore(int processId, InfiniteOffsets offsets)
        {
            try
            {
                if (processId != 0 && IsSupported(offsets) && (current != null || pending.Count > 0))
                {
                    var p = GetProcess(processId);
                    if (TryReadLevel(p, offsets, out var level, out _, out _, out var records))
                    {
                        var edits = new List<Edit>(pending);
                        if (current != null)
                            edits.Add(current);

                        foreach (var edit in edits)
                        {
                            if (Check(p, offsets, records, level, edit) == TreeState.Ours)
                                Restore(p, edit, "released");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                this.logger.LogError(e, "Freeze barrier release failed");
            }

            current = null;
            pending.Clear();
        }

        private PinvokeRemoteProcess GetProcess(int processId)
        {
            if (proc == null || procId != processId)
            {
                proc?.Dispose();
                proc = new PinvokeRemoteProcess(processId);
                procId = processId;
                current = null; // anything we applied belonged to another process
                pending.Clear();
            }

            return proc;
        }

        private static T Read<T>(PinvokeRemoteProcess p, nint address) where T : unmanaged
        {
            p.ReadAt(address, out T value);
            return value;
        }

        private static bool TryReadLevel(PinvokeRemoteProcess p, InfiniteOffsets offsets, out nint level, out nint table, out int count, out nint records)
        {
            var baseOffset = p.GetBaseOffset();
            level = table = records = 0;
            count = 0;

            var holder = Read<nint>(p, baseOffset + offsets.LevelTagHolder);
            if (holder == 0) return false;

            level = Read<nint>(p, holder + 8);
            if (level == 0) return false;

            var block = offsets.LevelBspBlockOffset != 0 ? offsets.LevelBspBlockOffset : DefaultLevelBspBlock;
            table = Read<nint>(p, level + block);
            count = Read<int>(p, level + block + 0x10);
            records = Read<nint>(p, baseOffset + offsets.BspRecordArray);

            return table != 0 && records != 0 && count > 0 && count < 1024;
        }

        private static nint RecordAddress(InfiniteOffsets offsets, nint records, int bsp) => records + bsp * offsets.BspRecordSize;

        // highest-index loaded BSP that the engine uses for location
        private static int FindCatchAll(PinvokeRemoteProcess p, InfiniteOffsets offsets, nint table, int count, nint records)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                if (Read<nint>(p, RecordAddress(offsets, records, i) + RecordTagData) == 0)
                    continue;

                var entrySize = offsets.LevelBspEntrySize != 0 ? offsets.LevelBspEntrySize : DefaultLevelBspEntrySize;
                var flags = Read<ushort>(p, table + i * entrySize + LevelBspFlags);
                if ((flags & HlodBspFlag) != 0)
                    continue;

                return i;
            }

            return -1;
        }

        private static bool TryReadTree(PinvokeRemoteProcess p, InfiniteOffsets offsets, nint records, int bsp, out nint tagData, out nint nodes, out int nodeCount)
        {
            var record = RecordAddress(offsets, records, bsp);
            tagData = Read<nint>(p, record + RecordTagData);
            nodes = 0;
            nodeCount = 0;

            if (tagData == 0) return false;

            var collision = Read<nint>(p, record + RecordCollision);
            if (collision == 0) return false;

            nodes = Read<nint>(p, collision);
            nodeCount = Read<int>(p, collision + CollisionBlockCount);
            return nodes != 0 && nodeCount > 0 && nodeCount < 4_000_000;
        }

        // is this edit's tree loaded right now, and does it still hold our edit?
        private static TreeState Check(PinvokeRemoteProcess p, InfiniteOffsets offsets, nint records, nint level, Edit edit)
        {
            if (edit.Level != level)
                return TreeState.Gone;

            if (!TryReadTree(p, offsets, records, edit.Bsp, out var tagData, out var nodes, out var nodeCount))
                return TreeState.Gone;

            // different data in the slot: the old tree is gone (and must never be written to)
            if (tagData != edit.TagData || nodes != edit.Nodes || nodeCount != edit.Original.Length)
                return TreeState.Fresh;

            var live = new ulong[nodeCount];
            p.ReadSpanAt<ulong>(nodes, live);
            return live.AsSpan().SequenceEqual(edit.Filled) ? TreeState.Ours : TreeState.Fresh;
        }

        private Edit? Apply(PinvokeRemoteProcess p, InfiniteOffsets offsets, nint level, nint records, int bsp)
        {
            if (!TryReadTree(p, offsets, records, bsp, out var tagData, out var nodes, out var nodeCount))
                return null;

            var original = new ulong[nodeCount];
            p.ReadSpanAt<ulong>(nodes, original);
            var filled = Fill(original, out var changed);

            if (changed > 0)
                p.WriteSpanAt<ulong>(nodes, filled);

            this.logger.LogInformation("Freeze barriers: bsp {bsp} is the catch-all ({changed} outside children filled)", bsp, changed);
            return new Edit(level, bsp, tagData, nodes, original, filled);
        }

        // only called after Check() said the tree is still loaded with our edit in it
        private void Restore(PinvokeRemoteProcess p, Edit edit, string reason)
        {
            p.WriteSpanAt<ulong>(edit.Nodes, edit.Original);
            this.logger.LogInformation("Freeze barriers: bsp {bsp} restored ({reason})", edit.Bsp, reason);
        }

        // point every outside child at the first leaf found on the other side of the same node
        private static ulong[] Fill(ulong[] nodes, out int changed)
        {
            var result = (ulong[])nodes.Clone();
            changed = 0;

            for (var i = 0; i < nodes.Length; i++)
            {
                var v = nodes[i];
                var plane = v & 0xFFFF;
                var a = (v >> 16) & 0xFFFFFF;
                var b = (v >> 40) & 0xFFFFFF;

                if (a == OutsideChild && b != OutsideChild)
                    a = FirstLeaf(nodes, b) ?? OutsideChild;
                else if (b == OutsideChild && a != OutsideChild)
                    b = FirstLeaf(nodes, a) ?? OutsideChild;

                var nv = plane | (a << 16) | (b << 40);
                if (nv != v)
                {
                    result[i] = nv;
                    changed++;
                }
            }

            return result;
        }

        private static ulong? FirstLeaf(ulong[] nodes, ulong child, int depth = 0)
        {
            if (child == OutsideChild || depth > 64)
                return null;

            if ((child & LeafFlag) != 0)
                return child;

            if (child >= (ulong)nodes.Length)
                return null;

            var v = nodes[(int)child];
            return FirstLeaf(nodes, (v >> 16) & 0xFFFFFF, depth + 1) ?? FirstLeaf(nodes, (v >> 40) & 0xFFFFFF, depth + 1);
        }

        public void Dispose()
        {
            proc?.Dispose();
            proc = null;
        }
    }
}
