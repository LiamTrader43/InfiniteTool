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
	/// <summary>Which BSPs the BSP Edge Overlay draws.</summary>
	public enum BspShowMode
	{
		/// <summary>Only the loaded BSP the camera is in (the last one it was in, when it's in none).</summary>
		Current,

		/// <summary>Every BSP: loaded ones' edges, and the outlines of ones seen before that aren't loaded now.</summary>
		All,

		/// <summary>The ones picked in the list.</summary>
		Picked,
	}

	/// <summary>One BSP in the Overlay menu's BSP list.</summary>
	[AddINotifyPropertyChangedInterface]
	public class BspChoice
	{
		public long Key { get; init; }
		public string Name { get; init; } = "";
		public string Label { get; set; } = "";
		public bool IsChecked { get; set; }
	}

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
			Rgb(0xFF, 0xE8, 0x40), // BSP edges
		};

		// Outlines of BSPs that aren't loaded right now.
		private static readonly uint UnloadedBspColor = Rgb(0xA8, 0x90, 0xFF);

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

		/// <summary>Whether the trigger volumes are switched on (the Trigger Overlay toggle).</summary>
		public bool Enabled { get; private set; }

		/// <summary>
		/// Whether the BSP edges are switched on (the BSP Edge Overlay toggle): where the loaded BSPs stop, past
		/// which objects freeze. Uses the same in-game renderer as the trigger volumes, on its own or with them.
		/// </summary>
		public bool BspEdgesEnabled { get; private set; }

		/// <summary>A grid fades in on a BSP edge as you get near it.</summary>
		public bool BspGrid { get; set; } = true;

		/// <summary>Distance from the camera to the nearest BSP edge, at the top of the screen.</summary>
		public bool BspDistanceReadout { get; set; } = true;

		// Which BSPs to draw. Picked ones are kept by tag id, so a pick holds across reloads and levels.
		private readonly object _bspSync = new();
		private BspShowMode _bspMode = BspShowMode.All;
		private readonly HashSet<long> _pickedBsps = new();
		private BspScene? _bspScene;
		private int _currentBsp = -1;

		/// <summary>The running level's BSPs for the Overlay menu (HLOD BSPs left out: they don't count for location).</summary>
		public IReadOnlyList<BspChoice> BspChoices { get; private set; } = Array.Empty<BspChoice>();

		public bool ShowingCurrentBsp { get; private set; }
		public bool ShowingAllBsps { get; private set; } = true;
		public string CurrentBspText { get; private set; } = "Only the BSP I'm In";

		private bool AnyEnabled => Enabled || BspEdgesEnabled;

		public string Status { get; private set; } = "Overlay: off";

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
				if (AnyEnabled)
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
				Status = AnyEnabled ? "Overlay: waiting for the game" : "Overlay: off";
			}
		}

		/// <summary>The Trigger Overlay toggle.</summary>
		public Task Toggle()
		{
			lock (_sync)
			{
				Enabled = !Enabled;
				Apply();
			}
			return Task.CompletedTask;
		}

		/// <summary>The BSP Edge Overlay toggle.</summary>
		public Task ToggleBspEdges()
		{
			lock (_sync)
			{
				BspEdgesEnabled = !BspEdgesEnabled;
				_republish = true;
				Apply();
			}
			return Task.CompletedTask;
		}

		// Starts the overlay when the first part is switched on and stops drawing when the last is switched off.
		private void Apply()
		{
			if (AnyEnabled)
			{
				if (_loop == null)
				{
					StartInternal();
				}
				else
				{
					PushSettings();
				}
			}
			else
			{
				_loop?.Cancel();
				_loop = null;
				PushSettings(); // the DLL stays loaded but stops drawing; turning it back on is instant
				Status = "Overlay: off";
			}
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
		public void ToggleBspGrid() { BspGrid = !BspGrid; PushSettings(); }
		public void ToggleBspDistanceReadout() { BspDistanceReadout = !BspDistanceReadout; PushSettings(); }

		public void ShowCurrentBsp() => SetBspMode(BspShowMode.Current);
		public void ShowAllBsps() => SetBspMode(BspShowMode.All);

		/// <summary>Adds or removes one BSP. Starts from what's drawn now when coming from the other two options.</summary>
		public void ToggleBsp(BspChoice choice)
		{
			lock (_bspSync)
			{
				if (_bspMode != BspShowMode.Picked)
				{
					_pickedBsps.Clear();
					foreach (BspInfo bsp in _bspScene?.Bsps ?? Array.Empty<BspInfo>())
					{
						if (IsShown(bsp))
						{
							_pickedBsps.Add(Key(bsp));
						}
					}
					_bspMode = BspShowMode.Picked;
				}
				if (!_pickedBsps.Remove(choice.Key))
				{
					_pickedBsps.Add(choice.Key);
				}
				UpdateBspChoices();
			}
			_republish = true;
		}

		private void SetBspMode(BspShowMode mode)
		{
			lock (_bspSync)
			{
				_bspMode = mode;
				UpdateBspChoices();
			}
			_republish = true;
		}

		private static long Key(BspInfo bsp) => bsp.TagId != 0 ? bsp.TagId : (1L << 32) + bsp.Index;

		// Caller holds _bspSync.
		private bool IsShown(BspInfo bsp) => _bspMode switch
		{
			BspShowMode.Current => bsp.Index == _currentBsp,
			BspShowMode.All => true,
			_ => _pickedBsps.Contains(Key(bsp)),
		};

		/// <summary>The BSP faces to draw: loaded BSPs' edges first, then outlines of ones not loaded.</summary>
		private List<BspEdgeFace> ShownBspFaces()
		{
			lock (_bspSync)
			{
				if (_bspScene == null)
				{
					return new();
				}
				List<BspEdgeFace> faces = new();
				foreach (bool loaded in new[] { true, false })
				{
					foreach (BspInfo bsp in _bspScene.Bsps)
					{
						if (bsp.Loaded == loaded && IsShown(bsp) && _bspScene.Faces.TryGetValue(bsp.Index, out List<BspEdgeFace>? list))
						{
							faces.AddRange(list);
						}
					}
				}
				return faces;
			}
		}

		/// <summary>Brings the menu's BSP list in step with the scene and the choice. Caller holds _bspSync.</summary>
		private void UpdateBspChoices()
		{
			IReadOnlyList<BspInfo> bsps = _bspScene?.Bsps ?? Array.Empty<BspInfo>();
			IReadOnlyList<BspChoice> choices = BspChoices;
			if (choices.Count != bsps.Count || choices.Where((c, i) => c.Key != Key(bsps[i])).Any())
			{
				choices = bsps.Select(b => new BspChoice { Key = Key(b), Name = b.Name }).ToList();
			}
			string? current = null;
			for (int i = 0; i < bsps.Count; i++)
			{
				BspInfo bsp = bsps[i];
				if (bsp.Index == _currentBsp)
				{
					current = bsp.Name;
				}
				choices[i].Label = bsp.Name + (bsp.Index == _currentBsp ? " (you're here)" : bsp.Loaded ? "" : bsp.Known ? " (not loaded)" : " (not seen yet)");
				choices[i].IsChecked = IsShown(bsp);
			}
			BspChoices = choices;
			ShowingCurrentBsp = _bspMode == BspShowMode.Current;
			ShowingAllBsps = _bspMode == BspShowMode.All;
			CurrentBspText = current == null ? "Only the BSP I'm In" : $"Only the BSP I'm In ({current})";
		}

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
				Status = "Overlay: waiting for the game";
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
				Status = "Overlay: " + ex.Message;
				_log?.Invoke("Overlay failed to start: " + ex);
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
			List<LevelVolumes> shown = new();
			ActiveVolumeList.Result? active = null;
			DateTime nextActiveCheck = DateTime.MinValue;
			string lastActiveKey = "";
			BspEdgeReader? bspReader = BspEdgeReader.Supports(_version) ? new BspEdgeReader(memory, _moduleBase, _version) : null;
			List<BspEdgeFace> bspFaces = new();
			string lastBspProbe = "";
			string bspText = "";
			bool bspShown = false;
			try
			{
				while (!token.IsCancellationRequested && !memory.HasExited)
				{
					string cameraText;
					if (camera.Address == 0 || !camera.IsValidAt(camera.Address))
					{
						if (!camera.TryKnownLocation() && DateTime.UtcNow >= nextSearch)
						{
							Status = "Overlay: looking for the camera (first time on this build takes a few seconds)";
							camera.Scan(null, token);
							nextSearch = DateTime.UtcNow.AddSeconds(30);
						}
					}
					cameraText = camera.Address != 0 ? "camera " + camera.Source : "camera not found";
					overlay.SetCamera(camera.Address);

					if (tagTable == 0 || !TagTable.IsValidHeader(memory, tagTable))
					{
						Status = "Overlay: looking for the tag table";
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
					bool publish = false;
					if (levelsChanged || republish || DateTime.UtcNow >= nextActiveCheck)
					{
						_republish = false;
						active = ActiveVolumeList.Read(memory, _moduleBase, _version);
						string activeKey = active == null ? "" : $"{active.LevelData:X}:{active.ScriptIndexByElement.Count}";
						if (levelsChanged || republish || activeKey != lastActiveKey)
						{
							shown = VisibleLevels(levels, active);
							publish = true;
							lastActiveKey = activeKey;
							levelText = levels.Count == 0
								? "no level loaded"
								: string.Join(", ", levels.Select(l => shown.Contains(l)
									? $"{l.LevelFolder ?? "level"}: {l.Volumes.Count} volumes"
									: $"{l.LevelFolder ?? "level"} hidden (not the active level)"));
						}
						nextActiveCheck = DateTime.UtcNow.AddSeconds(3);
					}

					// BSP edges: worked out again whenever the set of loaded BSPs changes (zone switches); which
					// ones are drawn follows the menu choice and, for "only the one I'm in", the camera.
					if (BspEdgesEnabled)
					{
						if (bspReader == null)
						{
							bspText = "BSP edges aren't supported on this build";
						}
						else
						{
							try
							{
								bool changed = republish || !bspShown;
								string bspProbe = bspReader.Probe();
								if (bspProbe != lastBspProbe)
								{
									BspScene? scene = bspReader.Read();
									if (scene != null)
									{
										lock (_bspSync)
										{
											if (_bspScene == null || !_bspScene.Bsps.Select(b => b.TagId).SequenceEqual(scene.Bsps.Select(b => b.TagId)))
											{
												_currentBsp = -1; // another level
											}
											_bspScene = scene;
											UpdateBspChoices();
										}
										lastBspProbe = bspProbe;
										bspText = scene.Summary;
										changed = true;
										_log?.Invoke("BSP edge overlay: " + scene.Summary);
									}
								}
								BspScene? current = _bspScene;
								if (current != null && camera.TryRead(out CameraFrame frame))
								{
									int inside = current.Locate(frame.Position);
									lock (_bspSync)
									{
										// Outside every loaded BSP (frozen, or past an edge): keep the last one.
										if (inside >= 0 && inside != _currentBsp)
										{
											_currentBsp = inside;
											UpdateBspChoices();
											changed |= _bspMode == BspShowMode.Current;
										}
									}
								}
								if (changed)
								{
									bspFaces = ShownBspFaces();
									bspShown = true;
									publish = true;
								}
							}
							catch (Exception ex)
							{
								bspText = "BSP edges failed: " + ex.Message;
								_log?.Invoke("BSP edge overlay failed: " + ex);
								lastBspProbe = "";
							}
						}
					}
					else if (bspShown)
					{
						bspFaces = new();
						bspShown = false;
						lastBspProbe = "";
						bspText = "";
						publish = true;
					}

					if (publish)
					{
						ActiveVolumeList.Result? activeNow = active;
						List<LevelVolumes> levelsNow = levels;
						overlay.Publish(shown, (level, volume) => ScriptIndex(activeNow, levelsNow, level, volume), bspFaces);
					}

					// Find the scripts' volume tests (two heap searches, a few seconds) shortly after a level
					// loads and then every 30 s: some script VMs rebuild their functions while running, and
					// the DLL keeps the hooks it already has, adding new ones and dropping stale ones.
					if (Enabled && PulseChecked && DateTime.UtcNow >= findHooksAt)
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
					List<string> parts = new();
					if (Enabled)
					{
						parts.Add(levelText);
					}
					if (BspEdgesEnabled)
					{
						parts.Add(bspText);
					}
					parts.Add(cameraText);
					if (Enabled && PulseChecked)
					{
						parts.Add($"watching {overlay.HooksActive} volume tests");
					}
					Status = $"Overlay: {dll} ({string.Join("; ", parts.Where(p => p.Length > 0))})";
					// Zone switches load and unload BSPs, so check those a little more often.
					token.WaitHandle.WaitOne(BspEdgesEnabled ? 500 : 1000);
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				Status = "Overlay stopped: " + ex.Message;
				_log?.Invoke("Overlay loop failed: " + ex);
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
				if (Enabled && shown[i])
				{
					mask |= 1u << i;
				}
			}
			if (BspEdgesEnabled)
			{
				mask |= 1u << (int) VolumeCategory.BspEdge;
			}
			InGameOverlay.BspOptions options = (BspGrid ? InGameOverlay.BspOptions.Grid : 0) | (BspDistanceReadout ? InGameOverlay.BspOptions.DistanceReadout : 0);
			overlay.Configure(AnyEnabled, ShowNames, mask, float.IsPositiveInfinity(MaxDistance) ? 1e9f : MaxDistance, MaxLabels, Colors, options, UnloadedBspColor);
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
