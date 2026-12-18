using Microsoft.Extensions.Logging;
using Superintendent.Core.Remote;
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteTool.GameInterop
{
    /// <summary>
    /// A custom Acrophobia skull (Halo's "boots off the ground" flight), modelled on the engine implementations
    /// ported to Halo 2 in harctheshark/halo2-acrophobia. While in the air, pressing jump again and holding it
    /// flies you along your aim; crouching in the air holds you in place.
    ///
    /// Runs in the tool with plain memory reads and writes: once per game tick it reads the player's velocity from
    /// their Havok motion, works out the new one and writes it back there. The edit lands between ticks, before the
    /// next tick's gravity, which is where the original skull applies it. (Calling the engine's own velocity setter
    /// from outside the game thread can deadlock the game: it locks the object and then the physics world.)
    /// </summary>
    public sealed class Acrophobia : IDisposable
    {
        // Per second (port unchanged between tick rates).
        private const float Thrust = 9.0f, ThrustFalloff = 18.0f, SpeedScale = 0.0625f; // thrust reaches 0 at 16 units/s
        // Per tick, from the 60-tick implementation (Infinite runs at 60).
        private const float Steer = 0.2f, CrouchDamping = -0.2f;
        private const float TickSeconds = 1f / 60f;
        private const int GameTicksOffset = 0x40; // current tick in the game time globals
        // The game's gravity in units/s^2, from a normal jump (1.27 units up, 1.39 s in the air: 8h/T^2).
        private const float Gravity = 5.25f;
        // Ticks on the ground in a row before a flight counts as landed.
        private const int LandingTicks = 3;

        // Physics model table: [holder] + (handle & 1) * 8 + 8 -> table; entries at [table + 0x78], 0x108 each,
        // indexed by (handle >> 1) & 0x7FFF. A model lists its bodies at [+0x58]..[+0x60], 0x50 each: body id at
        // +0x48, world index at +0x4E.
        private const int ModelEntries = 0x78, ModelSize = 0x108, ModelBodiesBegin = 0x58, BodyRefId = 0x48, BodyRefWorld = 0x4E;
        // Havok (hknp) world: bodies at [world + 0x38], 0xB0 each, motion id at +0x40; motions at [world + 0x178],
        // 0x80 each, linear velocity at +0x40 (x, y, z; w is a speed cap, left alone).
        private const int WorldBodies = 0x38, BodySize = 0xB0, BodyMotionId = 0x40, WorldMotions = 0x178, MotionSize = 0x80, MotionLinearVelocity = 0x40;
        // A body's position (its transform's translation) is at +0x30; it matches the object's position, which is
        // how the chain is checked to really lead to the player.
        private const int BodyPosition = 0x30;
        private const float BodyMatchDistance = 3f;
        // Longest gap (ticks) a flight carries on through when a BSP load resets the body's velocity.
        private const int ResumeTicks = 30;
        // Infinite's own in-air movement takes this fraction of the speed off every tick, which the reference skulls
        // don't fight. Measured: flight topped out at 14.5 units/s, where the thrust per tick (9(1-s)(1+2s)/60 =
        // 0.0395) equals the drag, so 0.0395 / 14.5 = 0.27%. Putting it back makes level flight top out at 16.
        private const float AirDrag = 0.0027f;

        private readonly GameInstance instance;
        private readonly ILogger logger;
        private readonly object sync = new();
        private CancellationTokenSource? loop;

        public Acrophobia(GameInstance instance, ILogger logger)
        {
            this.instance = instance;
            this.logger = logger;
        }

        public bool Enabled { get; private set; }

        /// <summary>The keys and controller buttons that mean jump and crouch: match them to the game's bindings.</summary>
        public AcrophobiaKeys Keys { get; } = AcrophobiaKeys.Load();

        /// <summary>Last state, for diagnostics.</summary>
        public string Status { get; private set; } = "off";

        public Task Toggle()
        {
            lock (sync)
            {
                Enabled = !Enabled;
                loop?.Cancel();
                loop = null;
                if (Enabled)
                {
                    loop = new CancellationTokenSource();
                    var token = loop.Token;
                    var thread = new Thread(() => Run(token)) { IsBackground = true, Name = "Acrophobia", Priority = ThreadPriority.AboveNormal };
                    thread.Start();
                }
                else
                {
                    Status = "off";
                }
            }
            return Task.CompletedTask;
        }

        public bool IsEnabled() => Enabled;

        private void Run(CancellationToken token)
        {
            nint obj = 0, timeGlobals = 0;
            long lastTick = -1;
            var refresh = Stopwatch.StartNew();
            bool flying = false, jumpWasHeld = false, pressedSinceTick = false;
            int writes = 0, groundedTicks = 0;
            Vector3? lastSent = null;
            long sentTick = 0;
            PinvokeRemoteProcess? memory = null;
            int memoryPid = 0;
            var stats = Stopwatch.StartNew();

            nint lastMotion = 0;
            long lastFound = -1;
            float lastReadSpeed = 0;
            var errorLog = Stopwatch.StartNew();
            int errors = 0;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    // Anything here can fail for a moment (BSP and zone loads rebuild the physics data under us,
                    // the injected bridge can drop): log it now and then, wait a little and carry on. Only turning
                    // the toggle off stops Acrophobia.
                    try
                    {
                        if (!instance.SupportsAcrophobia || instance.RemoteProcess == null)
                        {
                            Status = "not supported on this build";
                            Thread.Sleep(500);
                            continue;
                        }

                        // Find the player and the game clock now and then (objects move on reverts and reloads).
                        // These are quick lookups the tool already makes every 100 ms elsewhere.
                        if (obj == 0 || timeGlobals == 0 || refresh.ElapsedMilliseconds > 1000)
                        {
                            refresh.Restart();
                            instance.PrepareForScriptCalls();
                            obj = instance.GetPlayerObject();
                            timeGlobals = instance.GetGameTimeGlobals();
                            if (obj == 0 || timeGlobals == 0)
                            {
                                Status = "waiting for a player";
                                Thread.Sleep(250);
                                continue;
                            }
                        }

                        if (memory == null || memoryPid != instance.ProcessId)
                        {
                            memory?.Dispose();
                            memory = new PinvokeRemoteProcess(instance.ProcessId);
                            memoryPid = instance.ProcessId;
                        }

                        // Jump comes from the keyboard/controller (the game keeps no held-jump state we can read):
                        // remember any press between ticks so a quick tap still counts.
                        bool jumpHeld = Input.JumpHeld(instance.ProcessId, Keys);
                        if (jumpHeld && !jumpWasHeld)
                            pressedSinceTick = true;
                        jumpWasHeld = jumpHeld;

                        if (!TryRead(memory, timeGlobals + GameTicksOffset, out int tick) || tick == lastTick)
                        {
                            Thread.Sleep(1);
                            continue;
                        }
                        lastTick = tick;

                        var offsets = instance.AcrophobiaOffsets;
                        nint motion = FindMotion(memory, offsets, obj);
                        if (motion == 0 || !TryRead(memory, motion + MotionLinearVelocity, out Vector3 v)
                            || !TryRead(memory, obj + offsets.BipedAirborneOffset, out byte airByte))
                            continue; // physics briefly unavailable (BSP or zone loading): keep the flight going
                        bool airborne = (airByte & offsets.BipedAirborneMask) != 0;
                        // Crouch is the button, not the character's posture: under a ceiling the game keeps the
                        // character crouched, which would pin you in a hover after letting go.
                        bool crouched = Input.CrouchHeld(instance.ProcessId, Keys);
                        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z) || v.Length() > 500)
                            continue;

                        // Crossing into a new BSP rebuilds the player's body and its velocity comes back as zero (and
                        // the physics can be missing for a few ticks before that). Mid-flight, carry on from what we
                        // last sent instead, for gaps up to half a second. Only on that kind of sudden reset (a new
                        // body, a gap, or full speed to dead stop), so a wall that stops you still stops you.
                        bool reset = motion != lastMotion || tick - lastFound > 1 || lastReadSpeed > 1;
                        lastMotion = motion;
                        lastFound = tick;
                        lastReadSpeed = v.Length();
                        if (flying && reset && lastSent is Vector3 sent && tick - sentTick is >= 1 and <= ResumeTicks
                            && v.LengthSquared() < 0.0025f && sent.Length() > 1)
                        {
                            v = sent;
                        }

                        // Flight: jump held in the air, started by a fresh press while airborne (so a normal jump off
                        // the ground isn't one) and kept going while jump stays held. Landing ends it, once we've
                        // been on the ground for a few ticks: the in-air flag blips off while BSPs load.
                        groundedTicks = airborne ? 0 : groundedTicks + 1;
                        bool fresh = pressedSinceTick;
                        pressedSinceTick = false;
                        flying = jumpHeld && (flying ? groundedTicks < LandingTicks : fresh && airborne);

                        Vector3? set = null;
                        if (flying)
                        {
                            if (TryReadAim(memory, offsets, out var aim))
                            {
                                float t = MathF.Max(0, Vector3.Dot(aim, v));
                                float s = MathF.Min(1, t * SpeedScale);
                                float accel = Thrust + (s * Thrust) - (s * s * ThrustFalloff); // 9(1-s)(1+2s): 0 at 16 units/s
                                var nv = v - (Steer * (v - (aim * t)));                     // turn toward the aim
                                nv += aim * (accel * TickSeconds);
                                // Put back what the next tick's air drag will take, but only below the top speed: the
                                // skull never brakes above it, so a boost there would compound wherever the game doesn't
                                // apply its drag.
                                set = t < 1 / SpeedScale ? nv / (1 - AirDrag) : nv;
                            }
                        }
                        else if (airborne && crouched)
                        {
                            // Hold in place. The next tick adds gravity, so put that back on z to stay level.
                            var nv = v * CrouchDamping;
                            nv.Z += Gravity * TickSeconds;
                            set = nv;
                        }

                        if (set is Vector3 newVelocity)
                        {
                            memory.WriteAt(motion + MotionLinearVelocity, newVelocity);
                            lastSent = newVelocity;
                            sentTick = tick;
                            writes++;
                        }

                        if (stats.ElapsedMilliseconds > 1000)
                        {
                            Status = $"{(flying ? "flying" : airborne && crouched ? "hovering" : airborne ? "in the air" : "on the ground")}, {writes} velocity writes/s";
                            writes = 0;
                            stats.Restart();
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        errors++;
                        if (errorLog.ElapsedMilliseconds > 5000)
                        {
                            logger.LogWarning(ex, "Acrophobia: {count} error(s) in the last few seconds, carrying on", errors);
                            errors = 0;
                            errorLog.Restart();
                        }
                        obj = 0; // look the player up again
                        Thread.Sleep(50);
                    }
                }
            }
            finally
            {
                memory?.Dispose();
            }
        }

        /// <summary>
        /// The player's Havok motion (its first body's), or 0 if the chain doesn't hold together right now. While
        /// BSPs load, the physics data is rebuilt and the chain can briefly lead to garbage or another object's body,
        /// so every pointer is checked and the body has to be where the player is.
        /// </summary>
        private static nint FindMotion(PinvokeRemoteProcess memory, InfiniteOffsets offsets, nint obj)
        {
            var baseOffset = memory.GetBaseOffset();
            if (!TryRead(memory, obj + offsets.ObjectPhysicsHandleOffset, out uint handle) || handle == uint.MaxValue
                || !TryReadPointer(memory, baseOffset + offsets.PhysicsModelTableHolder, out var holder)
                || !TryReadPointer(memory, holder + ((nint)(handle & 1) * 8) + 8, out var table)
                || !TryReadPointer(memory, table + ModelEntries, out var entries))
                return 0;
            var model = entries + (nint)((handle >> 1) & 0x7FFF) * ModelSize;
            if (!TryReadPointer(memory, model + ModelBodiesBegin, out var bodyRef)
                || !TryReadPointer(memory, model + ModelBodiesBegin + 8, out var bodyRefEnd) || bodyRefEnd <= bodyRef
                || !TryRead(memory, bodyRef + BodyRefId, out uint bodyId)
                || !TryRead(memory, bodyRef + BodyRefWorld, out byte worldIndex) || worldIndex > 15
                || !TryReadPointer(memory, baseOffset + offsets.PhysicsWorlds + (worldIndex * 8), out var world)
                || !TryReadPointer(memory, world + WorldBodies, out var bodies)
                || !TryReadPointer(memory, world + WorldMotions, out var motions))
                return 0;
            var body = bodies + (nint)(bodyId & 0xFFFFFF) * BodySize;
            if (!TryRead(memory, body + BodyMotionId, out uint motionId) || motionId == 0 || motionId > 0x100000
                || !TryRead(memory, body + BodyPosition, out Vector3 bodyPos)
                || !TryRead(memory, obj + 0x1E4, out Vector3 objPos)
                || !(Vector3.DistanceSquared(bodyPos, objPos) < BodyMatchDistance * BodyMatchDistance))
                return 0;
            return motions + (nint)motionId * MotionSize;
        }

        private static bool TryReadPointer(PinvokeRemoteProcess memory, nint address, out nint value)
        {
            value = 0;
            return TryRead(memory, address, out value) && value > 0x10000 && value < 0x7FFF_FFFF_0000 && (value & 7) == 0;
        }

        private static bool TryRead<T>(PinvokeRemoteProcess memory, nint address, out T value) where T : unmanaged
        {
            value = default;
            if (address < 0x10000 || address > 0x7FFF_FFFF_0000)
                return false;
            try
            {
                memory.ReadAt(address, out value);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadAim(PinvokeRemoteProcess memory, InfiniteOffsets offsets, out Vector3 aim)
        {
            aim = default;
            var baseOffset = memory.GetBaseOffset();
            memory.ReadAt<nint>(baseOffset + offsets.RenderCameraHolder, out var holder);
            if (holder == 0)
                return false;
            memory.ReadAt<Vector3>(holder + offsets.RenderCameraOffset + 0x0C, out var forward);
            float length = forward.Length();
            if (!(length > 0.9f && length < 1.1f))
                return false;
            aim = forward / length;
            return true;
        }

        public void Dispose()
        {
            lock (sync)
            {
                loop?.Cancel();
                loop = null;
                Enabled = false;
            }
        }

        /// <summary>Jump and crouch straight from the keyboard/mouse and any controller, only while the game is in front.</summary>
        private static class Input
        {
            public static bool JumpHeld(int gamePid, AcrophobiaKeys keys) => GameInFront(gamePid) && (Key(keys.JumpKey) || Pad(keys.JumpPad));

            public static bool CrouchHeld(int gamePid, AcrophobiaKeys keys) => GameInFront(gamePid) && (Key(keys.CrouchKey) || Pad(keys.CrouchPad));

            private static bool Key(int vk) => vk != 0 && (GetAsyncKeyState(vk) & 0x8000) != 0;

            private static bool Pad(ushort button)
            {
                if (button == 0)
                    return false;
                for (uint i = 0; i < 4; i++)
                {
                    try
                    {
                        if (XInputGetState(i, out var state) == 0 && (state.Buttons & button) != 0)
                            return true;
                    }
                    catch (DllNotFoundException)
                    {
                        return false;
                    }
                }
                return false;
            }

            private static bool GameInFront(int gamePid)
            {
                var window = GetForegroundWindow();
                return window != IntPtr.Zero && GetWindowThreadProcessId(window, out var pid) != 0 && pid == gamePid;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct XInputState
            {
                public uint PacketNumber;
                public ushort Buttons;
                public byte LeftTrigger, RightTrigger;
                public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
            }

            [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
            [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);
            [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")] private static extern uint XInputGetState(uint index, out XInputState state);
        }
    }
}
