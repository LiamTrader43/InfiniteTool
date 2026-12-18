using PropertyChanged;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteTool.GameInterop.TriggerOverlay
{
	/// <summary>
	/// The trigger volume overlay setting. When on, IRTVOverlay.dll is loaded into the game and draws the
	/// loaded level's trigger volumes (checkpoints, script triggers, kill volumes, zone set switches...)
	/// into the game's own frames. Everything on the tool's side only reads game memory.
	/// </summary>
	[AddINotifyPropertyChangedInterface]
	public class TriggerOverlayService : IDisposable
	{
		private const int MaxLabels = 40;

		// Colours in ImGui order (R | G << 8 | B << 16 | A << 24), indexed by VolumeCategory.
		private static readonly uint[] Colors =
		{
			Rgb(0x40, 0xFF, 0x70), // checkpoints
			Rgb(0x40, 0xC8, 0xFF), // script triggers
			Rgb(0xFF, 0x60, 0xFF), // teleports
			Rgb(0xFF, 0x40, 0x40), // kill volumes
			Rgb(0xFF, 0xB0, 0x20), // zone set switches
			Rgb(0x90, 0xA0, 0xB8), // location names
			Rgb(0xD0, 0xD0, 0xD0), // unnamed
		};

		private readonly object _sync = new();
		private readonly Action<string>? _log;
		private int _processId;
		private long _moduleBase;
		private long _moduleSize;
		private string _version = "";
		private ProcessMemory? _memory;
		private GameCamera? _camera;
		private InGameOverlay? _overlay;
		private CancellationTokenSource? _loop;

		public TriggerOverlayService(Action<string>? log = null)
		{
			_log = log;
		}

		/// <summary>Whether the overlay is switched on (the toggle state).</summary>
		public bool Enabled { get; private set; }

		public string Status { get; private set; } = "Trigger overlay: off";

		public bool ShowNames { get; set; } = true;
		public bool ShowCheckpoints { get; set; } = true;
		public bool ShowScriptTriggers { get; set; } = true;
		public bool ShowTeleports { get; set; } = true;
		public bool ShowKillVolumes { get; set; } = true;
		public bool ShowZoneSets { get; set; } = true;
		public bool ShowLocations { get; set; }
		public bool ShowUnnamed { get; set; }
		public float MaxDistance { get; set; } = 250;

		/// <summary>Volumes the mission scripts are currently testing pulse slightly.</summary>
		public bool PulseChecked { get; set; } = true;

		/// <summary>
		/// Draw only the level the engine is running. In a dungeon the open world is often loaded too
		/// (preloaded for the exit), and its volumes don't apply there.
		/// </summary>
		public bool OnlyActiveLevel { get; set; } = true;

		// Set when a setting changes which volumes are published; the update loop republishes.
		private volatile bool _republish;

		public string DistanceText => float.IsPositiveInfinity(MaxDistance) ? "Draw Distance: unlimited" : $"Draw Distance: {MaxDistance:0} units";

		/// <summary>Called when the tool attaches to a game process. Nothing is loaded until the overlay is turned on.</summary>
		public void Attach(Process process, long moduleBase, string version)
		{
			lock (_sync)
			{
				DetachInternal();
				_processId = process.Id;
				_moduleBase = moduleBase;
				_moduleSize = 0; // measured from memory once the overlay starts (the PE header's size is scrambled)
				_version = version;
				if (Enabled)
				{
					StartInternal();
				}
			}
		}

		/// <summary>Called before the tool lets go of the game: takes the overlay back out of it.</summary>
		public void Detach()
		{
			lock (_sync)
			{
				DetachInternal();
				Status = Enabled ? "Trigger overlay: waiting for the game" : "Trigger overlay: off";
			}
		}

		public Task Toggle()
		{
			lock (_sync)
			{
				Enabled = !Enabled;
				if (Enabled)
				{
					StartInternal();
				}
				else
				{
					_loop?.Cancel();
					_loop = null;
					PushSettings(); // the DLL stays loaded but stops drawing; turning it back on is instant
					Status = "Trigger overlay: off";
				}
			}
			return Task.CompletedTask;
		}

		public void ToggleShowNames() { ShowNames = !ShowNames; PushSettings(); }
		public void ToggleCheckpoints() { ShowCheckpoints = !ShowCheckpoints; PushSettings(); }
		public void ToggleScriptTriggers() { ShowScriptTriggers = !ShowScriptTriggers; PushSettings(); }
		public void ToggleTeleports() { ShowTeleports = !ShowTeleports; PushSettings(); }
		public void ToggleKillVolumes() { ShowKillVolumes = !ShowKillVolumes; PushSettings(); }
		public void ToggleZoneSets() { ShowZoneSets = !ShowZoneSets; PushSettings(); }
		public void ToggleLocations() { ShowLocations = !ShowLocations; PushSettings(); }
		public void ToggleUnnamed() { ShowUnnamed = !ShowUnnamed; PushSettings(); }
		public void TogglePulseChecked() { PulseChecked = !PulseChecked; PushSettings(); }
		public void ToggleOnlyActiveLevel() { OnlyActiveLevel = !OnlyActiveLevel; _republish = true; }

		// Takes object, not string: Avalonia only binds a method as a command when it has no parameter or a
		// single object parameter. With a string parameter the menu items silently got no command.
		public void SetDistance(object? units)
		{
			MaxDistance = float.TryParse(units?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : float.PositiveInfinity;
			PushSettings();
		}

		private void StartInternal()
		{
			if (_processId == 0)
			{
				Status = "Trigger overlay: waiting for the game";
				return;
			}
			try
			{
				_memory ??= new ProcessMemory(_processId);
				if (_moduleSize <= 0)
				{
					_moduleSize = _memory.ImageSize(_moduleBase);
				}
				_camera ??= new GameCamera(_memory, _moduleBase, _version);
				_overlay ??= new InGameOverlay(_processId);
				PushSettings();
				_overlay.Load();
			}
			catch (Exception ex)
			{
				Status = "Trigger overlay: " + ex.Message;
				_log?.Invoke("Trigger overlay failed to start: " + ex);
				return;
			}

			_loop?.Cancel();
			_loop = new CancellationTokenSource();
			ProcessMemory memory = _memory;
			GameCamera camera = _camera;
			InGameOverlay overlay = _overlay;
			CancellationToken token = _loop.Token;
			Task.Run(() => UpdateLoop(memory, camera, overlay, token));
		}

		/// <summary>Keeps the DLL's camera address and volume list in step with the game, once a second.</summary>
		private void UpdateLoop(ProcessMemory memory, GameCamera camera, InGameOverlay overlay, CancellationToken token)
		{
			TriggerVolumeReader reader = new(memory);
			long tagTable = 0;
			string tagTableSource = "";
			string lastProbe = "";
			string levelText = "";
			DateTime nextSearch = DateTime.MinValue;
			List<ScriptCheckFinder.Hook> hooks = new();
			DateTime findHooksAt = DateTime.MinValue;
			List<LevelVolumes> levels = new();
			DateTime nextActiveCheck = DateTime.MinValue;
			string lastActiveKey = "";
			try
			{
				while (!token.IsCancellationRequested && !memory.HasExited)
				{
					string cameraText;
					if (camera.Address == 0 || !camera.IsValidAt(camera.Address))
					{
						if (!camera.TryKnownLocation() && DateTime.UtcNow >= nextSearch)
						{
							Status = "Trigger overlay: looking for the camera (first time on this build takes a few seconds)";
							camera.Scan(null, token);
							nextSearch = DateTime.UtcNow.AddSeconds(30);
						}
					}
					cameraText = camera.Address != 0 ? "camera " + camera.Source : "camera not found";
					overlay.SetCamera(camera.Address);

					if (tagTable == 0 || !TagTable.IsValidHeader(memory, tagTable))
					{
						Status = "Trigger overlay: looking for the tag table";
						tagTable = TagTable.Find(memory, _moduleBase, _moduleSize, _version, token, out tagTableSource);
						_log?.Invoke($"Trigger overlay: tag table at 0x{tagTable:X} ({tagTableSource}), {cameraText}");
					}

					List<(uint Id, long Data, int Count, long Block)> probe = reader.Probe(tagTable);
					string key = string.Join(";", probe.Select(p => $"{p.Id:X}:{p.Data:X}:{p.Count}:{p.Block:X}"));
					bool levelsChanged = key != lastProbe;
					if (levelsChanged)
					{
						levels = reader.ReadAll(tagTable);
						lastProbe = key;
						// A new level reloads the scripts, which rebuilds the functions being watched: look
						// again soon (hooks still valid are kept, stale ones dropped).
						findHooksAt = DateTime.UtcNow.AddSeconds(5);
					}

					// Which level the scripts test volumes in, and by what index. Re-read every few seconds:
					// entering or leaving a dungeon in the open world changes it without a new levl tag.
					bool republish = _republish;
					if (levelsChanged || republish || DateTime.UtcNow >= nextActiveCheck)
					{
						_republish = false;
						ActiveVolumeList.Result? active = ActiveVolumeList.Read(memory, _moduleBase, _version);
						string activeKey = active == null ? "" : $"{active.LevelData:X}:{active.ScriptIndexByElement.Count}";
						if (levelsChanged || republish || activeKey != lastActiveKey)
						{
							List<LevelVolumes> shown = VisibleLevels(levels, active);
							overlay.Publish(shown, (level, volume) => ScriptIndex(active, levels, level, volume));
							lastActiveKey = activeKey;
							levelText = levels.Count == 0
								? "no level loaded"
								: string.Join(", ", levels.Select(l => shown.Contains(l)
									? $"{l.LevelFolder ?? "level"}: {l.Volumes.Count} volumes"
									: $"{l.LevelFolder ?? "level"} hidden (not the active level)"));
						}
						nextActiveCheck = DateTime.UtcNow.AddSeconds(3);
					}

					// Find the scripts' volume tests (two heap searches, a few seconds) shortly after a level
					// loads and then every 30 s: some script VMs rebuild their functions while running, and
					// the DLL keeps the hooks it already has, adding new ones and dropping stale ones.
					if (PulseChecked && DateTime.UtcNow >= findHooksAt)
					{
						List<ScriptCheckFinder.Hook> found = ScriptCheckFinder.Find(memory, _moduleBase, _moduleSize, token, hooks);
						if (!found.Select(h => h.Slot).OrderBy(s => s).SequenceEqual(hooks.Select(h => h.Slot).OrderBy(s => s)))
						{
							hooks = found;
							overlay.SetHooks(hooks, PulseChecked);
							_log?.Invoke("Trigger overlay: watching volume tests: " + string.Join(", ",
								hooks.Select(h => $"{h.Function} slot 0x{h.Slot:X} native image+0x{h.Native - _moduleBase:X}")));
						}
						findHooksAt = DateTime.UtcNow.AddSeconds(30);
					}

					string dll = overlay.State == InGameOverlay.DllState.Drawing ? "drawing" : overlay.Message;
					string checks = PulseChecked ? $"; watching {overlay.HooksActive} volume tests" : "";
					Status = $"Trigger overlay: {dll} ({levelText}; {cameraText}{checks})";
					token.WaitHandle.WaitOne(1000);
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				Status = "Trigger overlay stopped: " + ex.Message;
				_log?.Invoke("Trigger overlay loop failed: " + ex);
			}
		}

		/// <summary>
		/// The levels to draw. With <see cref="OnlyActiveLevel"/> on and more than one level loaded, that's the
		/// level the engine is running (exact on builds where the active-level list is known). Elsewhere it
		/// falls back to the dungeon levels, since the open world is the one preloaded alongside a dungeon.
		/// </summary>
		private List<LevelVolumes> VisibleLevels(List<LevelVolumes> levels, ActiveVolumeList.Result? active)
		{
			if (!OnlyActiveLevel || levels.Count < 2)
			{
				return levels;
			}
			if (active != null)
			{
				List<LevelVolumes> running = levels.Where(l => l.TagData == active.LevelData).ToList();
				if (running.Count > 0)
				{
					return running;
				}
			}
			List<LevelVolumes> dungeons = levels.Where(l => l.LevelFolder?.StartsWith("dungeon_", StringComparison.OrdinalIgnoreCase) == true).ToList();
			return dungeons.Count > 0 ? dungeons : levels;
		}

		/// <summary>
		/// The index scripts test <paramref name="volume"/> by. With the engine's active-level list (known
		/// builds) this is exact. Otherwise assume the scripts use the level whose volumes they name most,
		/// numbered by block position, which is how the list starts on the builds checked.
		/// </summary>
		private static uint ScriptIndex(ActiveVolumeList.Result? active, List<LevelVolumes> levels, LevelVolumes level, TriggerVolume volume)
		{
			if (active != null)
			{
				return level.TagData == active.LevelData && active.ScriptIndexByElement.TryGetValue(volume.Index, out uint index)
					? index
					: InGameOverlay.NoScriptIndex;
			}
			LevelVolumes? scripted = levels.OrderByDescending(l => l.Volumes.Count(v => v.Name != null)).FirstOrDefault();
			return level == scripted ? (uint) volume.Index : InGameOverlay.NoScriptIndex;
		}

		private void PushSettings()
		{
			InGameOverlay? overlay = _overlay;
			if (overlay == null)
			{
				return;
			}
			bool[] shown = { ShowCheckpoints, ShowScriptTriggers, ShowTeleports, ShowKillVolumes, ShowZoneSets, ShowLocations, ShowUnnamed };
			uint mask = 0;
			for (int i = 0; i < shown.Length; i++)
			{
				if (shown[i])
				{
					mask |= 1u << i;
				}
			}
			overlay.Configure(Enabled, ShowNames, mask, float.IsPositiveInfinity(MaxDistance) ? 1e9f : MaxDistance, MaxLabels, Colors);
			overlay.SetPulse(PulseChecked);
		}

		private void DetachInternal()
		{
			_loop?.Cancel();
			_loop = null;
			if (_overlay != null)
			{
				_overlay.RequestUnload();
				_overlay.Dispose();
				_overlay = null;
			}
			_memory?.Dispose();
			_memory = null;
			_camera = null;
			_processId = 0;
		}

		public void Dispose()
		{
			lock (_sync)
			{
				DetachInternal();
			}
		}

		private static uint Rgb(byte r, byte g, byte b) => r | ((uint) g << 8) | ((uint) b << 16) | 0xFF000000;
	}
}
